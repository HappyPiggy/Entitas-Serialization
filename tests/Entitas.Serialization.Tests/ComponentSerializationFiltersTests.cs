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
    // 基础组件
    public sealed class PersistentIdComponent_FS : IComponent, IPersistentIdComponent { public string Id { get; set; } }

    // 整个组件不序列化
    [DontSerializeComponent]
    public sealed class EphemeralComponent : IComponent { public int Value; }

    // 仅字段/属性标记不序列化
    public sealed class MixedComponent : IComponent
    {
        public int Kept;
        [DontSerialize]
        public int Hidden;

        public string Text { get; set; }
        [DontSerialize]
        public string Secret { get; set; }
    }

    public class ComponentSerializationFiltersTests
    {
        static Context<Entity> CreateContext_With(params Type[] compTypes)
        {
            var names = compTypes.Select(t => t.Name.Replace("Component", string.Empty)).ToArray();
            var info = new ContextInfo("FilterTest", names, compTypes);
            return new Context<Entity>(compTypes.Length, 0, info, SafeAERC.Delegate, () => new Entity());
        }

        [Fact]
        public void DontSerializeComponent_SkipsWholeComponent_OnSave_AndNotReaddedOnLoad()
        {
            var types = new[] { typeof(PersistentIdComponent_FS), typeof(MixedComponent), typeof(EphemeralComponent) };
            var ctx = CreateContext_With(types);
            var pidIdx = Array.IndexOf(types, typeof(PersistentIdComponent_FS));
            var mixedIdx = Array.IndexOf(types, typeof(MixedComponent));
            var ephIdx = Array.IndexOf(types, typeof(EphemeralComponent));

            var e = ctx.CreateEntity();
            var mixed = (MixedComponent)e.CreateComponent(mixedIdx, typeof(MixedComponent));
            mixed.Kept = 7; mixed.Hidden = 9; mixed.Text = "T"; mixed.Secret = "S";
            e.AddComponent(mixedIdx, mixed);
            var eph = (EphemeralComponent)e.CreateComponent(ephIdx, typeof(EphemeralComponent));
            eph.Value = 42;
            e.AddComponent(ephIdx, eph);

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)ctx }, systems: null, output: ms, dumpJson:true);

            // JSON 中不应包含 EphemeralComponent
            ms.Position = 0;
            using (var doc = JsonDocument.Parse(ms))
            {
                var root = doc.RootElement;
                var hasEph = root
                    .GetProperty("contexts").EnumerateArray()
                    .SelectMany(c => c.GetProperty("entities").EnumerateArray())
                    .SelectMany(ej => ej.GetProperty("components").EnumerateArray())
                    .Any(comp => comp.GetProperty("type").GetString() == typeof(EphemeralComponent).FullName);
                hasEph.Should().BeFalse();
            }

            // 加载到新上下文，不应回填 EphemeralComponent
            var dst = CreateContext_With(types);
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

            var loaded = dst.GetEntities();
            loaded.Length.Should().Be(1);
            loaded[0].HasComponent(mixedIdx).Should().BeTrue();
            loaded[0].HasComponent(ephIdx).Should().BeFalse();
        }

        [Fact]
        public void DontSerialize_SkipsMembers_ButKeepsOthers()
        {
            var types = new[] { typeof(PersistentIdComponent_FS), typeof(MixedComponent) };
            var ctx = CreateContext_With(types);
            var mixedIdx = Array.IndexOf(types, typeof(MixedComponent));

            var e = ctx.CreateEntity();
            var m = (MixedComponent)e.CreateComponent(mixedIdx, typeof(MixedComponent));
            m.Kept = 5; m.Hidden = 9; m.Text = "Hello"; m.Secret = "World";
            e.AddComponent(mixedIdx, m);

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)ctx }, systems: null, output: ms);

            // JSON data 中应包含 Kept 与 Text；不包含 Hidden 与 Secret
            ms.Position = 0;
            using (var doc = JsonDocument.Parse(ms))
            {
                var comp = doc.RootElement
                    .GetProperty("contexts").EnumerateArray().First()
                    .GetProperty("entities").EnumerateArray().First()
                    .GetProperty("components").EnumerateArray()
                    .First(x => x.GetProperty("type").GetString() == typeof(MixedComponent).FullName)
                    .GetProperty("data");

                comp.TryGetProperty("Kept", out _).Should().BeTrue();
                comp.TryGetProperty("Text", out _).Should().BeTrue();
                comp.TryGetProperty("Hidden", out _).Should().BeFalse();
                comp.TryGetProperty("Secret", out _).Should().BeFalse();
            }

            // 读回：被跳过的成员应为默认值
            var dst = CreateContext_With(types);
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);
            var loaded = dst.GetEntities();
            var lm = (MixedComponent)loaded[0].GetComponent(mixedIdx);
            lm.Kept.Should().Be(5);
            lm.Text.Should().Be("Hello");
            lm.Hidden.Should().Be(0); // int 默认值
            lm.Secret.Should().BeNull();
        }
    }
}

