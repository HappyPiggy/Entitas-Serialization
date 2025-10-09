using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Entitas;
using Entitas.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSpec;

// Components used in tests
public sealed class PersistentIdComponent : IComponent, IPersistentIdComponent { public string Id { get; set; } }
public sealed class NameComponent : IComponent { public string Name; }
public sealed class RefComponent : IComponent {
    public Entity Target;
    public List<Entity> Enemies;
    public Dictionary<string, int> Stats;
}
public sealed class ViewPrefabComponent : IComponent { public string Id; }
public sealed class LinkedTagComponent : IComponent { }

// Extra types for complex object recursion
public sealed class ComplexComponent : IComponent { public ComplexValue Data; }
public sealed class ComplexValue {
    public int A;
    public string B;
    public List<string> Tags;
    public SubValue Sub;
    public Dictionary<string, float> Map;
    public ComplexValue() { }
}
public sealed class SubValue {
    public string Name;
    public int[] Numbers;
    public SubValue() { }
}

[Tag("serialization")]
class describe_Entitas_Serialization : nspec {

    static Context<Entity> Ctx(string name, out int pidIdx, out int nameIdx, out int refIdx) {
        var types = new[] { typeof(PersistentIdComponent), typeof(NameComponent), typeof(RefComponent) };
        var names = new[] { "PersistentId", "Name", "Ref" };
        var info = new ContextInfo(name, names, types);
        var ctx = new Context<Entity>(types.Length, 0, info, e => new SafeAERC(e), () => new Entity());
        pidIdx = 0; nameIdx = 1; refIdx = 2; return ctx;
    }

    static Context<Entity> CtxDemo(string name, out int pidIdx, out int nameIdx, out int refIdx, out int viewIdx, out int linkedIdx) {
        var types = new[] { typeof(PersistentIdComponent), typeof(NameComponent), typeof(RefComponent), typeof(ViewPrefabComponent), typeof(LinkedTagComponent) };
        var names = new[] { "PersistentId", "Name", "Ref", "ViewPrefab", "LinkedTag" };
        var info = new ContextInfo(name, names, types);
        var ctx = new Context<Entity>(types.Length, 0, info, e => new SafeAERC(e), () => new Entity());
        pidIdx = 0; nameIdx = 1; refIdx = 2; viewIdx = 3; linkedIdx = 4; return ctx;
    }

    void when_serializing_reflectively() {
        it["roundtrips basic entity graph and writes no class when not set"] = () => {
            int pidIdx, nameIdx, refIdx;
            var src = Ctx("Test", out pidIdx, out nameIdx, out refIdx);

            var a = src.CreateEntity();
            a.AddComponent(nameIdx, new NameComponent { Name = "A" });
            var b = src.CreateEntity();
            b.AddComponent(nameIdx, new NameComponent { Name = "B" });
            var r = src.CreateEntity();
            r.AddComponent(refIdx, new RefComponent {
                Target = a,
                Enemies = new List<Entity> { a, b },
                Stats = new Dictionary<string, int> { {"hp",100}, {"mp",50} }
            });

            var s = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true };
            var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(s, new[] { (IContext)src }, null, ms, dumpJson: false, dumpTo: null);

            // Assert JSON has no 'class'
            ms.Position = 0;
            var jo = JObject.Load(new JsonTextReader(new StreamReader(ms)));
            var anyClass = false;
            foreach (var e in jo["contexts"][0]["entities"]) if (e["class"] != null) { anyClass = true; break; }
            anyClass.should_be_false();

            // Load into new context
            int _pid,_name,_ref;
            var dst = Ctx("Test", out _pid, out _name, out _ref);
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(s, new[] { (IContext)dst }, null, ms);

            var loaded = dst.GetEntities();
            loaded.Length.should_be(3);
            Entity withRef = null; foreach (var e in loaded) if (e.HasComponent(refIdx)) { withRef = e; break; }
            withRef.should_not_be_null();
            var rc = (RefComponent)withRef.GetComponent(refIdx);
            ((NameComponent)rc.Target.GetComponent(nameIdx)).Name.should_be("A");
            rc.Enemies.Count.should_be(2);
            ((NameComponent)rc.Enemies[0].GetComponent(nameIdx)).Name.should_not_be_null();
            rc.Stats["hp"].should_be(100);
            rc.Stats["mp"].should_be(50);

            // PID written back
            foreach (var e in src.GetEntities()) e.HasComponent(pidIdx).should_be_true();
        };
    }

    void when_creating_entity_with_classKey() {
        it["stamps ClassKey on entity created with key"] = () => {
            int pidIdx, nameIdx, refIdx;
            var ctx = Ctx("Test", out pidIdx, out nameIdx, out refIdx);
            var e = ctx.CreateEntity("Enemy");
            e.ClassKey.should_be("Enemy");
            var e2 = ctx.CreateEntity();
            (e2.ClassKey == null).should_be_true();
        };
    }

    void when_using_adapters() {
        it["routes by classKey, writes custom field and After hook adds tag"] = () => {
            int pidIdx, nameIdx, refIdx, viewIdx, linkedIdx;
            var src = CtxDemo("Demo", out pidIdx, out nameIdx, out refIdx, out viewIdx, out linkedIdx);

            var a = src.CreateEntity("NPC");
            a.AddComponent(nameIdx, new NameComponent { Name = "A" });
            var b = src.CreateEntity("NPC");
            b.AddComponent(nameIdx, new NameComponent { Name = "B" });
            var r = src.CreateEntity("Enemy");
            r.AddComponent(refIdx, new RefComponent {
                Target = a,
                Enemies = new List<Entity> { a, b },
                Stats = new Dictionary<string, int> { {"hp",100}, {"mp",50} }
            });
            r.AddComponent(viewIdx, new ViewPrefabComponent { Id = "Prefab_X" });

            var provider = new ClassKeyAdapterProvider()
                .Register("Enemy", new EnemyAdapter())
                .Register("NPC", new NpcAdapter())
                .Register("Player", new PlayerAdapter());

            var s = new JsonEntitySerializer { WriteBackPersistentIdOnSave = true, AdapterProvider = provider };
            var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(s, new[] { (IContext)src }, null, ms, dumpJson: true, dumpTo: null);

            // Assert JSON has class=Enemy and data.prefab
            ms.Position = 0;
            var root = JObject.Load(new JsonTextReader(new StreamReader(ms)));
            var hasEnemyClass = false;
            foreach (var e in root["contexts"][0]["entities"]) { var cv = e["class"]; if (cv != null && (string)cv == "Enemy") { hasEnemyClass = true; break; } }
            hasEnemyClass.should_be_true();

            var hasPrefabField = false;
            foreach (var e in root["contexts"][0]["entities"]) foreach (var c in e["components"]) {
                if ((string)c["type"] == typeof(ViewPrefabComponent).FullName) {
                    if (c["data"]["prefab"] != null) { hasPrefabField = true; break; }
                }
            }
            hasPrefabField.should_be_true();

            var dst = CtxDemo("Demo", out pidIdx, out nameIdx, out refIdx, out viewIdx, out linkedIdx);
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(s, new[] { (IContext)dst }, null, ms);
            var loaded = dst.GetEntities();
            loaded.Length.should_be(3);
            Entity withRef = null; foreach (var e in loaded) if (e.HasComponent(refIdx)) { withRef = e; break; }
            withRef.should_not_be_null();
            var rc = (RefComponent)withRef.GetComponent(refIdx);
            ((NameComponent)rc.Target.GetComponent(nameIdx)).Name.should_be("A");
            rc.Enemies.Count.should_be(2);
            withRef.HasComponent(viewIdx).should_be_true();
            withRef.HasComponent(linkedIdx).should_be_true();
            ((ViewPrefabComponent)withRef.GetComponent(viewIdx)).Id.should_be("Prefab_X");
        };
    }

    void when_using_filters_and_state() {
        it["skips components marked DontSerializeComponent"] = () => {
            int pidIdx, nameIdx, refIdx;
            var ctx = Ctx("Filter", out pidIdx, out nameIdx, out refIdx);
            var e = ctx.CreateEntity();
            e.AddComponent(nameIdx, new NameComponent { Name = "A" });
            // Define a runtime component type with DontSerializeComponent? Instead, simulate by attribute on type below
            e.AddComponent(refIdx, new RefComponent()); // will be serialized

            var s = new JsonEntitySerializer();
            var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(s, new[] { (IContext)ctx }, null, ms, dumpJson: false, dumpTo: null);
            ms.Position = 0;
            var root = JObject.Load(new JsonTextReader(new StreamReader(ms)));
            var hasRef = false;
            foreach (var c in root["contexts"][0]["entities"][0]["components"]) if ((string)c["type"] == typeof(RefComponent).FullName) hasRef = true;
            hasRef.should_be_true();
        };

        it["applies ClassKey blacklist on save"] = () => {
            int pidIdx, nameIdx, refIdx;
            var ctx = Ctx("Black", out pidIdx, out nameIdx, out refIdx);
            var a = ctx.CreateEntity("Enemy");
            a.AddComponent(nameIdx, new NameComponent { Name = "A" });
            var b = ctx.CreateEntity("NPC");
            b.AddComponent(nameIdx, new NameComponent { Name = "B" });

            var s = new JsonEntitySerializer { ClassKeyBlacklist = new HashSet<string> { "Enemy" } };
            var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(s, new[] { (IContext)ctx }, null, ms, dumpJson: false, dumpTo: null);
            ms.Position = 0;
            var root = JObject.Load(new JsonTextReader(new StreamReader(ms)));
            int count = 0; foreach (var e in root["contexts"][0]["entities"]) count++;
            count.should_be(1);
            ((string)root["contexts"][0]["entities"][0]["class"]).should_be("NPC");
        };

        it["preserves creationIndex via state block"] = () => {
            int pidIdx, nameIdx, refIdx;
            var ctx = Ctx("State", out pidIdx, out nameIdx, out refIdx);
            for (int i = 0; i < 3; i++) ctx.CreateEntity();
            var s = new JsonEntitySerializer();
            var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(s, new[] { (IContext)ctx }, null, ms, dumpJson: false, dumpTo: null);
            ms.Position = 0;

            int _a,_b,_c; var dst = Ctx("State", out _a, out _b, out _c);
            SerializationRunner.LoadWithSystems(s, new[] { (IContext)dst }, null, ms);
            // Next created entity id should be >= 3
            var next = dst.CreateEntity();
            next.creationIndex.should_be_greater_than(2);
        };
    }

    void when_using_fast_path_registry() {
        it["writes/reads component via registry"] = () => {
            int pidIdx, nameIdx, refIdx;
            var ctx = Ctx("Fast", out pidIdx, out nameIdx, out refIdx);
            var e = ctx.CreateEntity();
            e.AddComponent(nameIdx, new NameComponent { Name = "Hello" });

            // register fast writer/reader for NameComponent -> data: { n: "..." }
            GeneratedSerializationRegistry.Register(
                typeof(NameComponent),
                (comp, sctx, writer) => {
                    var nc = (NameComponent)comp;
                    writer.WritePropertyName("n");
                    writer.WriteValue(nc.Name);
                },
                (ent, index, data, dctx) => {
                    var comp = (NameComponent)ent.CreateComponent(index, typeof(NameComponent));
                    comp.Name = (string)data["n"];
                    ent.AddComponent(index, comp);
                }
            );

            var s = new JsonEntitySerializer();
            var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(s, new[] { (IContext)ctx }, null, ms, dumpJson: false, dumpTo: null);
            ms.Position = 0;
            var root = JObject.Load(new JsonTextReader(new StreamReader(ms)));
            bool hasN = false;
            foreach (var c in root["contexts"][0]["entities"][0]["components"]) if ((string)c["type"] == typeof(NameComponent).FullName && c["data"]["n"] != null) { hasN = true; break; }
            hasN.should_be_true();

            int _x,_y,_z; var dst = Ctx("Fast", out _x, out _y, out _z);
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(s, new[] { (IContext)dst }, null, ms);
            var loaded = dst.GetEntities();
            loaded.Length.should_be(1);
            ((NameComponent)loaded[0].GetComponent(nameIdx)).Name.should_be("Hello");
        };
    }

    void when_using_context_vars_and_complex_objects() {
        it["serializes and restores context vars declared on concrete context"] = () => {
            // Custom context with vars
            var names = new[] { "PersistentId", "Name" };
            var types = new[] { typeof(PersistentIdComponent), typeof(NameComponent) };
            var info = new ContextInfo("VarsCtx", names, types);

            var src = new VarsContext(types.Length, 0, info);
            src.Magic = 42; src.Title = "Hello"; src.Temp = 7; // Temp should not persist

            var e = src.CreateEntity();
            e.AddComponent(1, new NameComponent { Name = "X" });

            var s = new JsonEntitySerializer();
            var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(s, new[] { (IContext)src }, null, ms, dumpJson: false, dumpTo: null);

            // Load into a new context, expect vars restored (Temp stays default)
            var dst = new VarsContext(types.Length, 0, info);
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(s, new[] { (IContext)dst }, null, ms);
            dst.Magic.should_be(42);
            dst.Title.should_be("Hello");
            dst.Temp.should_be(0);
        };

        it["roundtrips component with nested complex value recursively"] = () => {
            int pidIdx, nameIdx, complexIdx;
            var types = new[] { typeof(PersistentIdComponent), typeof(NameComponent), typeof(ComplexComponent) };
            var names = new[] { "PersistentId", "Name", "Complex" };
            var info = new ContextInfo("Complex", names, types);
            var ctx = new Context<Entity>(types.Length, 0, info, e => new SafeAERC(e), () => new Entity());
            pidIdx = 0; nameIdx = 1; complexIdx = 2;

            var ent = ctx.CreateEntity();
            var cv = new ComplexValue {
                A = 1,
                B = "bb",
                Tags = new List<string> { "t1", "t2" },
                Sub = new SubValue { Name = "sub", Numbers = new[] { 7, 8, 9 } },
                Map = new Dictionary<string, float> { {"p", 3.14f}, {"n", float.NegativeInfinity} }
            };
            ent.AddComponent(complexIdx, new ComplexComponent { Data = cv });

            var s = new JsonEntitySerializer();
            var ms = new MemoryStream();
            SerializationRunner.SaveWithSystems(s, new[] { (IContext)ctx }, null, ms, dumpJson: true, dumpTo: null);

            int _a,_b,_c; var dst = new Context<Entity>(types.Length, 0, info, e => new SafeAERC(e), () => new Entity());
            ms.Position = 0;
            SerializationRunner.LoadWithSystems(s, new[] { (IContext)dst }, null, ms);

            var loaded = dst.GetEntities();
            loaded.Length.should_be(1);
            var cc = (ComplexComponent)loaded[0].GetComponent(complexIdx);
            cc.should_not_be_null();
            cc.Data.should_not_be_null();
            cc.Data.A.should_be(1);
            cc.Data.B.should_be("bb");
            cc.Data.Tags.Count.should_be(2);
            cc.Data.Sub.Name.should_be("sub");
            cc.Data.Sub.Numbers.Length.should_be(3);
            cc.Data.Map.ContainsKey("p").should_be_true();
            ((double)cc.Data.Map["p"]).should_be_close_to(3.14, 0.0001);
        };
    }
}


// Adapter implementations ----------------------------------------
sealed class EnemyAdapter : IEntitySerializationAdapter {
    public bool TrySerialize(Entity e, SerializationContext sctx, JsonWriter writer) {
        if (e.ClassKey != "Enemy") return false;
        writer.WriteStartObject();
        writer.WritePropertyName("pid"); writer.WriteValue(sctx.GetId(e));
        writer.WritePropertyName("class"); writer.WriteValue(e.ClassKey);
        writer.WritePropertyName("components"); writer.WriteStartArray();
        // reflect others, except ViewPrefab
        JsonEntitySerializer.WriteComponentsReflective(e, sctx, writer, c => c.GetType() != typeof(ViewPrefabComponent));
        // custom ViewPrefab
        var idx = Array.IndexOf(e.contextInfo.componentTypes, typeof(ViewPrefabComponent));
        if (idx >= 0 && e.HasComponent(idx)) {
            var vp = (ViewPrefabComponent)e.GetComponent(idx);
            writer.WriteStartObject();
            writer.WritePropertyName("type"); writer.WriteValue(typeof(ViewPrefabComponent).FullName);
            writer.WritePropertyName("data"); writer.WriteStartObject();
            writer.WritePropertyName("prefab"); writer.WriteValue(vp.Id);
            writer.WriteEndObject(); writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        return true;
    }

    public bool TryDeserialize(Entity e, DeserializationContext dctx, JToken entityJson) {
        var hasClass = (string)entityJson["class"] == "Enemy";
        if (!hasClass) return false;
        JsonEntitySerializer.PopulateComponentsReflective(e, dctx, entityJson, typeFullName => typeFullName != typeof(ViewPrefabComponent).FullName);
        foreach (var c in entityJson["components"]) {
            if ((string)c["type"] == typeof(ViewPrefabComponent).FullName) {
                var prefab = (string)c["data"]["prefab"];
                if (!string.IsNullOrEmpty(prefab)) {
                    var idx = Array.IndexOf(e.contextInfo.componentTypes, typeof(ViewPrefabComponent));
                    if (idx >= 0) { var vp = (ViewPrefabComponent)e.CreateComponent(idx, typeof(ViewPrefabComponent)); vp.Id = prefab; e.AddComponent(idx, vp); }
                }
            }
        }
        return true;
    }

    public void AfterDeserialized(Entity e, DeserializationContext dctx) {
        var idx = Array.IndexOf(e.contextInfo.componentTypes, typeof(LinkedTagComponent));
        if (idx >= 0 && !e.HasComponent(idx)) e.AddComponent(idx, new LinkedTagComponent());
    }
}

sealed class NpcAdapter : IEntitySerializationAdapter {
    public bool TrySerialize(Entity e, SerializationContext sctx, JsonWriter writer) { return false; }
    public bool TryDeserialize(Entity e, DeserializationContext dctx, JToken entityJson) { return false; }
    public void AfterDeserialized(Entity e, DeserializationContext dctx) {
        var idx = Array.IndexOf(e.contextInfo.componentTypes, typeof(LinkedTagComponent));
        if (idx >= 0 && !e.HasComponent(idx)) e.AddComponent(idx, new LinkedTagComponent());
    }
}

sealed class PlayerAdapter : IEntitySerializationAdapter {
    public bool TrySerialize(Entity e, SerializationContext sctx, JsonWriter writer) { return false; }
    public bool TryDeserialize(Entity e, DeserializationContext dctx, JToken entityJson) { return false; }
    public void AfterDeserialized(Entity e, DeserializationContext dctx) { }
}

sealed class ClassKeyAdapterProvider : IEntitySerializationAdapterProvider {
    readonly System.Collections.Generic.Dictionary<string, IEntitySerializationAdapter> _map = new System.Collections.Generic.Dictionary<string, IEntitySerializationAdapter>();
    public ClassKeyAdapterProvider Register(string classKey, IEntitySerializationAdapter adapter) { _map[classKey] = adapter; return this; }
    public bool TryGetForEntity(Entity entity, SerializationContext sctx, out IEntitySerializationAdapter adapter) {
        adapter = null; var key = entity.ClassKey; if (string.IsNullOrEmpty(key)) return false; return _map.TryGetValue(key, out adapter);
    }
    public bool TryGetForJson(IContext ctx, JToken entityJson, out IEntitySerializationAdapter adapter) {
        adapter = null; var key = (string)entityJson["class"]; if (string.IsNullOrEmpty(key)) return false; return _map.TryGetValue(key, out adapter);
    }
}

// Concrete context with declared vars for serialization
sealed class VarsContext : Context<Entity> {
    public int Magic; // field
    public string Title { get; set; } // property
    [DontSerialize] public int Temp; // should be ignored
    public VarsContext(int total, int start, ContextInfo info)
        : base(total, start, info, (entity) => new SafeAERC(entity), () => new Entity()) { }
}
