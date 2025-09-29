using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Xunit;
using Entitas.Serialization;
using System.Text.Json;
using System.Linq;

namespace Entitas.Serialization.Tests
{
    // 测试用组件：持久ID
    public sealed class PersistentIdComponent : IComponent, IPersistentIdComponent
    {
        public string Id { get; set; }
    }

    // 测试用组件：名称
    public sealed class NameComponent : IComponent
    {
        public string Name;
    }

    // 测试用组件：引用 + 集合
    public sealed class RefComponent : IComponent
    {
        public Entitas.Entity Target;
        public List<Entitas.Entity> Enemies;
        public Dictionary<string, int> Stats;
    }

    // 额外：用于演示“特定实体的自定义序列化/反序列化”的组件
    public sealed class ViewPrefabComponent : IComponent
    {
        public string Id;
    }

    // 额外：用于演示“After 钩子”在实体完全恢复后做标记
    public sealed class LinkedTagComponent : IComponent { }

    public partial class SerializationRoundtripTests
    {
        static (Context<Entity> ctx, int pidIdx, int nameIdx, int refIdx) CreateTestContext()
        {
            // 组件布局：0=PersistentId, 1=Name, 2=Ref
            var types = new[] { typeof(PersistentIdComponent), typeof(NameComponent), typeof(RefComponent) };
            var names = new[] { "PersistentId", "Name", "Ref" };
            var info = new ContextInfo("Test", names, types);
            var ctx = new Context<Entity>(types.Length, 0, info, SafeAERC.Delegate, () => new Entity());
            return (ctx, 0, 1, 2);
        }

        [Fact]
        public void Save_WithWriteBackPersistentId_AddsComponent()
        {
            var (ctx, pidIdx, nameIdx, _) = CreateTestContext();
            var e = ctx.CreateEntity();
            e.AddComponent(nameIdx, new NameComponent { Name = "Player" });

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)ctx }, systems: null, output: ms);

            e.HasComponent(pidIdx).Should().BeTrue();
            var pid = (PersistentIdComponent)e.GetComponent(pidIdx);
            pid.Id.Should().NotBeNullOrEmpty();
        }

        [Fact]
        public void Roundtrip_PreservesReferences_Collections_AndNames()
        {
            var (srcCtx, pidIdx, nameIdx, refIdx) = CreateTestContext();

            var a = srcCtx.CreateEntity();
            a.AddComponent(nameIdx, new NameComponent { Name = "A" });

            var b = srcCtx.CreateEntity();
            b.AddComponent(nameIdx, new NameComponent { Name = "B" });

            var r = srcCtx.CreateEntity();
            r.AddComponent(refIdx, new RefComponent
            {
                Target = a,
                Enemies = new List<Entitas.Entity> { a, b },
                Stats = new Dictionary<string, int> { ["hp"] = 100, ["mp"] = 50 }
            });

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)srcCtx }, systems: null, output: ms);

            // 目标上下文（空）
            var (dstCtx, _, _, _) = CreateTestContext();
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dstCtx }, systems: null, input: ms);

            var loaded = dstCtx.GetEntities();
            loaded.Length.Should().Be(3);

            // 找到拥有 RefComponent 的实体
            Entity withRef = null;
            foreach (var e in loaded)
                if (e.HasComponent(refIdx)) { withRef = e; break; }
            withRef.Should().NotBeNull();

            var refComp = (RefComponent)withRef.GetComponent(refIdx);
            refComp.Should().NotBeNull();
            refComp.Target.Should().NotBeNull();
            var targetName = (NameComponent)refComp.Target.GetComponent(nameIdx);
            targetName.Name.Should().Be("A");

            refComp.Enemies.Should().HaveCount(2);
            var e0Name = (NameComponent)refComp.Enemies[0].GetComponent(nameIdx);
            var e1Name = (NameComponent)refComp.Enemies[1].GetComponent(nameIdx);
            new[] { e0Name.Name, e1Name.Name }.Should().BeEquivalentTo(new[] { "A", "B" });

            refComp.Stats.Should().ContainKey("hp").And.ContainKey("mp");
            refComp.Stats["hp"].Should().Be(100);
            refComp.Stats["mp"].Should().Be(50);
        }

        [Fact]
        public void SaveWithSystems_PausesAndResumes_ReactiveSystems()
        {
            var (ctx, pidIdx, nameIdx, refIdx) = CreateTestContext();
            ctx.CreateEntity().AddComponent(nameIdx, new NameComponent { Name = "X" });

            var spy = new SpyReactiveSystem();
            var systems = new Systems().Add(spy);

            var serializer = new JsonEntitySerializer();
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)ctx }, systems, ms);

            spy.Deactivated.Should().Be(1);
            spy.Activated.Should().Be(1);
        }

        [Fact]
        public void SaveWithDump_Writes_PrettyJson_File()
        {
            var (ctx, pidIdx, nameIdx, refIdx) = CreateTestContext();
            var a = ctx.CreateEntity();
            a.AddComponent(nameIdx, new NameComponent { Name = "Dump" });

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();

            var dumpPath = Path.Combine(Path.GetTempPath(), $"entitas_dump_{Guid.NewGuid():N}.json");
            try
            {
                SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)ctx }, systems: null, output: ms, dumpJson: true, dumpFilePath: dumpPath, dumpIndented: true);
                File.Exists(dumpPath).Should().BeTrue();

                var text = File.ReadAllText(dumpPath);
                text.Should().Contain("\n"); // 粗略判断：包含换行即大概率为美化过的 JSON

                // 还能被解析
                using var doc = JsonDocument.Parse(text);
                doc.RootElement.TryGetProperty("contexts", out _).Should().BeTrue();
            }
            finally
            {
                //if (File.Exists(dumpPath))
                //    File.Delete(dumpPath);
            }
        }

        sealed class SpyReactiveSystem : IReactiveSystem
        {
            public int Activated { get; private set; }
            public int Deactivated { get; private set; }
            public int Cleared { get; private set; }
            public void Activate() => Activated += 1;
            public void Deactivate() => Deactivated += 1;
            public void Clear() => Cleared += 1;
            public void Execute() { }
        }

        // ---------------- 完整示例：整合回写PID + 引用与集合 + 自定义实体序列化 + dumpJson ----------------

        // 自定义 typed Entity（模拟生成器产物），实现三个实体级扩展方法：
        // TryCustomSerialize / TryCustomDeserialize / OnAfterEntityDeserialized
        // 说明：这里的写法采用“components 数组 + 自定义 ViewPrefab 条目（data.prefab 而非 Id）”
        // 其余组件全部通过反射辅助方法写入 / 回填。
    }
}

namespace Demo
{
    using System;
    using System.Text.Json;
    using Entitas.Serialization;
    using Entitas.Serialization.Tests; // 复用测试里声明的组件类型

    public sealed class Entity : Entitas.Entity
    {
        // 保存：完整写出 entity 对象（pid + components[]）
        public bool TryCustomSerialize(object context, object writerObj)
        {
            var sctx = (SerializationContext)context;
            var writer = (Utf8JsonWriter)writerObj;

            writer.WriteStartObject();
            writer.WriteString("pid", sctx.GetId(this));
            writer.WritePropertyName("components");
            writer.WriteStartArray();

            // 其余组件使用默认反射（排除 ViewPrefabComponent）
            JsonEntitySerializer.WriteComponentsReflective(
                this,
                sctx,
                writer,
                c => c.GetType() != typeof(ViewPrefabComponent)
            );

            // 自定义写 ViewPrefab：将 data.Id 改为 data.prefab
            ViewPrefabComponent vp = null;
            var comps = this.GetComponents();
            for (var i = 0; i < comps.Length; i++)
                if (comps[i] is ViewPrefabComponent vpc) { vp = vpc; break; }

            if (vp != null)
            {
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
            return true; // 告知已接管
        }

        // 加载：反射回填其余组件，再按自定义格式回填 ViewPrefab
        public bool TryCustomDeserialize(object context, object json)
        {
            var dctx = (DeserializationContext)context;
            var entityJson = (JsonElement)json;

            JsonEntitySerializer.PopulateComponentsReflective(
                this,
                dctx,
                entityJson,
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
                            // 建立 type->index 映射并添加组件
                            var idx = Array.IndexOf(this.ContextInfo.ComponentTypes, typeof(ViewPrefabComponent));
                            if (idx >= 0)
                            {
                                var vp = (ViewPrefabComponent)this.CreateComponent(idx, typeof(ViewPrefabComponent));
                                vp.Id = prefab;
                                this.AddComponent(idx, vp);
                            }
                        }
                    }
                }
            }

            return true; // 告知已接管
        }

        // 实体完全恢复后：打一个 LinkedTag 标记（模拟 Link 完成）
        public void OnAfterEntityDeserialized(object context)
        {
            var idx = Array.IndexOf(this.ContextInfo.ComponentTypes, typeof(LinkedTagComponent));
            if (idx >= 0 && !this.HasComponent(idx))
                this.AddComponent(idx, new LinkedTagComponent());
        }
    }
}

namespace Entitas.Serialization.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;
    using FluentAssertions;
    using Xunit;
    using Demo; // 使用 Demo.Entity 作为 typed entity

    public partial class SerializationRoundtripTests
    {
        static (Context<Entity> ctx, int pidIdx, int nameIdx, int refIdx, int viewIdx, int linkedIdx) CreateDemoContext()
        {
            var types = new[] { typeof(PersistentIdComponent), typeof(NameComponent), typeof(RefComponent), typeof(ViewPrefabComponent), typeof(LinkedTagComponent) };
            var names = new[] { "PersistentId", "Name", "Ref", "ViewPrefab", "LinkedTag" };
            var info = new ContextInfo("Demo", names, types);
            var ctx = new Context<Entity>(types.Length, 0, info, SafeAERC.Delegate, () => new Entity());
            return (ctx, 0, 1, 2, 3, 4);
        }

        [Fact]
        public void CompleteExample_CustomHooks_WithDumpJson()
        {
            var (src, pidIdx, nameIdx, refIdx, viewIdx, linkedIdx) = CreateDemoContext();

            // 构造实体：A、B 有 Name；R 有 Ref + ViewPrefab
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
            r.AddComponent(viewIdx, new ViewPrefabComponent { Id = "Prefab_X" });

            // 带暂停保存 + dumpJson
            var spy = new SpyReactiveSystem();
            var systems = new Systems().Add(spy);

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            var dumpPath = Path.Combine(Path.GetTempPath(), $"entitas_demo_dump_{Guid.NewGuid():N}.json");
            try
            {
                SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)src }, systems, ms, dumpJson: true, dumpFilePath: dumpPath, dumpIndented: true);

                // 断言暂停/恢复调用
                spy.Deactivated.Should().Be(1);
                spy.Activated.Should().Be(1);

                // 断言保存后，世界内回写了 pid 组件
                foreach (var e in src.GetEntities())
                    e.HasComponent(pidIdx).Should().BeTrue();

                // dump JSON 文件存在且包含自定义字段 "prefab"
                File.Exists(dumpPath).Should().BeTrue();
                using (var doc = JsonDocument.Parse(File.ReadAllText(dumpPath)))
                {
                    var root = doc.RootElement;
                    var hasPrefabField = root
                        .GetProperty("contexts").EnumerateArray()
                        .SelectMany(c => c.GetProperty("entities").EnumerateArray())
                        .SelectMany(e => e.GetProperty("components").EnumerateArray())
                        .Any(comp => comp.GetProperty("type").GetString() == typeof(ViewPrefabComponent).FullName
                                     && comp.GetProperty("data").TryGetProperty("prefab", out _));
                    hasPrefabField.Should().BeTrue();
                }

                // 加载到新的上下文
                ms.Position = 0;
                var (dst, _, _, _, _, _) = CreateDemoContext();
                SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

                var loaded = dst.GetEntities();
                loaded.Length.Should().Be(3);

                // 找到带 Ref 的实体
                Entity withRef = null;
                foreach (var e in loaded)
                    if (e.HasComponent(refIdx)) { withRef = e; break; }
                withRef.Should().NotBeNull();

                var rc = (RefComponent)withRef.GetComponent(refIdx);
                rc.Target.Should().NotBeNull();
                ((NameComponent)rc.Target.GetComponent(nameIdx)).Name.Should().Be("A");
                rc.Enemies.Should().HaveCount(2);
                new[]
                {
                    ((NameComponent)rc.Enemies[0].GetComponent(nameIdx)).Name,
                    ((NameComponent)rc.Enemies[1].GetComponent(nameIdx)).Name
                }.Should().BeEquivalentTo(new[] { "A", "B" });
                rc.Stats["hp"].Should().Be(100);
                rc.Stats["mp"].Should().Be(50);

                // 自定义反序列化 + After 钩子：应有 ViewPrefab 与 LinkedTag
                withRef.HasComponent(viewIdx).Should().BeTrue();
                withRef.HasComponent(linkedIdx).Should().BeTrue();
                ((ViewPrefabComponent)withRef.GetComponent(viewIdx)).Id.Should().Be("Prefab_X");
            }
            finally
            {
              //  if (File.Exists(dumpPath)) File.Delete(dumpPath);
            }
        }

    }
}
