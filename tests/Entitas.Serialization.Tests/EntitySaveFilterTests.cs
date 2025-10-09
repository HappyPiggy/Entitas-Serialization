using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Entitas;
using Entitas.Serialization;
using FluentAssertions;
using Xunit;

namespace Entitas.Serialization.Tests
{
    // 简单组件
    public sealed class Flt_PersistentId : IComponent, IPersistentIdComponent { public string Id { get; set; } }
    public sealed class Flt_Name : IComponent { public string Name; }

    public class EntitySaveFilterTests
    {
        static (Context<Entity> ctx, int pidIdx, int nameIdx) CreateContext()
        {
            var types = new[] { typeof(Flt_PersistentId), typeof(Flt_Name) };
            var names = new[] { "PersistentId", "Name" };
            var info = new ContextInfo("FilterCtx", names, types);
            var ctx = new Context<Entity>(types.Length, 0, info, SafeAERC.Delegate, () => new Entity());
            return (ctx, 0, 1);
        }

        static Entity Make(Context<Entity> ctx, int nameIdx, string classKey, string name)
        {
            var e = string.IsNullOrEmpty(classKey) ? ctx.CreateEntity() : ctx.CreateEntity(classKey);
            var c = (Flt_Name)e.CreateComponent(nameIdx, typeof(Flt_Name));
            c.Name = name;
            e.AddComponent(nameIdx, c);
            return e;
        }

        [Fact]
        public void Blacklist_By_ClassKey_Skips_Entities()
        {
            var (src, _, nameIdx) = CreateContext();
            Make(src, nameIdx, "Enemy", "E");
            Make(src, nameIdx, "NPC", "N");
            Make(src, nameIdx, null, "U");

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            serializer.ClassKeyBlacklist = new HashSet<string> { "Enemy" };

            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)src }, systems: null, output: ms);

            var (dst, _, _) = CreateContext();
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

            var names = dst.GetEntities().Select(e => ((Flt_Name)e.GetComponent(nameIdx)).Name).OrderBy(x => x).ToArray();
            names.Should().BeEquivalentTo(new[] { "N", "U" });
        }

        [Fact]
        public void Whitelist_By_ClassKey_Only_Contains_Listed()
        {
            var (src, _, nameIdx) = CreateContext();
            Make(src, nameIdx, "Enemy", "E");
            Make(src, nameIdx, "NPC", "N");
            Make(src, nameIdx, null, "U");

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            serializer.ClassKeyWhitelist = new HashSet<string> { "NPC" };

            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)src }, systems: null, output: ms);

            var (dst, _, _) = CreateContext();
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

            var ents = dst.GetEntities();
            ents.Length.Should().Be(1);
            ((Flt_Name)ents[0].GetComponent(nameIdx)).Name.Should().Be("N");
        }

        [Fact]
        public void Custom_Predicate_Filter_Includes_By_Name_Prefix()
        {
            var (src, _, nameIdx) = CreateContext();
            Make(src, nameIdx, null, "Alice");
            Make(src, nameIdx, null, "Bob");
            Make(src, nameIdx, null, "Anna");

            var serializer = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            serializer.EntityFilter = (ctx, e, sctx) =>
            {
                var c = (Flt_Name)e.GetComponent(nameIdx);
                return c.Name.StartsWith("A");
            };

            using var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(serializer, new[] { (IContext)src }, systems: null, output: ms);

            var (dst, _, _) = CreateContext();
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(serializer, new[] { (IContext)dst }, systems: null, input: ms);

            var names = dst.GetEntities().Select(e => ((Flt_Name)e.GetComponent(nameIdx)).Name).OrderBy(x => x).ToArray();
            names.Should().BeEquivalentTo(new[] { "Alice", "Anna" });
        }
    }
}

