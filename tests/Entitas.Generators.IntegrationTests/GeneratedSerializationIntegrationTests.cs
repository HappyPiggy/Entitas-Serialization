using System.IO;
using System.Linq;
using System.Text.Json;
using Entitas;
using Entitas.Generators.Attributes;
using Entitas.Serialization;
using FluentAssertions;
using Xunit;

namespace Entitas.Generators.IntegrationTests
{
    // 声明 Context（由生成器补全）
    namespace GenSer
    {
        partial class SerContext : IContext { }
    }

    // 声明组件（由生成器为该 Context 生成强类型 API 与序列化注册）
    [Context(typeof(GenSer.SerContext))]
    public sealed class FooComponent : IComponent
    {
        public int X;
        public string Y { get; set; }
    }

    // 声明上下文初始化方法（生成器会填充方法体，并在其中注册序列化快路径）
    public static partial class ContextInitialization
    {
        [ContextInitialization(typeof(GenSer.SerContext))]
        public static partial void InitializeSerContext();
    }

    public class GeneratedSerializationIntegrationTests
    {
        [Fact]
        public void Generator_Registers_WriterReader_And_Serialization_Roundtrips()
        {
            // 生成器应在初始化方法中注册 FooComponent
            GeneratedSerializationRegistry.Clear();
            ContextInitialization.InitializeSerContext();
            GeneratedSerializationRegistry.IsRegistered(typeof(FooComponent)).Should().BeTrue();

            var ctx = new GenSer.SerContext();
            var e = ctx.CreateEntity();
            // 使用生成的强类型 API 添加组件
            e.AddFoo(42, "hello");

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)ctx }, systems: null, output: ms);

            // JSON 应包含 Foo 的字段 X/Y（默认形状）
            ms.Position = 0;
            using (var doc = JsonDocument.Parse(ms))
            {
                var data = doc.RootElement
                    .GetProperty("contexts").EnumerateArray().First()
                    .GetProperty("entities").EnumerateArray().First()
                    .GetProperty("components").EnumerateArray().First()
                    .GetProperty("data");
                data.TryGetProperty("X", out _).Should().BeTrue();
                data.TryGetProperty("Y", out _).Should().BeTrue();
            }

            // 读回新上下文并验证
            var dst = new GenSer.SerContext();
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);
            var loaded = dst.GetEntities();
            loaded.Length.Should().Be(1);
            loaded[0].HasFoo().Should().BeTrue();
            var c = loaded[0].GetFoo();
            c.X.Should().Be(42);
            c.Y.Should().Be("hello");
        }
    }
}

