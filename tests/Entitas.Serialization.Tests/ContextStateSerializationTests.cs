using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Entitas;
using Entitas.Serialization;
using FluentAssertions;
using Xunit;

namespace Entitas.Serialization.Tests
{
    // 为本测试专用的简单组件类型，避免与其他测试命名冲突
    public sealed class State_PersistentIdComponent : IComponent, IPersistentIdComponent { public string Id { get; set; } }
    public sealed class State_NameComponent : IComponent { public string Name; }

    public class ContextStateSerializationTests
    {
        static (Context<Entity> ctx, int pidIdx, int nameIdx) CreateContext()
        {
            var types = new[] { typeof(State_PersistentIdComponent), typeof(State_NameComponent) };
            var names = new[] { "PersistentId", "Name" };
            var info = new ContextInfo("StateDemo", names, types);
            var ctx = new Context<Entity>(types.Length, 0, info, SafeAERC.Delegate, () => new Entity());
            return (ctx, 0, 1);
        }

        [Fact]
        public void SaveLoad_PreservesCreationIndex_And_ClearsTargetContext()
        {
            // 准备源上下文：创建3个实体（其中销毁1个），使 creationIndex = 3，但实体数=2
            var (src, pidIdx, nameIdx) = CreateContext();
            var e0 = src.CreateEntity();
            var c0 = (State_NameComponent)e0.CreateComponent(nameIdx, typeof(State_NameComponent));
            c0.Name = "A"; e0.AddComponent(nameIdx, c0);

            var e1 = src.CreateEntity();
            var c1 = (State_NameComponent)e1.CreateComponent(nameIdx, typeof(State_NameComponent));
            c1.Name = "B"; e1.AddComponent(nameIdx, c1);

            var e2 = src.CreateEntity();
            var c2 = (State_NameComponent)e2.CreateComponent(nameIdx, typeof(State_NameComponent));
            c2.Name = "C"; e2.AddComponent(nameIdx, c2);

            // 销毁中间的一个实体
            e1.Destroy();

            // 保存
            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)src }, systems: null, output: ms);

            // 目标上下文：预先有实体，验证读取会自动清空
            var (dst, _, _) = CreateContext();
            dst.CreateEntity(); // 预置一个实体，读取时应被清空

            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

            var loaded = dst.GetEntities();
            loaded.Length.Should().Be(2, "加载应只包含保存时存在的2个实体，并在读取前清空已有上下文");
            loaded.Select(e => ((State_NameComponent)e.GetComponent(nameIdx)).Name)
                  .OrderBy(x => x).Should().BeEquivalentTo(new[] { "A", "C" });

            // 新建实体的 Id 应为 3（源的 creationIndex），而非 2（按实体数推算）
            var nx = dst.CreateEntity();
            nx.Id.Should().Be(3);
        }

        [Fact]
        public void Load_Version1_WithoutState_FallsBackAndStillLoads()
        {
            var (src, pidIdx, nameIdx) = CreateContext();
            var e0 = src.CreateEntity();
            var c0 = (State_NameComponent)e0.CreateComponent(nameIdx, typeof(State_NameComponent));
            c0.Name = "A"; e0.AddComponent(nameIdx, c0);

            var e1 = src.CreateEntity();
            var c1 = (State_NameComponent)e1.CreateComponent(nameIdx, typeof(State_NameComponent));
            c1.Name = "B"; e1.AddComponent(nameIdx, c1);

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)src }, systems: null, output: ms);

            // 将保存的数据转为 schema v1（移除 state，并将 version=1）
            ms.Position = 0;
            using var doc = JsonDocument.Parse(ms);
            using var msV1 = new MemoryStream();
            using (var writer = new Utf8JsonWriter(msV1))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WritePropertyName("contexts");
                writer.WriteStartArray();
                foreach (var ctxElem in doc.RootElement.GetProperty("contexts").EnumerateArray())
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", ctxElem.GetProperty("name").GetString());
                    writer.WritePropertyName("entities");
                    writer.WriteStartArray();
                    foreach (var ent in ctxElem.GetProperty("entities").EnumerateArray())
                        ent.WriteTo(writer);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            var (dst, _, _) = CreateContext();
            msV1.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: msV1);

            var loaded = dst.GetEntities();
            loaded.Length.Should().Be(2);
            loaded.Select(e => ((State_NameComponent)e.GetComponent(nameIdx)).Name)
                  .OrderBy(x => x).Should().BeEquivalentTo(new[] { "A", "B" });

            // v1 无 state 时，不保证恢复 creationIndex，仅保证能读取
            var nx = dst.CreateEntity();
            nx.Id.Should().Be(2);
        }
    }
}

