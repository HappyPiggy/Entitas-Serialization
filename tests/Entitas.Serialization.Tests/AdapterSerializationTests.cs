using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Entitas;
using Entitas.Serialization;
using FluentAssertions;
using Xunit;

namespace Entitas.Serialization.Tests
{
    // 组件定义
    public sealed class PersistentIdComponent : IComponent, IPersistentIdComponent { public string Id { get; set; } }
    public sealed class NameComponent : IComponent { public string Name; }
    public sealed class RefComponent : IComponent
    {
        public Entitas.Entity Target;
        public List<Entitas.Entity> Enemies;
        public Dictionary<string, int> Stats;
    }
    public sealed class ViewPrefabComponent : IComponent { public string Id; }
    public sealed class LinkedTagComponent : IComponent { }

    public class AdapterSerializationTests
    {
        static (Context<Entity> ctx, int pidIdx, int nameIdx, int refIdx) CreateBasicContext()
        {
            var types = new[] { typeof(PersistentIdComponent), typeof(NameComponent), typeof(RefComponent) };
            var names = new[] { "PersistentId", "Name", "Ref" };
            var info = new ContextInfo("Test", names, types);
            var ctx = new Context<Entity>(types.Length, 0, info, SafeAERC.Delegate, () => new Entity());
            return (ctx, 0, 1, 2);
        }

        static (Context<Entity> ctx, int pidIdx, int nameIdx, int refIdx, int viewIdx, int linkedIdx) CreateDemoContext()
        {
            var types = new[] { typeof(PersistentIdComponent), typeof(NameComponent), typeof(RefComponent), typeof(ViewPrefabComponent), typeof(LinkedTagComponent) };
            var names = new[] { "PersistentId", "Name", "Ref", "ViewPrefab", "LinkedTag" };
            var info = new ContextInfo("Demo", names, types);
            var ctx = new Context<Entity>(types.Length, 0, info, SafeAERC.Delegate, () => new Entity());
            return (ctx, 0, 1, 2, 3, 4);
        }

        [Fact]
        public void Basic_Roundtrip_DefaultReflective_NoAdapter()
        {
            var (src, pidIdx, nameIdx, refIdx) = CreateBasicContext();

            var a = src.CreateEntity();
            a.AddComponent(nameIdx, new NameComponent { Name = "A" });

            var b = src.CreateEntity();
            b.AddComponent(nameIdx, new NameComponent { Name = "B" });

            var r = src.CreateEntity();
            r.AddComponent(refIdx, new RefComponent
            {
                Target = a,
                Enemies = new List<Entitas.Entity> { a, b },
                Stats = new Dictionary<string, int> { ["hp"] = 100, ["mp"] = 50 }
            });

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)src }, systems: null, output: ms);

            // JSON 中不应包含 class 字段（未指定 classKey）
            ms.Position = 0;
            using (var doc = JsonDocument.Parse(ms, new JsonDocumentOptions { AllowTrailingCommas = false }))
            {
                var root = doc.RootElement;
                var anyClass = root
                    .GetProperty("contexts").EnumerateArray()
                    .SelectMany(c => c.GetProperty("entities").EnumerateArray())
                    .Any(e => e.TryGetProperty("class", out _));
                anyClass.Should().BeFalse();
            }

            // 目标上下文加载
            var (dst, _, _, _) = CreateBasicContext();
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

            var loaded = dst.GetEntities();
            loaded.Length.Should().Be(3);

            // 找到 Ref 实体并验证引用与集合
            Entity withRef = null;
            foreach (var e in loaded)
                if (e.HasComponent(refIdx)) { withRef = e; break; }
            withRef.Should().NotBeNull();

            var rc = (RefComponent)withRef.GetComponent(refIdx);
            ((NameComponent)rc.Target.GetComponent(nameIdx)).Name.Should().Be("A");
            rc.Enemies.Should().HaveCount(2);
            new[]
            {
                ((NameComponent)rc.Enemies[0].GetComponent(nameIdx)).Name,
                ((NameComponent)rc.Enemies[1].GetComponent(nameIdx)).Name
            }.Should().BeEquivalentTo(new[] { "A", "B" });
            rc.Stats["hp"].Should().Be(100);
            rc.Stats["mp"].Should().Be(50);

            // Save 回写 PID
            foreach (var e in src.GetEntities())
                e.HasComponent(pidIdx).Should().BeTrue();
        }

        [Fact]
        public void CreateEntity_WithClassKey_StampsClassKey()
        {
            var (ctx, _, _, _) = CreateBasicContext();
            var e = ctx.CreateEntity("Enemy");
            e.ClassKey.Should().Be("Enemy");
            var e2 = ctx.CreateEntity();
            e2.ClassKey.Should().BeNull();
        }

        [Fact]
        public void Adapter_ClassKey_Roundtrip_WithDumpJsonInMemory()
        {
            var (src, pidIdx, nameIdx, refIdx, viewIdx, linkedIdx) = CreateDemoContext();

            var a = src.CreateEntity("NPC");
            a.AddComponent(nameIdx, new NameComponent { Name = "A" });

            var b = src.CreateEntity("NPC");
            b.AddComponent(nameIdx, new NameComponent { Name = "B" });

            var r = src.CreateEntity("Enemy");
            r.AddComponent(refIdx, new RefComponent
            {
                Target = a,
                Enemies = new List<Entitas.Entity> { a, b },
                Stats = new Dictionary<string, int> { ["hp"] = 100, ["mp"] = 50 }
            });
            r.AddComponent(viewIdx, new ViewPrefabComponent { Id = "Prefab_X" });

            // 在同一个 provider 中注册多个 adapter（按不同 classKey 路由）
            var provider = new ClassKeyAdapterProvider()
                .Register("Enemy", new EnemyAdapter())
                .Register("NPC", new NpcAdapter())
                .Register("Player", new PlayerAdapter());

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true, AdapterProvider = provider };

            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)src }, systems: null, output: ms, dumpJson:true);

            // 校验 JSON: 包含 class=Enemy 且组件自定义 data.prefab
            ms.Position = 0;
            using (var doc = JsonDocument.Parse(ms))
            {
                var root = doc.RootElement;
                var hasEnemyClass = root
                    .GetProperty("contexts").EnumerateArray()
                    .SelectMany(c => c.GetProperty("entities").EnumerateArray())
                    .Any(ej => ej.TryGetProperty("class", out var cv) && cv.GetString() == "Enemy");
                hasEnemyClass.Should().BeTrue();

                var hasPrefabField = root
                    .GetProperty("contexts").EnumerateArray()
                    .SelectMany(c => c.GetProperty("entities").EnumerateArray())
                    .SelectMany(ej => ej.GetProperty("components").EnumerateArray())
                    .Any(comp => comp.GetProperty("type").GetString() == typeof(ViewPrefabComponent).FullName
                                 && comp.GetProperty("data").TryGetProperty("prefab", out _));
                hasPrefabField.Should().BeTrue();
            }

            // 读取到新上下文
            var (dst, _, _, _, _, _) = CreateDemoContext();
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

            var loaded = dst.GetEntities();
            loaded.Length.Should().Be(3);

            Entity withRef = null;
            foreach (var e in loaded)
                if (e.HasComponent(refIdx)) { withRef = e; break; }
            withRef.Should().NotBeNull();

            var rc = (RefComponent)withRef.GetComponent(refIdx);
            ((NameComponent)rc.Target.GetComponent(nameIdx)).Name.Should().Be("A");
            rc.Enemies.Should().HaveCount(2);

            withRef.HasComponent(viewIdx).Should().BeTrue();
            withRef.HasComponent(linkedIdx).Should().BeTrue();
            ((ViewPrefabComponent)withRef.GetComponent(viewIdx)).Id.Should().Be("Prefab_X");
    }
}

    // 适配器与 Provider（按 ClassKey 选择）
    sealed class EnemyAdapter : IEntitySerializationAdapter
    {
        public bool TrySerialize(Entitas.Entity e, SerializationContext sctx, Utf8JsonWriter writer)
        {
            if (e.ClassKey != "Enemy") return false;

            writer.WriteStartObject();
            writer.WriteString("pid", sctx.GetId(e));
            writer.WriteString("class", e.ClassKey);
            writer.WritePropertyName("components");
            writer.WriteStartArray();

            // 其余组件使用默认反射（排除 ViewPrefabComponent）
            JsonEntitySerializer.WriteComponentsReflective(
                e, sctx, writer,
                c => c.GetType() != typeof(ViewPrefabComponent)
            );

            // 自定义写 ViewPrefab：将 data.Id 改为 data.prefab
            var types = e.ContextInfo.ComponentTypes;
            var idx = Array.IndexOf(types, typeof(ViewPrefabComponent));
            if (idx >= 0 && e.HasComponent(idx))
            {
                var vp = (ViewPrefabComponent)e.GetComponent(idx);
                writer.WriteStartObject();
                writer.WriteString("type", typeof(ViewPrefabComponent).FullName);
                writer.WritePropertyName("data");
                writer.WriteStartObject();
                writer.WriteString("prefab", vp.Id);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            return true;
        }

        public bool TryDeserialize(Entitas.Entity e, DeserializationContext dctx, JsonElement entityJson)
        {
            var hasClass = entityJson.TryGetProperty("class", out var cv) && cv.GetString() == "Enemy";
            if (!hasClass) return false;

            JsonEntitySerializer.PopulateComponentsReflective(
                e, dctx, entityJson,
                typeFullName => typeFullName != typeof(ViewPrefabComponent).FullName
            );

            if (entityJson.TryGetProperty("components", out var arr))
            {
                foreach (var c in arr.EnumerateArray())
                {
                    if (c.TryGetProperty("type", out var t) && t.GetString() == typeof(ViewPrefabComponent).FullName)
                    {
                        var data = c.GetProperty("data");
                        var prefab = data.TryGetProperty("prefab", out var p) ? p.GetString() : null;
                        if (!string.IsNullOrEmpty(prefab))
                        {
                            var types = e.ContextInfo.ComponentTypes;
                            var idx = Array.IndexOf(types, typeof(ViewPrefabComponent));
                            if (idx >= 0)
                            {
                                var vp = (ViewPrefabComponent)e.CreateComponent(idx, typeof(ViewPrefabComponent));
                                vp.Id = prefab;
                                e.AddComponent(idx, vp);
                            }
                        }
                    }
                }
            }

            return true;
        }

        public void AfterDeserialized(Entitas.Entity e, DeserializationContext dctx)
        {
            var idx = Array.IndexOf(e.ContextInfo.ComponentTypes, typeof(LinkedTagComponent));
            if (idx >= 0 && !e.HasComponent(idx))
                e.AddComponent(idx, new LinkedTagComponent());
        }
    }

    sealed class ClassKeyAdapterProvider : IEntitySerializationAdapterProvider
    {
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, IEntitySerializationAdapter> _map
            = new System.Collections.Concurrent.ConcurrentDictionary<string, IEntitySerializationAdapter>();

        public ClassKeyAdapterProvider Register(string classKey, IEntitySerializationAdapter adapter)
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

    // 另一个适配器：NPC（这里示例不接管写入/读取，仅在 After 阶段做收尾）
    sealed class NpcAdapter : IEntitySerializationAdapter
    {
        public bool TrySerialize(Entitas.Entity e, SerializationContext sctx, Utf8JsonWriter writer)
            => false; // 回退默认反射

        public bool TryDeserialize(Entitas.Entity e, DeserializationContext dctx, JsonElement entityJson)
            => false; // 回退默认反射

        public void AfterDeserialized(Entitas.Entity e, DeserializationContext dctx)
        {
            // 示例：NPC 也打上 LinkedTag（若存在该组件）
            var idx = Array.IndexOf(e.ContextInfo.ComponentTypes, typeof(LinkedTagComponent));
            if (idx >= 0 && !e.HasComponent(idx))
                e.AddComponent(idx, new LinkedTagComponent());
        }
    }

    // 另一个适配器：Player（此处完全不做事，仅作为演示可注册更多 provider）
    sealed class PlayerAdapter : IEntitySerializationAdapter
    {
        public bool TrySerialize(Entitas.Entity e, SerializationContext sctx, Utf8JsonWriter writer) => false;
        public bool TryDeserialize(Entitas.Entity e, DeserializationContext dctx, JsonElement entityJson) => false;
        public void AfterDeserialized(Entitas.Entity e, DeserializationContext dctx) { }
    }

    // 注：若需要模块化拆分，也可在外层组合多个 provider；此处演示为“单 provider，多 adapter”。
}
