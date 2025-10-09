using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;

namespace Entitas.Serialization {

    /// Reflection-based JSON serializer for Entitas entities and contexts.
    /// Backport for Entitas 1.13.0 using JavaScriptSerializer (net35) and
    /// simple Dictionary<string, object> JSON model internally.
    public sealed class JsonEntitySerializer {
        public const int SchemaVersion = 2;

        public bool WriteBackPersistentIdOnSave { get; set; }
        public IEntitySerializationAdapterProvider AdapterProvider { get; set; }
        public bool ClearContextsOnLoad { get; set; }

        public HashSet<string> ClassKeyWhitelist { get; set; }
        public HashSet<string> ClassKeyBlacklist { get; set; }
        public Func<IContext, Entity, SerializationContext, bool> EntityFilter { get; set; }

        readonly JavaScriptSerializer _serializer;

        public JsonEntitySerializer() {
            _serializer = new JavaScriptSerializer();
            _serializer.MaxJsonLength = int.MaxValue;
            ClearContextsOnLoad = true;
        }

        public void Save(IEnumerable<IContext> contexts, Stream output) {
            var sctx = new SerializationContext();

            // Materialize and pre-register all entities to stabilize ids
            var ctxList = new List<IContext>(contexts);
            for (int ci = 0; ci < ctxList.Count; ci++) {
                var c = ctxList[ci];
                foreach (var e in EnumerateEntities(c)) sctx.EnsureRegistered(c.contextInfo.name, e);
            }

            var root = new Dictionary<string, object>();
            root["version"] = SchemaVersion;
            var ctxArr = new List<object>();
            root["contexts"] = ctxArr;

            for (int ci = 0; ci < ctxList.Count; ci++) {
                var ctx = ctxList[ci];
                var ctxObj = new Dictionary<string, object>();
                ctxObj["name"] = ctx.contextInfo.name;
                ctxObj["state"] = new Dictionary<string, object> { { "creationIndex", TryGetCreationIndex(ctx) } };
                ctxObj["vars"] = new Dictionary<string, object>(); // reserved

                var componentsTypeIndex = BuildTypeIndexMap(ctx);
                var pidType = FindPersistentIdComponentType(ctx);
                var pidIndex = (pidType != null && componentsTypeIndex.ContainsKey(pidType)) ? componentsTypeIndex[pidType] : -1;

                var entitiesArr = new List<object>();
                ctxObj["entities"] = entitiesArr;

                foreach (var e in EnumerateEntities(ctx)) {
                    if (!ShouldSerializeEntity(ctx, e, sctx)) continue;
                    sctx.EnsureRegistered(ctx.contextInfo.name, e);

                    // Adapter first
                    if (AdapterProvider != null) {
                        IEntitySerializationAdapter adapter;
                        var dict = new Dictionary<string, object>();
                        if (AdapterProvider.TryGetForEntity(e, sctx, out adapter) && adapter != null) {
                            if (adapter.TrySerialize(e, sctx, dict)) { entitiesArr.Add(dict); continue; }
                        }
                    }

                    // Optional: write-back persistent id component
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

                    var eObj = new Dictionary<string, object>();
                    eObj["pid"] = sctx.GetId(e);
                    if (!string.IsNullOrEmpty(e.ClassKey)) eObj["class"] = e.ClassKey;

                    var compsArr = new List<object>();
                    eObj["components"] = compsArr;

                    var comps = e.GetComponents();
                    for (int i = 0; i < comps.Length; i++) {
                        var comp = comps[i];
                        if (comp == null) continue;
                        if (Attribute.IsDefined(comp.GetType(), typeof(DontSerializeComponentAttribute))) continue;

                        // fast-path
                        if (GeneratedSerializationRegistry.TryWriteComponent(comp, sctx, compsArr)) continue;

                        var pack = new Dictionary<string, object>();
                        pack["type"] = comp.GetType().FullName;
                        var data = new Dictionary<string, object>();
                        WriteComponentData(data, comp, sctx);
                        pack["data"] = data;
                        compsArr.Add(pack);
                    }

                    entitiesArr.Add(eObj);
                }

                ctxArr.Add(ctxObj);
            }

            var json = _serializer.Serialize(root);
            var bytes = Encoding.UTF8.GetBytes(json);
            output.Write(bytes, 0, bytes.Length);
        }

        public void Load(IEnumerable<IContext> contexts, Stream input) {
            var contextsByName = new Dictionary<string, IContext>();
            foreach (var c in contexts) contextsByName[c.contextInfo.name] = c;

            string json;
            using (var sr = new StreamReader(input, Encoding.UTF8, true, 4096, true)) {
                json = sr.ReadToEnd();
            }

            var root = _serializer.DeserializeObject(json) as Dictionary<string, object>;
            if (root == null) return;

            // Clear contexts if configured
            if (ClearContextsOnLoad) {
                var arr = (IEnumerable)GetObject(root, "contexts");
                foreach (Dictionary<string, object> ctxElem in arr) {
                    var ctxName = GetString(ctxElem, "name");
                    IContext target;
                    if (!string.IsNullOrEmpty(ctxName) && contextsByName.TryGetValue(ctxName, out target)) {
                        target.Reset();
                    }
                }
            }

            var desiredCreationIndex = new Dictionary<string, int>();
            var dctx = new DeserializationContext();

            // Phase 1: create entities and map ids
            foreach (Dictionary<string, object> ctxElem in (IEnumerable)GetObject(root, "contexts")) {
                var ctxName = GetString(ctxElem, "name");
                IContext ctx;
                if (!contextsByName.TryGetValue(ctxName, out ctx)) continue;

                var state = GetObject(ctxElem, "state") as Dictionary<string, object>;
                if (state != null && state.ContainsKey("creationIndex")) {
                    desiredCreationIndex[ctxName] = ToInt(state["creationIndex"]);
                }

                foreach (Dictionary<string, object> eElem in (IEnumerable)GetObject(ctxElem, "entities")) {
                    var pid = GetString(eElem, "pid");
                    var classKey = GetString(eElem, "class");
                    if (string.IsNullOrEmpty(pid)) throw new InvalidDataException("Entity JSON missing 'pid'");
                    var entity = CreateEntity(ctx, classKey);
                    dctx.Register(ctxName, pid, entity);
                }
            }

            // Phase 2: populate components
            foreach (Dictionary<string, object> ctxElem in (IEnumerable)GetObject(root, "contexts")) {
                var ctxName = GetString(ctxElem, "name");
                IContext ctx;
                if (!contextsByName.TryGetValue(ctxName, out ctx)) continue;

                var typeIndex = BuildTypeIndexMap(ctx);
                var pidType = FindPersistentIdComponentType(ctx);
                var pidTypeName = pidType != null ? pidType.FullName : null;
                var pidIndex = (pidType != null && typeIndex.ContainsKey(pidType)) ? typeIndex[pidType] : -1;

                foreach (Dictionary<string, object> eElem in (IEnumerable)GetObject(ctxElem, "entities")) {
                    var pid = GetString(eElem, "pid");
                    if (string.IsNullOrEmpty(pid)) throw new InvalidDataException("Entity JSON missing 'pid'");
                    var entity = dctx.Resolve(ctxName, pid);
                    if (entity == null) continue;

                    // adapter first
                    bool usedAdapter = false;
                    if (AdapterProvider != null) {
                        IEntitySerializationAdapter adapter;
                        if (AdapterProvider.TryGetForJson(ctx, eElem, out adapter) && adapter != null) {
                            usedAdapter = adapter.TryDeserialize(entity, dctx, eElem);
                        }
                    }

                    if (!usedAdapter) {
                        // auto add pid component if missing in json
                        if (pidIndex >= 0 && !EntityJsonContainsComponent(eElem, pidTypeName)) {
                            var pidComp = entity.CreateComponent(pidIndex, pidType);
                            TrySetPersistentId(pidComp, pid);
                            entity.AddComponent(pidIndex, pidComp);
                        }

                        foreach (Dictionary<string, object> cElem in (IEnumerable)GetObject(eElem, "components")) {
                            var typeName = GetString(cElem, "type");
                            if (string.IsNullOrEmpty(typeName)) continue;
                            var compType = TryResolveComponentType(typeName);
                            if (compType == null) continue;
                            int index;
                            if (!typeIndex.TryGetValue(compType, out index)) continue;
                            if (Attribute.IsDefined(compType, typeof(DontSerializeComponentAttribute))) continue;

                            var data = GetObject(cElem, "data") as Dictionary<string, object>;
                            if (GeneratedSerializationRegistry.TryReadComponent(entity, index, compType, data ?? new Dictionary<string, object>(), dctx)) continue;

                            var comp = entity.CreateComponent(index, compType);
                            PopulateComponentData(data as Dictionary<string, object>, comp, dctx);
                            entity.AddComponent(index, comp);
                        }
                    }

                    // after hook
                    if (AdapterProvider != null) {
                        IEntitySerializationAdapter adapter2;
                        if (AdapterProvider.TryGetForJson(ctx, eElem, out adapter2) && adapter2 != null) adapter2.AfterDeserialized(entity, dctx);
                    }
                }
            }

            // restore creationIndex
            foreach (var kv in desiredCreationIndex) TrySetCreationIndex(contextsByName[kv.Key], kv.Value);
        }

        // helpers -----------------------------------------------------------

        static IEnumerable<Entity> EnumerateEntities(IContext ctx) {
            // Use reflection to call generic IContext<TEntity>.GetEntities()
            var mi = ctx.GetType().GetMethod("GetEntities", Type.EmptyTypes);
            if (mi != null) {
                var obj = mi.Invoke(ctx, null) as Array;
                if (obj != null) {
                    for (int i = 0; i < obj.Length; i++) {
                        var e = obj.GetValue(i) as Entity;
                        if (e != null) yield return e;
                    }
                }
            }
        }

        static Entity CreateEntity(IContext ctx, string classKey) {
            var miWithKey = ctx.GetType().GetMethod("CreateEntity", new Type[] { typeof(string) });
            if (miWithKey != null) {
                var o = miWithKey.Invoke(ctx, new object[] { classKey });
                var ee = o as Entity;
                if (ee != null) return ee;
            }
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
            var types = ctx.contextInfo.componentTypes;
            if (types == null) return map;
            for (int i = 0; i < types.Length; i++) {
                var t = types[i];
                if (t != null && !map.ContainsKey(t)) map.Add(t, i);
            }
            return map;
        }

        static int TryGetCreationIndex(IContext ctx) {
            // read private _creationIndex field
            var t = ctx.GetType();
            while (t != null) {
                var fi = t.GetField("_creationIndex", BindingFlags.Instance | BindingFlags.NonPublic);
                if (fi != null && fi.FieldType == typeof(int)) return (int)fi.GetValue(ctx);
                t = t.BaseType;
            }
            return 0;
        }

        static void TrySetCreationIndex(IContext ctx, int creationIndex) {
            var t = ctx.GetType();
            while (t != null) {
                var fi = t.GetField("_creationIndex", BindingFlags.Instance | BindingFlags.NonPublic);
                if (fi != null && fi.FieldType == typeof(int)) { fi.SetValue(ctx, creationIndex); return; }
                t = t.BaseType;
            }
        }

        static Type FindPersistentIdComponentType(IContext ctx) {
            var types = ctx.contextInfo.componentTypes;
            if (types == null) return null;
            for (int i = 0; i < types.Length; i++) {
                var t = types[i];
                if (t == null) continue;
                if (typeof(IPersistentIdComponent).IsAssignableFrom(t)) return t;
                if (t.Name == "PersistentIdComponent") return t;
            }
            return null;
        }

        static bool EntityJsonContainsComponent(Dictionary<string, object> entityElem, string fullTypeName) {
            if (string.IsNullOrEmpty(fullTypeName)) return false;
            var arr = GetObject(entityElem, "components") as IEnumerable;
            if (arr == null) return false;
            foreach (Dictionary<string, object> c in arr) {
                var tn = GetString(c, "type");
                if (tn == fullTypeName) return true;
            }
            return false;
        }

        static void WriteComponentData(Dictionary<string, object> data, IComponent component, SerializationContext sctx) {
            var type = component.GetType();
            foreach (var m in GetSerializableMembers(type)) {
                var name = m.Name;
                var value = GetValue(component, m);
                if (value == null) continue;
                data[name] = BoxValue(value, sctx);
            }
        }

        static void PopulateComponentData(Dictionary<string, object> data, IComponent component, DeserializationContext dctx) {
            if (data == null) return;
            var type = component.GetType();
            foreach (var m in GetSerializableMembers(type)) {
                object raw;
                if (!data.TryGetValue(m.Name, out raw)) continue;
                var mt = GetMemberType(m);
                var val = UnboxValue(raw, mt, dctx);
                SetValue(component, m, val);
            }
        }

        static IEnumerable<MemberInfo> GetSerializableMembers(Type type) {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
            foreach (var f in type.GetFields(flags)) {
                if (f.IsStatic) continue;
                if (Attribute.IsDefined(f, typeof(DontSerializeAttribute))) continue;
                yield return f;
            }
            foreach (var p in type.GetProperties(flags)) {
                if (!p.CanRead || !p.CanWrite) continue;
                if (Attribute.IsDefined(p, typeof(DontSerializeAttribute))) continue;
                yield return p;
            }
        }

        static Type GetMemberType(MemberInfo m) {
            var fi = m as FieldInfo; if (fi != null) return fi.FieldType;
            var pi = m as PropertyInfo; if (pi != null) return pi.PropertyType;
            return typeof(object);
        }

        static object GetValue(object obj, MemberInfo m) {
            var fi = m as FieldInfo; if (fi != null) return fi.GetValue(obj);
            var pi = m as PropertyInfo; if (pi != null) return pi.GetValue(obj, null);
            return null;
        }

        static void SetValue(object obj, MemberInfo m, object value) {
            var fi = m as FieldInfo; if (fi != null) { fi.SetValue(obj, value); return; }
            var pi = m as PropertyInfo; if (pi != null) { pi.SetValue(obj, value, null); return; }
        }

        static object BoxValue(object value, SerializationContext sctx) {
            if (value == null) return null;
            var t = value.GetType();
            if (t == typeof(string) || t == typeof(bool) || t.IsPrimitive || t == typeof(decimal)) return value;

            // floats/doubles special cases
            if (t == typeof(float)) {
                var f = (float)value;
                if (float.IsNaN(f) || float.IsInfinity(f)) return f.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return f;
            }
            if (t == typeof(double)) {
                var d = (double)value;
                if (double.IsNaN(d) || double.IsInfinity(d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return d;
            }

            // Entity reference token
            if (value is Entity) {
                var e = (Entity)value;
                return new Dictionary<string, object> {
                    { "context", sctx.GetContext(e) },
                    { "id", sctx.GetId(e) }
                };
            }

            // Arrays
            var arr = value as Array;
            if (arr != null) {
                var list = new List<object>(arr.Length);
                for (int i = 0; i < arr.Length; i++) list.Add(BoxValue(arr.GetValue(i), sctx));
                return list;
            }

            // List<T>
            var ilist = value as IList;
            if (ilist != null) {
                var list = new List<object>(ilist.Count);
                foreach (var x in ilist) list.Add(BoxValue(x, sctx));
                return list;
            }

            // Dictionary<K,V> -> array of {k,v}
            var idict = value as IDictionary;
            if (idict != null) {
                var entries = new List<object>();
                foreach (DictionaryEntry de in idict) {
                    entries.Add(new Dictionary<string, object> {
                        { "k", BoxValue(de.Key, sctx) },
                        { "v", BoxValue(de.Value, sctx) }
                    });
                }
                return entries;
            }

            // Fallback: ToString
            return value.ToString();
        }

        static object UnboxValue(object raw, Type targetType, DeserializationContext dctx) {
            if (raw == null) {
                // value types fallback to default
                if (targetType.IsValueType && Nullable.GetUnderlyingType(targetType) == null)
                    return Activator.CreateInstance(targetType);
                return null;
            }

            if (targetType == typeof(string)) return raw as string;
            if (targetType == typeof(bool)) return Convert.ToBoolean(raw);
            if (targetType == typeof(byte)) return Convert.ToByte(raw);
            if (targetType == typeof(sbyte)) return Convert.ToSByte(raw);
            if (targetType == typeof(short)) return Convert.ToInt16(raw);
            if (targetType == typeof(ushort)) return Convert.ToUInt16(raw);
            if (targetType == typeof(int)) return Convert.ToInt32(raw);
            if (targetType == typeof(long)) return Convert.ToInt64(raw);
            if (targetType == typeof(uint)) return Convert.ToUInt32(raw);
            if (targetType == typeof(ulong)) return Convert.ToUInt64(raw);
            if (targetType == typeof(float)) {
                if (raw is string) {
                    float fv; if (float.TryParse((string)raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out fv)) return fv; return 0f;
                }
                return Convert.ToSingle(raw);
            }
            if (targetType == typeof(double)) {
                if (raw is string) {
                    double dv; if (double.TryParse((string)raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out dv)) return dv; return 0.0;
                }
                return Convert.ToDouble(raw);
            }
            if (targetType == typeof(decimal)) return Convert.ToDecimal(raw);

            // Entity reference token
            if (typeof(Entity).IsAssignableFrom(targetType)) {
                var dict = raw as Dictionary<string, object>;
                if (dict != null) {
                    var ctxName = GetString(dict, "context");
                    var id = GetString(dict, "id");
                    if (!string.IsNullOrEmpty(ctxName) && !string.IsNullOrEmpty(id)) return dctx.Resolve(ctxName, id);
                }
                return null;
            }

            // Arrays
            if (targetType.IsArray) {
                var et = targetType.GetElementType();
                var list = new List<object>();
                var arr = raw as IEnumerable; if (arr != null) foreach (var x in arr) list.Add(UnboxValue(x, et, dctx));
                var created = Array.CreateInstance(et, list.Count);
                for (int i = 0; i < list.Count; i++) created.SetValue(list[i], i);
                return created;
            }

            // List<T>
            if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(List<>)) {
                var et = targetType.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(targetType);
                var arr = raw as IEnumerable; if (arr != null) foreach (var x in arr) list.Add(UnboxValue(x, et, dctx));
                return list;
            }

            // Dictionary<K,V> (array of {k,v})
            if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(Dictionary<,>)) {
                var args = targetType.GetGenericArguments();
                var kt = args[0]; var vt = args[1];
                var dict = (IDictionary)Activator.CreateInstance(targetType);
                var arr = raw as IEnumerable; if (arr != null) {
                    foreach (Dictionary<string, object> pair in arr) {
                        var k = UnboxValue(pair["k"], kt, dctx);
                        var v = UnboxValue(pair["v"], vt, dctx);
                        dict.Add(k, v);
                    }
                }
                return dict;
            }

            // Enums from string name
            if (targetType.IsEnum) {
                var s = raw as string; if (s != null) return Enum.Parse(targetType, s);
                return Activator.CreateInstance(targetType);
            }

            // Fallback: if raw is string and target is not primitive, return null
            return null;
        }

        static bool TryGetPersistentId(object comp, out string pid) {
            var pidComp = comp as IPersistentIdComponent;
            if (pidComp != null) { pid = pidComp.Id; return true; }

            var t = comp.GetType();
            var mi = t.GetMember("Id", BindingFlags.Instance | BindingFlags.Public);
            if (mi != null && mi.Length > 0) {
                var fi = mi[0] as FieldInfo; if (fi != null && fi.FieldType == typeof(string)) { pid = (string)fi.GetValue(comp); return true; }
                var pi = mi[0] as PropertyInfo; if (pi != null && pi.CanRead && pi.PropertyType == typeof(string)) { pid = (string)pi.GetValue(comp, null); return true; }
            }
            mi = t.GetMember("Value", BindingFlags.Instance | BindingFlags.Public);
            if (mi != null && mi.Length > 0) {
                var fi = mi[0] as FieldInfo; if (fi != null && fi.FieldType == typeof(string)) { pid = (string)fi.GetValue(comp); return true; }
                var pi = mi[0] as PropertyInfo; if (pi != null && pi.CanRead && pi.PropertyType == typeof(string)) { pid = (string)pi.GetValue(comp, null); return true; }
            }
            pid = null; return false;
        }

        static void TrySetPersistentId(object comp, string pid) {
            var pidComp = comp as IPersistentIdComponent;
            if (pidComp != null) { pidComp.Id = pid; return; }

            var t = comp.GetType();
            var mi = t.GetMember("Id", BindingFlags.Instance | BindingFlags.Public);
            if (mi != null && mi.Length > 0) {
                var fi = mi[0] as FieldInfo; if (fi != null && fi.FieldType == typeof(string)) { fi.SetValue(comp, pid); return; }
                var pi = mi[0] as PropertyInfo; if (pi != null && pi.CanWrite && pi.PropertyType == typeof(string)) { pi.SetValue(comp, pid, null); return; }
            }
            mi = t.GetMember("Value", BindingFlags.Instance | BindingFlags.Public);
            if (mi != null && mi.Length > 0) {
                var fi = mi[0] as FieldInfo; if (fi != null && fi.FieldType == typeof(string)) { fi.SetValue(comp, pid); return; }
                var pi = mi[0] as PropertyInfo; if (pi != null && pi.CanWrite && pi.PropertyType == typeof(string)) { pi.SetValue(comp, pid, null); return; }
            }
        }

        bool ShouldSerializeEntity(IContext ctx, Entity e, SerializationContext sctx) {
            var key = e.ClassKey;
            if (ClassKeyBlacklist != null && !string.IsNullOrEmpty(key) && ClassKeyBlacklist.Contains(key)) return false;
            if (ClassKeyWhitelist != null && ClassKeyWhitelist.Count > 0) {
                if (string.IsNullOrEmpty(key) || !ClassKeyWhitelist.Contains(key)) return false;
            }
            if (EntityFilter != null) return EntityFilter(ctx, e, sctx);
            return true;
        }

        static object GetObject(Dictionary<string, object> dict, string key) { object v; dict.TryGetValue(key, out v); return v; }
        static string GetString(Dictionary<string, object> dict, string key) { var v = GetObject(dict, key); return v as string; }
        static int ToInt(object o) { try { return Convert.ToInt32(o); } catch { return 0; } }

        static Type TryResolveComponentType(string fullName) {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) {
                var t = asm.GetType(fullName, false, false);
                if (t != null) return t;
            }
            return null;
        }
    }
}

