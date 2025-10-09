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
    // 声明一个用于本测试的 Context（由生成器补全）
    namespace UniqueSer
    {
        partial class UniqueContext : IContext { }
    }

    // 声明一个 Unique 组件（无字段的 Tag 组件即可）并指定其 Context
    [Context(typeof(UniqueSer.UniqueContext))]
    [Unique]
    public sealed class UniqueFlagComponent : IComponent { }

    // 为该 Context 声明初始化方法（生成器会填充方法体，设置组件索引与静态表）
    public static partial class ContextInitialization
    {
        [ContextInitialization(typeof(UniqueSer.UniqueContext))]
        public static partial void InitializeUniqueContext();
    }

    public class UniqueComponentSerializationTests
    {
        [Fact]
        public void UniqueComponent_Tag_Roundtrip_Serializes_And_RemainsUnique()
        {
            // 生成器初始化：注册组件索引、赋值 ComponentTypes / ComponentNames
            ContextInitialization.InitializeUniqueContext();

            var ctx = new UniqueSer.UniqueContext();

            // 使用生成的 Unique API 设置唯一组件
            ctx.SetUniqueFlag();
            ctx.HasUniqueFlag().Should().BeTrue();
            var uniqueEntity = ctx.GetUniqueFlagEntity();
            uniqueEntity.Should().NotBeNull();

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)ctx }, systems: null, output: ms, dumpJson: true);

            // JSON 中应包含 UniqueFlagComponent 的条目
            ms.Position = 0;
            using (var doc = JsonDocument.Parse(ms))
            {
                var hasUniqueComp = doc.RootElement
                    .GetProperty("contexts").EnumerateArray().First()
                    .GetProperty("entities").EnumerateArray().First()
                    .GetProperty("components").EnumerateArray()
                    .Any(x => x.GetProperty("type").GetString() == typeof(UniqueFlagComponent).FullName);
                hasUniqueComp.Should().BeTrue();
            }

            // 读回新上下文并验证仍保持唯一
            ContextInitialization.InitializeUniqueContext();
            var dst = new UniqueSer.UniqueContext();
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

            dst.HasUniqueFlag().Should().BeTrue();
            var loadedUnique = dst.GetUniqueFlagEntity();
            loadedUnique.Should().NotBeNull();

            // 确认仅有一个实体带有 UniqueFlagComponent
            var types = dst.ContextInfo.ComponentTypes;
            var idx = System.Array.IndexOf(types, typeof(UniqueFlagComponent));
            idx.Should().BeGreaterThanOrEqualTo(0);
            var all = dst.GetEntities();
            all.Count(e => e.HasComponent(idx)).Should().Be(1);
        }
    }
}

