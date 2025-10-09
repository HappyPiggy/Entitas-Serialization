using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Entitas;
using Entitas.Generators.Attributes;
using Entitas.Serialization;
using FluentAssertions;
using Xunit;

namespace Entitas.Serialization.Tests
{
    // 使用生成器路径的最小化场景：声明 Context 与组件并初始化。
    namespace GenSerFast
    {
        partial class FastContext : IContext { }
    }

    [Context(typeof(GenSerFast.FastContext))]
    public sealed class GenOnlyComponent : IComponent
    {
        public int A;
        public string B;
    }

    // 引用类型 + 集合类型组件（走生成器快路径，不经适配器定制）
    [Context(typeof(GenSerFast.FastContext))]
    public sealed class RefCollComponent : IComponent
    {
        public Entitas.Entity Target;
        public System.Collections.Generic.List<Entitas.Entity> Enemies;
    }

    // 纯集合（字典）组件：由 Adapter 自定义 JSON 形状
    [Context(typeof(GenSerFast.FastContext))]
    public sealed class StatsComponent : IComponent
    {
        public System.Collections.Generic.Dictionary<string, int> Stats;
    }

    // After 阶段标记组件
    [Context(typeof(GenSerFast.FastContext))]
    public sealed class FastTagComponent : IComponent { }

    public static partial class ContextInitialization
    {
        [ContextInitialization(typeof(GenSerFast.FastContext))]
        public static partial void InitializeFastContext();
    }

    public class GeneratedFastPathSerializationTests
    {
        [Fact]
        public void FastPath_Generator_Registers_And_Roundtrips()
        {
            GeneratedSerializationRegistry.Clear();
            ContextInitialization.InitializeFastContext();
            GeneratedSerializationRegistry.IsRegistered(typeof(GenOnlyComponent)).Should().BeTrue();
            GeneratedSerializationRegistry.IsRegistered(typeof(RefCollComponent)).Should().BeTrue();
            GeneratedSerializationRegistry.IsRegistered(typeof(StatsComponent)).Should().BeTrue();

            var ctx = new GenSerFast.FastContext();
            // 引用目标实体 a / b（不走 adapter）
            var a = ctx.CreateEntity();
            a.AddGenOnly(5, "qa");
            var b = ctx.CreateEntity();

            // 主实体 e 走 adapter（classKey 匹配）
            var e = ctx.CreateEntity("FastNPC");
            e.AddGenOnly(2, "v");
            e.AddRefColl(a, new System.Collections.Generic.List<Entitas.Entity> { a, b });
            e.AddStats(new System.Collections.Generic.Dictionary<string, int> { ["hp"] = 100, ["mp"] = 50 });

            var adapter = new FastAdapter();
            var provider = new FastAdapterProvider().Register("FastNPC", adapter);
            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true, AdapterProvider = provider };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)ctx }, systems: null, output: ms);

            // 断言：写入阶段走了快路径（调用了注册的 Writer）
            GeneratedSerializationRegistry.GetWriteInvokeCount(typeof(GenOnlyComponent)).Should().BeGreaterThan(0);

            // 验证 JSON：
            // - 生成器路径：GenOnly 使用默认形状（A/B）
            // - 适配器路径：StatsComponent 使用自定义形状（ps），而不是 Stats
            ms.Position = 0;
            using (var doc = JsonDocument.Parse(ms))
            {
                var entities = doc.RootElement
                    .GetProperty("contexts").EnumerateArray().First()
                    .GetProperty("entities").EnumerateArray().ToArray();

                // 找到含 class=FastNPC 的实体（走 adapter）
                var eJson = entities.Single(x => x.TryGetProperty("class", out var c) && c.GetString() == "FastNPC");
                var comps = eJson.GetProperty("components").EnumerateArray().ToArray();

                // 断言：StatsComponent 的 data 使用 ps 键
                var statsEntry = comps.Single(x => x.GetProperty("type").GetString() == typeof(StatsComponent).FullName);
                var statsData = statsEntry.GetProperty("data");
                statsData.TryGetProperty("ps", out _).Should().BeTrue();
                statsData.TryGetProperty("Stats", out _).Should().BeFalse();

                // 断言：另一个不走 adapter 的实体（a）里，GenOnly 使用默认 A/B 形状
                var aJson = entities.First(x => !x.TryGetProperty("class", out _));
                var genOnlyEntry = aJson.GetProperty("components").EnumerateArray()
                    .First(x => x.GetProperty("type").GetString() == typeof(GenOnlyComponent).FullName);
                var genOnlyData = genOnlyEntry.GetProperty("data");
                genOnlyData.TryGetProperty("A", out _).Should().BeTrue();
                genOnlyData.TryGetProperty("B", out _).Should().BeTrue();
            }

            // 读回并验证
            var dst = new GenSerFast.FastContext();
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);
            // 断言：读取阶段走了快路径（调用了注册的 Reader）
            GeneratedSerializationRegistry.GetReadInvokeCount(typeof(GenOnlyComponent)).Should().BeGreaterThan(0);
            var loaded = dst.GetEntities();
            loaded.Length.Should().Be(3); // a, b, e

            // 主实体（class=FastNPC）应具备：GenOnly、RefColl、Stats、FastTag（After 添加）
            var main = loaded.Single(x => x.ClassKey == "FastNPC");
            main.HasGenOnly().Should().BeTrue();
            main.HasRefColl().Should().BeTrue();
            main.HasStats().Should().BeTrue();
            main.HasFastTag().Should().BeTrue();
            var gc = main.GetGenOnly();
            gc.A.Should().Be(2);
            gc.B.Should().Be("v");

            // 引用组件基本校验
            var rc = main.GetRefColl();
            rc.Target.Should().NotBeNull();
            rc.Enemies.Should().NotBeNull();
            rc.Enemies.Count.Should().Be(2);

            // Stats 还原
            var sc = main.GetStats();
            sc.Stats["hp"].Should().Be(100);
            sc.Stats["mp"].Should().Be(50);

            // 适配器三个方法均被调用
            adapter.WriteCount.Should().BeGreaterThan(0);
            adapter.ReadCount.Should().BeGreaterThan(0);
            adapter.AfterCount.Should().BeGreaterThan(0);
        }
    }

    // 适配器与 Provider（按 classKey 选择），三方法均复写
    sealed class FastAdapter : IEntitySerializationAdapter
    {
        public int WriteCount { get; private set; }
        public int ReadCount { get; private set; }
        public int AfterCount { get; private set; }

        public bool TrySerialize(Entitas.Entity e, SerializationContext sctx, Utf8JsonWriter writer)
        {
            if (e.ClassKey != "FastNPC") return false;
            WriteCount++;

            writer.WriteStartObject();
            writer.WriteString("pid", sctx.GetId(e));
            writer.WriteString("class", e.ClassKey);
            writer.WritePropertyName("components");
            writer.WriteStartArray();

            // 其余组件默认反射（排除 StatsComponent）
            JsonEntitySerializer.WriteComponentsReflective(
                e, sctx, writer,
                c => c.GetType() != typeof(StatsComponent)
            );

            // 自定义写入 StatsComponent：将 data.Stats 改为 data.ps
            var types = e.ContextInfo.ComponentTypes;
            var idx = System.Array.IndexOf(types, typeof(StatsComponent));
            if (idx >= 0 && e.HasComponent(idx))
            {
                var st = (StatsComponent)e.GetComponent(idx);
                writer.WriteStartObject();
                writer.WriteString("type", typeof(StatsComponent).FullName);
                writer.WritePropertyName("data");
                writer.WriteStartObject();
                writer.WritePropertyName("ps");
                writer.WriteStartArray();
                foreach (var kv in st.Stats)
                {
                    writer.WriteStartObject();
                    writer.WriteString("k", kv.Key);
                    writer.WriteNumber("v", kv.Value);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            return true;
        }

        public bool TryDeserialize(Entitas.Entity e, DeserializationContext dctx, JsonElement entityJson)
        {
            var hasClass = entityJson.TryGetProperty("class", out var cv) && cv.GetString() == "FastNPC";
            if (!hasClass) return false;
            ReadCount++;

            // 其余组件默认回填（排除 StatsComponent）
            JsonEntitySerializer.PopulateComponentsReflective(
                e, dctx, entityJson,
                typeFullName => typeFullName != typeof(StatsComponent).FullName
            );

            // 自定义回填 StatsComponent：读取 data.ps
            if (entityJson.TryGetProperty("components", out var arr))
            {
                foreach (var c in arr.EnumerateArray())
                {
                    if (c.TryGetProperty("type", out var t) && t.GetString() == typeof(StatsComponent).FullName)
                    {
                        var data = c.GetProperty("data");
                        var stats = new System.Collections.Generic.Dictionary<string, int>();
                        if (data.TryGetProperty("ps", out var ps))
                        {
                            foreach (var pair in ps.EnumerateArray())
                            {
                                var k = pair.GetProperty("k").GetString();
                                var v = pair.GetProperty("v").GetInt32();
                                stats[k] = v;
                            }
                        }

                        var types = e.ContextInfo.ComponentTypes;
                        var idx = System.Array.IndexOf(types, typeof(StatsComponent));
                        if (idx >= 0)
                        {
                            var st = (StatsComponent)e.CreateComponent(idx, typeof(StatsComponent));
                            st.Stats = stats;
                            e.AddComponent(idx, st);
                        }
                    }
                }
            }
            return true;
        }

        public void AfterDeserialized(Entitas.Entity e, DeserializationContext dctx)
        {
            AfterCount++;
            var idx = System.Array.IndexOf(e.ContextInfo.ComponentTypes, typeof(FastTagComponent));
            if (idx >= 0 && !e.HasComponent(idx))
                e.AddComponent(idx, new FastTagComponent());
        }
    }

    sealed class FastAdapterProvider : IEntitySerializationAdapterProvider
    {
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, IEntitySerializationAdapter> _map
            = new System.Collections.Concurrent.ConcurrentDictionary<string, IEntitySerializationAdapter>();

        public FastAdapterProvider Register(string classKey, IEntitySerializationAdapter adapter)
        {
            _map[classKey] = adapter;
            return this;
        }

        public bool TryGetForEntity(Entitas.Entity entity, SerializationContext sctx, out IEntitySerializationAdapter adapter)
        {
            adapter = null;
            if (string.IsNullOrEmpty(entity.ClassKey)) return false;
            return _map.TryGetValue(entity.ClassKey, out adapter);
        }

        public bool TryGetForJson(Entitas.IContext ctx, JsonElement entityJson, out IEntitySerializationAdapter adapter)
        {
            adapter = null;
            if (!entityJson.TryGetProperty("class", out var cv)) return false;
            var key = cv.GetString();
            if (string.IsNullOrEmpty(key)) return false;
            return _map.TryGetValue(key, out adapter);
        }
    }
}
