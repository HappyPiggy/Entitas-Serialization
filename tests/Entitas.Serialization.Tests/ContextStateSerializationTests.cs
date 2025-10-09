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

    // 自定义 Context，声明一些需要序列化的公共实例变量
    sealed class State_DemoContext : Context<Entity>
    {
        public int Level;
        public string Scene { get; set; }
        public Entity Main;

        public State_DemoContext(int totalComponents, int startCreationIndex, ContextInfo info, Func<Entity, IAERC> aerc, Func<Entity> factory)
            : base(totalComponents, startCreationIndex, info, aerc, () => new Entity()) { }
    }

    public class ContextStateSerializationTests
    {
        static (State_DemoContext ctx, int pidIdx, int nameIdx) CreateContext()
        {
            var types = new[] { typeof(State_PersistentIdComponent), typeof(State_NameComponent) };
            var names = new[] { "PersistentId", "Name" };
            var info = new ContextInfo("StateDemo", names, types);
            var ctx = new State_DemoContext(types.Length, 0, info, SafeAERC.Delegate, () => new Entity());
            return (ctx, 0, 1);
        }

        [Fact]
        public void SaveLoad_SerializesContextVars_And_ClearsTargetContext()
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

            // 设定 context 级变量
            src.Level = 5;
            src.Scene = "S1";
            src.Main = e0;

            // 保存
            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)src }, systems: null, output: ms);

            // JSON 中应包含 vars 节点
            ms.Position = 0;
            using (var doc = JsonDocument.Parse(ms))
            {
                var ctxElem = doc.RootElement.GetProperty("contexts").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "StateDemo");
                ctxElem.TryGetProperty("vars", out _).Should().BeTrue();
            }

            // 目标上下文：预先有不同的变量与一个实体，验证读取会自动清空并覆盖变量
            var (dst, _, _) = CreateContext();
            dst.Level = 999;
            dst.Scene = "Wrong";
            dst.CreateEntity(); // 预置一个实体，读取时应被清空

            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

            var loaded = dst.GetEntities();
            loaded.Length.Should().Be(2, "加载应只包含保存时存在的2个实体，并在读取前清空已有上下文");
            loaded.Select(e => ((State_NameComponent)e.GetComponent(nameIdx)).Name)
                  .OrderBy(x => x).Should().BeEquivalentTo(new[] { "A", "C" });

            // 上下文变量应被覆盖还原，并能解析实体引用
            dst.Level.Should().Be(5);
            dst.Scene.Should().Be("S1");
            dst.Main.Should().NotBeNull();
            ((State_NameComponent)dst.Main.GetComponent(nameIdx)).Name.Should().Be("A");
        }
    }
}
