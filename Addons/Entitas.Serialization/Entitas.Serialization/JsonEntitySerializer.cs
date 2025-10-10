using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Entitas.Serialization {

    // Minimal non-closing wrappers for net35 to keep underlying stream open.
    internal sealed class NonClosingStreamWriter : StreamWriter {
        public NonClosingStreamWriter(Stream stream, Encoding encoding) : base(stream, encoding) { }
        protected override void Dispose(bool disposing) { try { Flush(); } catch { } /* do not close base */ }
        public override void Close() { try { Flush(); } catch { } /* swallow */ }
    }
    internal sealed class NonClosingStreamReader : StreamReader {
        public NonClosingStreamReader(Stream stream, Encoding encoding) : base(stream, encoding) { }
        protected override void Dispose(bool disposing) { /* do not close base */ }
        public override void Close() { /* swallow */ }
    }

    /// JSON.NET based serializer for Entitas 1.13.0 backport.
    public sealed class JsonEntitySerializer : IEntitySerializer {
        public const int SchemaVersion = 2;

        public bool WriteBackPersistentIdOnSave { get; set; }
        public IEntitySerializationAdapterProvider AdapterProvider { get; set; }
        public bool ClearContextsOnLoad { get; set; }

        public HashSet<string> ClassKeyWhitelist { get; set; }
        public HashSet<string> ClassKeyBlacklist { get; set; }
        public Func<IContext, Entity, SerializationContext, bool> EntityFilter { get; set; }

        public JsonEntitySerializer() { ClearContextsOnLoad = true; }

        public void Save(IEnumerable<IContext> contexts, Stream output) {
            var sctx = new SerializationContext();
            var ctxList = new List<IContext>(contexts);
            for (int i = 0; i < ctxList.Count; i++)
                foreach (var e in EnumerateEntities(ctxList[i])) sctx.EnsureRegistered(ctxList[i].contextInfo.name, e);

            using (var sw = new NonClosingStreamWriter(output, Encoding.UTF8))
            using (var w = new JsonTextWriter(sw)) {
                w.Formatting = Formatting.None;
                w.WriteStartObject();
                w.WritePropertyName("version");
                w.WriteValue(SchemaVersion);
                w.WritePropertyName("contexts");
                w.WriteStartArray();

                for (int ci = 0; ci < ctxList.Count; ci++) {
                    var ctx = ctxList[ci];
                    w.WriteStartObject();
                    w.WritePropertyName("name");
                    w.WriteValue(ctx.contextInfo.name);
                    w.WritePropertyName("state");
                    w.WriteStartObject();
                    w.WritePropertyName("creationIndex");
                    w.WriteValue(TryGetCreationIndex(ctx));
                    w.WriteEndObject();
                    w.WritePropertyName("vars");
                    w.WriteStartObject();
                    // write context-level custom variables declared on the concrete context type
                    foreach (var m in GetSerializableContextMembers(ctx.GetType())) {
                        var value = GetValue(ctx, m);
                        if (value == null) continue;
                        w.WritePropertyName(m.Name);
                        WriteValue(w, value, sctx);
                    }
                    w.WriteEndObject();
                    w.WritePropertyName("entities");
                    w.WriteStartArray();

                    var typeIndex = BuildTypeIndexMap(ctx);
                    var pidType = FindPersistentIdComponentType(ctx);
                    var pidIndex = (pidType != null && typeIndex.ContainsKey(pidType)) ? typeIndex[pidType] : -1;

                    foreach (var e in EnumerateEntities(ctx)) {
                        if (!ShouldSerializeEntity(ctx, e, sctx)) continue;
                        sctx.EnsureRegistered(ctx.contextInfo.name, e);

                        if (AdapterProvider != null) {
                            IEntitySerializationAdapter adapter;
                            if (AdapterProvider.TryGetForEntity(e, sctx, out adapter) && adapter != null) {
                                if (adapter.TrySerialize(e, sctx, w)) continue;
                            }
                        }

                        if (WriteBackPersistentIdOnSave && pidIndex >= 0) {
                            if (e.HasComponent(pidIndex)) {
                                var comp = e.GetComponent(pidIndex);
                                string existing;
                                if (!TryGetPersistentId(comp, out existing) || string.IsNullOrEmpty(existing)) {
                                    TrySetPersistentId(comp, sctx.GetId(e));
                                    e.ReplaceComponent(pidIndex, comp);
                                }
                            } else {
                                var comp = e.CreateComponent(pidIndex, pidType);
                                TrySetPersistentId(comp, sctx.GetId(e));
                                e.AddComponent(pidIndex, comp);
                            }
                        }

                        w.WriteStartObject();
                        w.WritePropertyName("pid");
                        w.WriteValue(sctx.GetId(e));
                        if (!string.IsNullOrEmpty(e.ClassKey)) { w.WritePropertyName("class"); w.WriteValue(e.ClassKey); }
                        w.WritePropertyName("components");
                        w.WriteStartArray();

                        var comps = e.GetComponents();
                        for (int i = 0; i < comps.Length; i++) {
                            var comp = comps[i];
                            if (comp == null) continue;
                            if (Attribute.IsDefined(comp.GetType(), typeof(DontSerializeComponentAttribute))) continue;

                            if (GeneratedSerializationRegistry.TryWriteComponent(comp, sctx, w)) continue;

                            w.WriteStartObject();
                            w.WritePropertyName("type");
                            w.WriteValue(comp.GetType().FullName);
                            w.WritePropertyName("data");
                            w.WriteStartObject();
                            WriteComponentData(w, comp, sctx);
                            w.WriteEndObject();
                            w.WriteEndObject();
                        }

                        w.WriteEndArray(); // components
                        w.WriteEndObject(); // entity
                    }

                    w.WriteEndArray(); // entities
                    w.WriteEndObject(); // context
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }
        }

        public void Load(IEnumerable<IContext> contexts, Stream input) {
            var contextsByName = new Dictionary<string, IContext>();
            foreach (var c in contexts) contextsByName[c.contextInfo.name] = c;

            var desiredCreationIndex = new Dictionary<string, int>();
            var dctx = new DeserializationContext();

            using (var sr = new NonClosingStreamReader(input, Encoding.UTF8))
            using (var r = new JsonTextReader(sr)) {
                var root = JObject.Load(r);

                if (ClearContextsOnLoad) {
                    foreach (var ctxElem in root["contexts"].Children<JObject>()) {
                        var ctxName = (string)ctxElem["name"];
                        IContext target;
                        if (!string.IsNullOrEmpty(ctxName) && contextsByName.TryGetValue(ctxName, out target)) target.Reset();
                    }
                }

                // Phase 1: create entities
                foreach (var ctxElem in root["contexts"].Children<JObject>()) {
                    var ctxName = (string)ctxElem["name"];
                    IContext ctx;
                    if (!contextsByName.TryGetValue(ctxName, out ctx)) continue;

                    var state = ctxElem["state"] as JObject;
                    if (state != null && state["creationIndex"] != null)
                        desiredCreationIndex[ctxName] = (int)state["creationIndex"];

                    foreach (var eElem in ctxElem["entities"].Children<JObject>()) {
                        var pid = (string)eElem["pid"];
                        var classKey = (string)eElem["class"];
                        if (string.IsNullOrEmpty(pid)) throw new InvalidDataException("Entity JSON missing 'pid'");
                        var entity = CreateEntity(ctx, classKey);
                        dctx.Register(ctxName, pid, entity);
                    }
                }

                // Phase 2: populate
                foreach (var ctxElem in root["contexts"].Children<JObject>()) {
                    var ctxName = (string)ctxElem["name"];
                    IContext ctx;
                    if (!contextsByName.TryGetValue(ctxName, out ctx)) continue;

                    // restore context-level custom variables if present
                    var varsObj = ctxElem["vars"] as JObject;
                    if (varsObj != null) {
                        foreach (var m in GetSerializableContextMembers(ctx.GetType())) {
                            var token = varsObj[m.Name];
                            if (token == null) continue;
                            var mt = GetMemberType(m);
                            var mv = ReadValue(token, mt, dctx);
                            SetValue(ctx, m, mv);
                        }
                    }

                    var typeIndex = BuildTypeIndexMap(ctx);
                    var pidType = FindPersistentIdComponentType(ctx);
                    var pidTypeName = pidType != null ? pidType.FullName : null;
                    var pidIndex = (pidType != null && typeIndex.ContainsKey(pidType)) ? typeIndex[pidType] : -1;

                    foreach (var eElem in ctxElem["entities"].Children<JObject>()) {
                        var pid = (string)eElem["pid"];
                        var entity = dctx.Resolve(ctxName, pid);
                        if (entity == null) continue;

                        bool usedAdapter = false;
                        if (AdapterProvider != null) {
                            IEntitySerializationAdapter adapter;
                            if (AdapterProvider.TryGetForJson(ctx, eElem, out adapter) && adapter != null)
                                usedAdapter = adapter.TryDeserialize(entity, dctx, eElem);
                        }

                        if (!usedAdapter) {
                            if (pidIndex >= 0 && !EntityJsonContainsComponent(eElem, pidTypeName)) {
                                var pidComp = entity.CreateComponent(pidIndex, pidType);
                                TrySetPersistentId(pidComp, pid);
                                entity.AddComponent(pidIndex, pidComp);
                            }

                            foreach (var cElem in eElem["components"].Children<JObject>()) {
                                var typeName = (string)cElem["type"];
                                if (string.IsNullOrEmpty(typeName)) continue;
                                var compType = TryResolveComponentType(typeName);
                                if (compType == null) continue;
                                int index; if (!typeIndex.TryGetValue(compType, out index)) continue;
                                if (Attribute.IsDefined(compType, typeof(DontSerializeComponentAttribute))) continue;

                                var data = cElem["data"];
                                if (GeneratedSerializationRegistry.TryReadComponent(entity, index, compType, data, dctx)) continue;

                                var comp = entity.CreateComponent(index, compType);
                                PopulateComponentData(data as JObject, comp, dctx);
                                entity.AddComponent(index, comp);
                            }
                        }

                        if (AdapterProvider != null) {
                            IEntitySerializationAdapter adapter2;
                            if (AdapterProvider.TryGetForJson(ctx, eElem, out adapter2) && adapter2 != null)
                                adapter2.AfterDeserialized(entity, dctx);
                        }
                    }
                }

                foreach (var kv in desiredCreationIndex) TrySetCreationIndex(contextsByName[kv.Key], kv.Value);
            }
        }

        // Adapter helpers ---------------------------------------------------
        public static void WriteComponentsReflective(Entity entity, SerializationContext sctx, JsonWriter writer, Func<IComponent, bool> filter = null) {
            var comps = entity.GetComponents();
            for (int i = 0; i < comps.Length; i++) {
                var comp = comps[i];
                if (comp == null) continue;
                if (Attribute.IsDefined(comp.GetType(), typeof(DontSerializeComponentAttribute))) continue;
                if (filter != null && !filter(comp)) continue;

                writer.WriteStartObject();
                writer.WritePropertyName("type");
                writer.WriteValue(comp.GetType().FullName);
                writer.WritePropertyName("data");
                writer.WriteStartObject();
                WriteComponentData(writer, comp, sctx);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
        }

        public static void PopulateComponentsReflective(Entity entity, DeserializationContext dctx, JToken entityJson, Func<string, bool> filter = null) {
            var typeIndex = BuildTypeIndexMapFromEntity(entity);
            foreach (var cElem in entityJson["components"].Children<JObject>()) {
                var typeName = (string)cElem["type"];
                if (string.IsNullOrEmpty(typeName)) continue;
                if (filter != null && !filter(typeName)) continue;
                var compType = TryResolveComponentType(typeName);
                if (compType == null) continue;
                int index; if (!typeIndex.TryGetValue(compType, out index)) continue;
                if (Attribute.IsDefined(compType, typeof(DontSerializeComponentAttribute))) continue;

                var data = cElem["data"];
                var comp = entity.CreateComponent(index, compType);
                PopulateComponentData(data as JObject, comp, dctx);
                entity.AddComponent(index, comp);
            }
        }

        // helpers -----------------------------------------------------------
        static IEnumerable<Entity> EnumerateEntities(IContext ctx) {
            var mi = ctx.GetType().GetMethod("GetEntities", Type.EmptyTypes);
            if (mi != null) {
                var obj = mi.Invoke(ctx, null) as Array;
                if (obj != null) for (int i = 0; i < obj.Length; i++) { var e = obj.GetValue(i) as Entity; if (e != null) yield return e; }
            }
        }

        static Entity CreateEntity(IContext ctx, string classKey) {
            var miWithKey = ctx.GetType().GetMethod("CreateEntity", new Type[] { typeof(string) });
            if (miWithKey != null) { var o = miWithKey.Invoke(ctx, new object[] { classKey }); var ee = o as Entity; if (ee != null) return ee; }
            var mi = ctx.GetType().GetMethod("CreateEntity", Type.EmptyTypes);
            var obj = mi != null ? mi.Invoke(ctx, null) : null;
            var e2 = obj as Entity;
            if (e2 != null && !string.IsNullOrEmpty(classKey)) {
                var setter = typeof(Entity).GetMethod("__SetClassKey", BindingFlags.Instance | BindingFlags.NonPublic);
                if (setter != null) setter.Invoke(e2, new object[] { classKey });
            }
            return e2;
        }

        static Dictionary<Type, int> BuildTypeIndexMap(IContext ctx) {
            var map = new Dictionary<Type, int>();
            var types = ctx.contextInfo.componentTypes; if (types == null) return map;
            for (int i = 0; i < types.Length; i++) { var t = types[i]; if (t != null && !map.ContainsKey(t)) map.Add(t, i); }
            return map;
        }

        static Dictionary<Type, int> BuildTypeIndexMapFromEntity(Entity entity) {
            var map = new Dictionary<Type, int>();
            var types = entity.contextInfo.componentTypes; if (types == null) return map;
            for (int i = 0; i < types.Length; i++) { var t = types[i]; if (t != null && !map.ContainsKey(t)) map.Add(t, i); }
            return map;
        }

        static int TryGetCreationIndex(IContext ctx) {
            var t = ctx.GetType();
            while (t != null) { var fi = t.GetField("_creationIndex", BindingFlags.Instance | BindingFlags.NonPublic); if (fi != null && fi.FieldType == typeof(int)) return (int)fi.GetValue(ctx); t = t.BaseType; }
            return 0;
        }

        static void TrySetCreationIndex(IContext ctx, int creationIndex) {
            var t = ctx.GetType();
            while (t != null) { var fi = t.GetField("_creationIndex", BindingFlags.Instance | BindingFlags.NonPublic); if (fi != null && fi.FieldType == typeof(int)) { fi.SetValue(ctx, creationIndex); return; } t = t.BaseType; }
        }

        static Type FindPersistentIdComponentType(IContext ctx) {
            var types = ctx.contextInfo.componentTypes; if (types == null) return null;
            for (int i = 0; i < types.Length; i++) { var t = types[i]; if (t == null) continue; if (typeof(IPersistentIdComponent).IsAssignableFrom(t)) return t; if (t.Name == "PersistentIdComponent") return t; }
            return null;
        }

        static bool EntityJsonContainsComponent(JToken entityElem, string fullTypeName) {
            if (string.IsNullOrEmpty(fullTypeName)) return false;
            foreach (var c in entityElem["components"].Children<JObject>()) if ((string)c["type"] == fullTypeName) return true;
            return false;
        }

        static void WriteComponentData(JsonWriter writer, IComponent component, SerializationContext sctx) {
            var type = component.GetType();
            foreach (var m in GetSerializableMembers(type)) {
                var name = m.Name; var value = GetValue(component, m); if (value == null) continue; writer.WritePropertyName(name); WriteValue(writer, value, sctx);
            }
        }

        static void PopulateComponentData(JObject data, IComponent component, DeserializationContext dctx) {
            if (data == null) return;
            var type = component.GetType();
            foreach (var m in GetSerializableMembers(type)) {
                var token = data[m.Name];
                if (token == null) continue;
                var mt = GetMemberType(m);
                var val = ReadValue(token, mt, dctx);
                SetValue(component, m, val);
            }
        }

        static IEnumerable<MemberInfo> GetSerializableMembers(Type type) {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
            foreach (var f in type.GetFields(flags)) { if (f.IsStatic) continue; if (Attribute.IsDefined(f, typeof(DontSerializeAttribute))) continue; yield return f; }
            foreach (var p in type.GetProperties(flags)) { if (!p.CanRead || !p.CanWrite) continue; if (Attribute.IsDefined(p, typeof(DontSerializeAttribute))) continue; yield return p; }
        }

        // Only members declared on the concrete context type (not base types)
        static IEnumerable<MemberInfo> GetSerializableContextMembers(Type ctxType) {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
            foreach (var f in ctxType.GetFields(flags)) {
                if (f.IsStatic) continue;
                if (Attribute.IsDefined(f, typeof(DontSerializeComponentAttribute))) continue; // defensive
                if (Attribute.IsDefined(f, typeof(DontSerializeAttribute))) continue;
                yield return f;
            }
            foreach (var p in ctxType.GetProperties(flags)) {
                if (!p.CanRead || !p.CanWrite) continue;
                if (Attribute.IsDefined(p, typeof(DontSerializeComponentAttribute))) continue;
                if (Attribute.IsDefined(p, typeof(DontSerializeAttribute))) continue;
                yield return p;
            }
        }

        static Type GetMemberType(MemberInfo m) { var fi = m as FieldInfo; if (fi != null) return fi.FieldType; var pi = m as PropertyInfo; if (pi != null) return pi.PropertyType; return typeof(object); }
        static object GetValue(object obj, MemberInfo m) { var fi = m as FieldInfo; if (fi != null) return fi.GetValue(obj); var pi = m as PropertyInfo; if (pi != null) return pi.GetValue(obj, null); return null; }
        static void SetValue(object obj, MemberInfo m, object value) { var fi = m as FieldInfo; if (fi != null) { fi.SetValue(obj, value); return; } var pi = m as PropertyInfo; if (pi != null) { pi.SetValue(obj, value, null); return; } }

        static void WriteValue(JsonWriter writer, object value, SerializationContext sctx) {
            if (value == null) { writer.WriteNull(); return; }
            var t = value.GetType();
            if (t == typeof(string)) { writer.WriteValue((string)value); return; }
            if (t == typeof(bool)) { writer.WriteValue((bool)value); return; }
            if (t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort) || t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong)) { writer.WriteValue(Convert.ToInt64(value)); return; }
            if (t == typeof(float)) { var f = (float)value; if (float.IsNaN(f) || float.IsInfinity(f)) writer.WriteValue(f.ToString(System.Globalization.CultureInfo.InvariantCulture)); else writer.WriteValue(f); return; }
            if (t == typeof(double)) { var d = (double)value; if (double.IsNaN(d) || double.IsInfinity(d)) writer.WriteValue(d.ToString(System.Globalization.CultureInfo.InvariantCulture)); else writer.WriteValue(d); return; }
            if (t == typeof(decimal)) { writer.WriteValue((decimal)value); return; }

            if (value is Entity) { var e = (Entity)value; writer.WriteStartObject(); writer.WritePropertyName("context"); writer.WriteValue(sctx.GetContext(e)); writer.WritePropertyName("id"); writer.WriteValue(sctx.GetId(e)); writer.WriteEndObject(); return; }

            var arr = value as Array; if (arr != null) { writer.WriteStartArray(); for (int i = 0; i < arr.Length; i++) WriteValue(writer, arr.GetValue(i), sctx); writer.WriteEndArray(); return; }
            var ilist = value as System.Collections.IList; if (ilist != null) { writer.WriteStartArray(); foreach (var x in ilist) WriteValue(writer, x, sctx); writer.WriteEndArray(); return; }
            var idict = value as System.Collections.IDictionary; if (idict != null) { writer.WriteStartArray(); foreach (System.Collections.DictionaryEntry de in idict) { writer.WriteStartObject(); writer.WritePropertyName("k"); WriteValue(writer, de.Key, sctx); writer.WritePropertyName("v"); WriteValue(writer, de.Value, sctx); writer.WriteEndObject(); } writer.WriteEndArray(); return; }

            if (t.IsEnum) { writer.WriteValue(value.ToString()); return; }

            // value-registry hook: allow custom writers for specific value types
            if (ValueSerializationRegistry.TryWrite(value, sctx, writer)) return;

            // fallback: recursively write public instance fields/properties of the object
            writer.WriteStartObject();
            foreach (var m in GetSerializableMembers(t)) {
                var v = GetValue(value, m);
                if (v == null) continue;
                writer.WritePropertyName(m.Name);
                WriteValue(writer, v, sctx);
            }
            writer.WriteEndObject();
        }

        static object ReadValue(JToken token, Type targetType, DeserializationContext dctx) {
            if (token == null || token.Type == JTokenType.Null) {
                if (targetType.IsValueType && Nullable.GetUnderlyingType(targetType) == null) return Activator.CreateInstance(targetType);
                return null;
            }
            if (targetType == typeof(string)) return token.Value<string>();
            if (targetType == typeof(bool)) return token.Value<bool>();
            if (targetType == typeof(byte)) return token.Value<byte>();
            if (targetType == typeof(sbyte)) return token.Value<sbyte>();
            if (targetType == typeof(short)) return token.Value<short>();
            if (targetType == typeof(ushort)) return token.Value<ushort>();
            if (targetType == typeof(int)) return token.Value<int>();
            if (targetType == typeof(long)) return token.Value<long>();
            if (targetType == typeof(uint)) return token.Value<uint>();
            if (targetType == typeof(ulong)) return token.Value<ulong>();
            if (targetType == typeof(float)) { if (token.Type == JTokenType.String) { var s = (string)token; if (string.Equals(s, "NaN", StringComparison.OrdinalIgnoreCase)) return float.NaN; if (string.Equals(s, "Infinity", StringComparison.OrdinalIgnoreCase)) return float.PositiveInfinity; if (string.Equals(s, "-Infinity", StringComparison.OrdinalIgnoreCase)) return float.NegativeInfinity; float fv; if (float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out fv)) return fv; return 0f; } return (float)token; }
            if (targetType == typeof(double)) { if (token.Type == JTokenType.String) { var s = (string)token; if (string.Equals(s, "NaN", StringComparison.OrdinalIgnoreCase)) return double.NaN; if (string.Equals(s, "Infinity", StringComparison.OrdinalIgnoreCase)) return double.PositiveInfinity; if (string.Equals(s, "-Infinity", StringComparison.OrdinalIgnoreCase)) return double.NegativeInfinity; double dv; if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out dv)) return dv; return 0.0; } return (double)token; }
            if (targetType == typeof(decimal)) return (decimal)token;

            if (typeof(Entity).IsAssignableFrom(targetType)) {
                var ctxName = (string)token["context"]; var id = (string)token["id"]; if (!string.IsNullOrEmpty(ctxName) && !string.IsNullOrEmpty(id)) return dctx.Resolve(ctxName, id); return null;
            }

            if (targetType.IsArray && token is JArray) {
                var et = targetType.GetElementType(); var arr = (JArray)token; var created = Array.CreateInstance(et, arr.Count); for (int i = 0; i < arr.Count; i++) created.SetValue(ReadValue(arr[i], et, dctx), i); return created;
            }

            if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(List<>)) {
                var et = targetType.GetGenericArguments()[0]; var list = (System.Collections.IList)Activator.CreateInstance(targetType); foreach (var x in token.Children()) list.Add(ReadValue(x, et, dctx)); return list;
            }

            if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(Dictionary<,>)) {
                var args = targetType.GetGenericArguments(); var kt = args[0]; var vt = args[1]; var dict = (System.Collections.IDictionary)Activator.CreateInstance(targetType); foreach (var pair in token.Children<JObject>()) { var k = ReadValue(pair["k"], kt, dctx); var v = ReadValue(pair["v"], vt, dctx); dict.Add(k, v); } return dict;
            }

            if (targetType.IsEnum) { return Enum.Parse(targetType, (string)token); }

            // value-registry hook: allow custom readers for specific value types
            object custom;
            if (ValueSerializationRegistry.TryRead(targetType, token, dctx, out custom)) return custom;

            // general object: try to construct and populate by matching public members
            if (token is JObject) {
                try {
                    var obj = Activator.CreateInstance(targetType);
                    foreach (var m in GetSerializableMembers(targetType)) {
                        var mt = GetMemberType(m);
                        var jt = ((JObject)token)[m.Name];
                        if (jt == null) continue;
                        var mv = ReadValue(jt, mt, dctx);
                        SetValue(obj, m, mv);
                    }
                    return obj;
                } catch { /* ignore */ }
            }

            return null;
        }

        static bool TryGetPersistentId(object comp, out string pid) {
            var pidComp = comp as IPersistentIdComponent; if (pidComp != null) { pid = pidComp.Id; return true; }
            var t = comp.GetType();
            var mi = t.GetMember("Id", BindingFlags.Instance | BindingFlags.Public); if (mi != null && mi.Length > 0) { var fi = mi[0] as FieldInfo; if (fi != null && fi.FieldType == typeof(string)) { pid = (string)fi.GetValue(comp); return true; } var pi = mi[0] as PropertyInfo; if (pi != null && pi.CanRead && pi.PropertyType == typeof(string)) { pid = (string)pi.GetValue(comp, null); return true; } }
            mi = t.GetMember("Value", BindingFlags.Instance | BindingFlags.Public); if (mi != null && mi.Length > 0) { var fi = mi[0] as FieldInfo; if (fi != null && fi.FieldType == typeof(string)) { pid = (string)fi.GetValue(comp); return true; } var pi = mi[0] as PropertyInfo; if (pi != null && pi.CanRead && pi.PropertyType == typeof(string)) { pid = (string)pi.GetValue(comp, null); return true; } }
            pid = null; return false;
        }

        static void TrySetPersistentId(object comp, string pid) {
            var pidComp = comp as IPersistentIdComponent; if (pidComp != null) { pidComp.Id = pid; return; }
            var t = comp.GetType();
            var mi = t.GetMember("Id", BindingFlags.Instance | BindingFlags.Public); if (mi != null && mi.Length > 0) { var fi = mi[0] as FieldInfo; if (fi != null && fi.FieldType == typeof(string)) { fi.SetValue(comp, pid); return; } var pi = mi[0] as PropertyInfo; if (pi != null && pi.CanWrite && pi.PropertyType == typeof(string)) { pi.SetValue(comp, pid, null); return; } }
            mi = t.GetMember("Value", BindingFlags.Instance | BindingFlags.Public); if (mi != null && mi.Length > 0) { var fi = mi[0] as FieldInfo; if (fi != null && fi.FieldType == typeof(string)) { fi.SetValue(comp, pid); return; } var pi = mi[0] as PropertyInfo; if (pi != null && pi.CanWrite && pi.PropertyType == typeof(string)) { pi.SetValue(comp, pid, null); return; } }
        }

        bool ShouldSerializeEntity(IContext ctx, Entity e, SerializationContext sctx) {
            var key = e.ClassKey;
            if (ClassKeyBlacklist != null && !string.IsNullOrEmpty(key) && ClassKeyBlacklist.Contains(key)) return false;
            if (ClassKeyWhitelist != null && ClassKeyWhitelist.Count > 0) { if (string.IsNullOrEmpty(key) || !ClassKeyWhitelist.Contains(key)) return false; }
            if (EntityFilter != null) return EntityFilter(ctx, e, sctx);
            return true;
        }

        static Type TryResolveComponentType(string fullName) {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) { var t = asm.GetType(fullName, false, false); if (t != null) return t; }
            return null;
        }
    }
}
