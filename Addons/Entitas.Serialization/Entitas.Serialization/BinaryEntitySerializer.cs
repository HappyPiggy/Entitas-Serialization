using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Entitas.Serialization {

    /// 简单二进制实现：支持基础类型、枚举、Entity 引用、数组、List<T>、Dictionary<K,V>、以及可反射的自定义对象。
    /// 采用两阶段加载：先写/读实体表(pid、class)，再写/读组件数据，保证交叉引用可解析。
    public sealed class BinaryEntitySerializer : IEntitySerializer {
        public const int SchemaVersion = 1;

        // 行为选项：与 Json 版本保持相近的默认
        public bool WriteBackPersistentIdOnSave { get; set; }
        public bool ClearContextsOnLoad { get; set; }

        public BinaryEntitySerializer() { WriteBackPersistentIdOnSave = true; ClearContextsOnLoad = true; }

        // 可选适配与过滤：与 Json 版本保持一致的扩展点
        public IBinaryEntitySerializationAdapterProvider AdapterProvider { get; set; }
        public HashSet<string> ClassKeyWhitelist { get; set; }
        public HashSet<string> ClassKeyBlacklist { get; set; }
        public Func<IContext, Entity, SerializationContext, bool> EntityFilter { get; set; }

        // net35：保持底层流不被关闭
        sealed class NonClosingBinaryWriter : BinaryWriter {
            public NonClosingBinaryWriter(Stream output) : base(output) { }
            protected override void Dispose(bool disposing) { try { Flush(); } catch { } }
            public override void Close() { try { Flush(); } catch { } }
        }
        sealed class NonClosingBinaryReader : BinaryReader {
            public NonClosingBinaryReader(Stream input) : base(input) { }
            protected override void Dispose(bool disposing) { }
            public override void Close() { }
        }

        public void Save(IEnumerable<IContext> contexts, Stream output) {
            var sctx = new SerializationContext();
            var ctxList = new List<IContext>(contexts);
            for (int i = 0; i < ctxList.Count; i++)
                foreach (var e in EnumerateEntities(ctxList[i])) sctx.EnsureRegistered(ctxList[i].contextInfo.name, e);

            using (var bw = new NonClosingBinaryWriter(output)) {
                bw.Write(SchemaVersion);
                bw.Write(ctxList.Count);

                for (int ci = 0; ci < ctxList.Count; ci++) {
                    var ctx = ctxList[ci];
                    bw.Write(ctx.contextInfo.name ?? string.Empty);
                    // state: creationIndex
                    bw.Write(TryGetCreationIndex(ctx));

                    // 写 context vars（仅具体类型声明成员）
                    var ctxVars = GetSerializableContextMembers(ctx.GetType());
                    var varList = new List<MemberInfo>();
                    foreach (var m in ctxVars) { var v = GetValue(ctx, m); if (v != null) varList.Add(m); }
                    bw.Write(varList.Count);
                    for (int vi = 0; vi < varList.Count; vi++) { var m = varList[vi]; bw.Write(m.Name); WriteValue(bw, GetValue(ctx, m), sctx); }

                    var entities = EnumerateEntities(ctx).ToArray();
                    bw.Write(entities.Length);

                    // 预写实体表：pid + class
                    // 过滤：为了简单在此计算清单
                    var include = new bool[entities.Length];
                    for (int i = 0; i < entities.Length; i++) include[i] = ShouldSerializeEntity(ctx, entities[i], sctx);

                    for (int i = 0; i < entities.Length; i++) {
                        var e = entities[i];
                        if (!include[i]) { bw.Write(string.Empty); bw.Write(false); continue; }
                        var pid = sctx.GetId(e);
                        bw.Write(pid ?? string.Empty);
                        var cls = e.ClassKey;
                        var hasClass = !string.IsNullOrEmpty(cls);
                        bw.Write(hasClass);
                        if (hasClass) bw.Write(cls);
                    }

                    // 组件块
                    var typeIndex = BuildTypeIndexMap(ctx);
                    var pidType = FindPersistentIdComponentType(ctx);
                    var pidIndex = (pidType != null && typeIndex.ContainsKey(pidType)) ? typeIndex[pidType] : -1;

                    for (int i = 0; i < entities.Length; i++) {
                        var e = entities[i];
                        if (!include[i]) { bw.Write(0); continue; }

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

                        // 适配器优先
                        if (AdapterProvider != null) {
                            IBinaryEntitySerializationAdapter adapter;
                            if (AdapterProvider.TryGetForEntity(e, sctx, out adapter) && adapter != null) {
                                if (adapter.TrySerialize(e, sctx, bw)) continue;
                            }
                        }

                        // 默认反射路径
                        WriteComponentsReflective(e, sctx, bw, null);
                    }
                }
            }
        }

        public void Load(IEnumerable<IContext> contexts, Stream input) {
            var byName = new Dictionary<string, IContext>(); foreach (var c in contexts) byName[c.contextInfo.name] = c;
            var desiredCreationIndex = new Dictionary<string, int>();
            var dctx = new DeserializationContext();

            using (var br = new NonClosingBinaryReader(input)) {
                var version = br.ReadInt32();
                var ctxCount = br.ReadInt32();

                // 预清空
                if (ClearContextsOnLoad) {
                    long pos = br.BaseStream.Position;
                    long savePos = pos;
                    // 无需解析细节，直接清空存在的上下文，参照 JSON 逻辑
                    // 实际重置在此处更早也安全
                    foreach (var kv in byName) kv.Value.Reset();
                    br.BaseStream.Position = savePos;
                }

                for (int ci = 0; ci < ctxCount; ci++) {
                    var ctxName = br.ReadString();
                    var creationIndex = br.ReadInt32();
                    // 仅在运行时存在该 Context 时记录其 creationIndex，避免末尾应用时 KeyNotFoundException
                    if (byName.ContainsKey(ctxName)) desiredCreationIndex[ctxName] = creationIndex;

                    // 读 vars 数量
                    int varCount = br.ReadInt32();

                    IContext ctx; if (!byName.TryGetValue(ctxName, out ctx)) {
                        // 跳过无法识别的上下文：仍需消耗输入
                        for (int v = 0; v < varCount; v++) { br.ReadString(); SkipValue(br); }
                        var skipEntities = br.ReadInt32();
                        // 跳过实体表
                        for (int i = 0; i < skipEntities; i++) { var _pid = br.ReadString(); var hasC = br.ReadBoolean(); if (hasC) br.ReadString(); }
                        // 跳过组件块
                        for (int i = 0; i < skipEntities; i++) {
                            int cc = br.ReadInt32();
                            for (int j = 0; j < cc; j++) { 
                                br.ReadString(); // type full name
                                SkipComponentData(br); // 消耗 (byte kind, int length, <length bytes>)
                            }
                        }
                        continue;
                    }

                    // 应用 vars
                    for (int v = 0; v < varCount; v++) {
                        var vn = br.ReadString();
                        var member = GetSerializableContextMembers(ctx.GetType()).FirstOrDefault(m => m.Name == vn);
                        if (member != null) { var mt = GetMemberType(member); var vv = ReadValue(br, mt, dctx); SetValue(ctx, member, vv); } else { SkipValue(br); }
                    }

                    var entityCount = br.ReadInt32();
                    var pids = new string[entityCount];
                    var classes = new string[entityCount];
                    for (int i = 0; i < entityCount; i++) {
                        pids[i] = br.ReadString();
                        var hasClass = br.ReadBoolean();
                        classes[i] = hasClass ? br.ReadString() : null;
                    }

                    // 第一阶段：创建实体并注册
                    for (int i = 0; i < entityCount; i++) {
                        if (!string.IsNullOrEmpty(pids[i])) {
                            var ent = CreateEntity(ctx, classes[i]);
                            dctx.Register(ctxName, pids[i], ent);
                        }
                    }

                    // 第二阶段：填充组件
                    var typeIndex = BuildTypeIndexMap(ctx);
                    var pidType = FindPersistentIdComponentType(ctx);
                    var pidTypeName = pidType != null ? pidType.FullName : null;
                    var pidIndex = (pidType != null && typeIndex.ContainsKey(pidType)) ? typeIndex[pidType] : -1;

                    for (int i = 0; i < entityCount; i++) {
                        var ent = string.IsNullOrEmpty(pids[i]) ? null : dctx.Resolve(ctxName, pids[i]);
                        bool hasPidComponent = false;

                        bool usedAdapter = false;
                        if (AdapterProvider != null && ent != null) {
                            IBinaryEntitySerializationAdapter adapter;
                            if (AdapterProvider.TryGetForEntityHeader(ctx, classes[i], out adapter) && adapter != null)
                                usedAdapter = adapter.TryDeserialize(ent, dctx, br, ctx); // 适配器应自行读取组件块（含计数）
                        }
                        if (!usedAdapter) {
                            int cc = br.ReadInt32();
                            for (int j = 0; j < cc; j++) {
                                var typeName = br.ReadString();
                                var kind = br.ReadByte();
                                var len = br.ReadInt32();
                                long start = br.BaseStream.Position;
                                var compType = TryResolveComponentType(typeName);
                                if (ent == null || compType == null) { br.BaseStream.Position = start + len; continue; }
                                int index; if (!typeIndex.TryGetValue(compType, out index)) { br.BaseStream.Position = start + len; continue; }
                                if (Attribute.IsDefined(compType, typeof(DontSerializeComponentAttribute))) { br.BaseStream.Position = start + len; continue; }
                                if (pidTypeName != null && typeName == pidTypeName) hasPidComponent = true;
                                if (kind == 1) {
                                    GeneratedBinarySerializationRegistry.ComponentReader cr;
                                    if (GeneratedBinarySerializationRegistry.TryGetReader(compType, out cr) && cr != null) cr(ent, index, new BinaryReader(new MemoryStream(br.ReadBytes(len))), dctx);
                                    else { /* skip */ }
                                } else {
                                    var comp = ent.CreateComponent(index, compType);
                                    ReadComponentData(new BinaryReader(new MemoryStream(br.ReadBytes(len))), comp, dctx);
                                    ent.AddComponent(index, comp);
                                }
                                br.BaseStream.Position = start + len;
                            }
                            // 仅在默认反射路径时，根据缺失情况补写 PID 组件
                            if (pidIndex >= 0 && ent != null && !ent.HasComponent(pidIndex)) {
                                var pidComp = ent.CreateComponent(pidIndex, pidType);
                                TrySetPersistentId(pidComp, pids[i]);
                                ent.AddComponent(pidIndex, pidComp);
                            }
                        }
                        if (AdapterProvider != null && ent != null) {
                            IBinaryEntitySerializationAdapter adapter2;
                            if (AdapterProvider.TryGetForEntityHeader(ctx, classes[i], out adapter2) && adapter2 != null) adapter2.AfterDeserialized(ent, dctx);
                        }
                    }
                }

                foreach (var kv in desiredCreationIndex) TrySetCreationIndex(byName[kv.Key], kv.Value);
            }
        }

        // 组件数据：写成员数量 + (name,value)*N
        static void WriteComponentData(BinaryWriter bw, IComponent comp, SerializationContext sctx) {
            var members = GetSerializableMembers(comp.GetType());
            // 计算非空成员数量
            var tuples = new List<MemberInfo>();
            foreach (var m in members) { var v = GetValue(comp, m); if (v != null) tuples.Add(m); }
            bw.Write(tuples.Count);
            foreach (var m in tuples) {
                bw.Write(m.Name);
                var v = GetValue(comp, m);
                WriteValue(bw, v, sctx);
            }
        }

        static void ReadComponentData(BinaryReader br, IComponent comp, DeserializationContext dctx) {
            int count = br.ReadInt32();
            var map = new Dictionary<string, MemberInfo>(); foreach (var m in GetSerializableMembers(comp.GetType())) map[m.Name] = m;
            for (int i = 0; i < count; i++) {
                var name = br.ReadString();
                MemberInfo m; if (!map.TryGetValue(name, out m)) { SkipValue(br); continue; }
                var mt = GetMemberType(m);
                var val = ReadValue(br, mt, dctx);
                SetValue(comp, m, val);
            }
        }

        // 值写入（带类型标签）
        const byte TNull = 0, TString = 1, TBool = 2, TInt64 = 3, TSingle = 4, TDouble = 5, TDecimal = 6, TEntity = 7, TArray = 8, TList = 9, TDict = 10, TEnum = 11, TObject = 12, TCustom = 13;

        static void WriteValue(BinaryWriter bw, object value, SerializationContext sctx) {
            if (value == null) { bw.Write(TNull); return; }
            var t = value.GetType();
            if (t == typeof(string)) { bw.Write(TString); bw.Write((string)value); return; }
            if (t == typeof(bool)) { bw.Write(TBool); bw.Write((bool)value); return; }
            if (t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort) || t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong)) { bw.Write(TInt64); bw.Write(Convert.ToInt64(value)); return; }
            if (t == typeof(float)) { bw.Write(TSingle); bw.Write((float)value); return; }
            if (t == typeof(double)) { bw.Write(TDouble); bw.Write((double)value); return; }
            if (t == typeof(decimal)) { bw.Write(TDecimal); bw.Write((decimal)value); return; }

            var e = value as Entity; if (e != null) { bw.Write(TEntity); bw.Write(sctx.GetContext(e) ?? string.Empty); bw.Write(sctx.GetId(e) ?? string.Empty); return; }

            var arr = value as Array; if (arr != null) { bw.Write(TArray); bw.Write(arr.Length); for (int i = 0; i < arr.Length; i++) WriteValue(bw, arr.GetValue(i), sctx); return; }
            var ilist = value as IList; if (ilist != null) { bw.Write(TList); bw.Write(ilist.Count); foreach (var x in ilist) WriteValue(bw, x, sctx); return; }
            var idict = value as IDictionary; if (idict != null) { bw.Write(TDict); bw.Write(idict.Count); foreach (DictionaryEntry de in idict) { WriteValue(bw, de.Key, sctx); WriteValue(bw, de.Value, sctx); } return; }

            if (t.IsEnum) { bw.Write(TEnum); bw.Write(value.ToString()); return; }

            // 自定义值类型（注册表）
            if (BinaryValueSerializationRegistry.HasWriter(t)) { bw.Write(TCustom); BinaryValueSerializationRegistry.Write(value, sctx, bw); return; }

            // 对象回退：写成员名/值对
            bw.Write(TObject);
            var mems = GetSerializableMembers(t);
            var list = new List<MemberInfo>(); foreach (var m in mems) { var v = GetValue(value, m); if (v != null) list.Add(m); }
            bw.Write(list.Count);
            foreach (var m in list) { bw.Write(m.Name); var v = GetValue(value, m); WriteValue(bw, v, sctx); }
        }

        static object ReadValue(BinaryReader br, Type targetType, DeserializationContext dctx) {
            var tag = br.ReadByte();
            switch (tag) {
                case TNull:
                    if (targetType.IsValueType && Nullable.GetUnderlyingType(targetType) == null) return Activator.CreateInstance(targetType);
                    return null;
                case TString: return br.ReadString();
                case TBool: return br.ReadBoolean();
                case TInt64:
                    var lv = br.ReadInt64();
                    if (targetType == typeof(byte)) return (byte)lv; if (targetType == typeof(sbyte)) return (sbyte)lv; if (targetType == typeof(short)) return (short)lv; if (targetType == typeof(ushort)) return (ushort)lv; if (targetType == typeof(int)) return (int)lv; if (targetType == typeof(uint)) return (uint)lv; if (targetType == typeof(long)) return (long)lv; if (targetType == typeof(ulong)) return (ulong)lv; return lv;
                case TSingle:
                    var fv = br.ReadSingle(); if (targetType == typeof(float)) return fv; if (targetType == typeof(double)) return (double)fv; if (targetType == typeof(decimal)) return (decimal)fv; return fv;
                case TDouble:
                    var dv = br.ReadDouble(); if (targetType == typeof(double)) return dv; if (targetType == typeof(float)) return (float)dv; if (targetType == typeof(decimal)) return (decimal)dv; return dv;
                case TDecimal:
                    var decv = br.ReadDecimal(); return decv;
                case TEntity:
                    var ctx = br.ReadString(); var id = br.ReadString(); if (!string.IsNullOrEmpty(ctx) && !string.IsNullOrEmpty(id)) return dctx.Resolve(ctx, id); return null;
                case TArray: {
                    int n = br.ReadInt32(); var et = targetType.IsArray ? targetType.GetElementType() : typeof(object); var created = Array.CreateInstance(et, n); for (int i = 0; i < n; i++) created.SetValue(ReadValue(br, et, dctx), i); return created; }
                case TList: {
                    int n = br.ReadInt32(); if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(List<>)) { var et = targetType.GetGenericArguments()[0]; var list = (IList)Activator.CreateInstance(targetType); for (int i = 0; i < n; i++) list.Add(ReadValue(br, et, dctx)); return list; } else { var tmp = new List<object>(n); for (int i = 0; i < n; i++) tmp.Add(ReadValue(br, typeof(object), dctx)); return tmp; } }
                case TDict: {
                    int n = br.ReadInt32(); if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(Dictionary<,>)) { var args = targetType.GetGenericArguments(); var kt = args[0]; var vt = args[1]; var dict = (IDictionary)Activator.CreateInstance(targetType); for (int i = 0; i < n; i++) { var k = ReadValue(br, kt, dctx); var v = ReadValue(br, vt, dctx); dict.Add(k, v); } return dict; } else { // 退化为 object->object 列表
                        var list = new List<KeyValuePair<object, object>>(n); for (int i = 0; i < n; i++) { var k = ReadValue(br, typeof(object), dctx); var v = ReadValue(br, typeof(object), dctx); list.Add(new KeyValuePair<object, object>(k, v)); } return list; } }
                case TEnum:
                    var name = br.ReadString(); return Enum.Parse(targetType, name);
                case TObject: {
                    try {
                        var obj = Activator.CreateInstance(targetType);
                        int m = br.ReadInt32();
                        var map = new Dictionary<string, MemberInfo>(); foreach (var mi in GetSerializableMembers(targetType)) map[mi.Name] = mi;
                        for (int i = 0; i < m; i++) {
                            var mn = br.ReadString();
                            MemberInfo mi; if (!map.TryGetValue(mn, out mi)) { SkipValue(br); continue; }
                            var mt = GetMemberType(mi);
                            var mv = ReadValue(br, mt, dctx);
                            SetValue(obj, mi, mv);
                        }
                        return obj;
                    } catch { return null; }
                }
                case TCustom:
                    return BinaryValueSerializationRegistry.Read(targetType, br, dctx);
            }
            return null;
        }

        static void SkipComponentData(BinaryReader br) {
            // 新二进制格式：每个组件以 (byte kind, int length, <length bytes>) 形式包裹
            // 这里不解析内部结构，仅跳过 payload，确保流位置保持同步
            var kind = br.ReadByte();
            var length = br.ReadInt32();
            if (length > 0) br.ReadBytes(length);
        }

        static void SkipValue(BinaryReader br) {
            var tag = br.ReadByte();
            switch (tag) {
                case TNull: return;
                case TString: br.ReadString(); return;
                case TBool: br.ReadBoolean(); return;
                case TInt64: br.ReadInt64(); return;
                case TSingle: br.ReadSingle(); return;
                case TDouble: br.ReadDouble(); return;
                case TDecimal: br.ReadDecimal(); return;
                case TEntity: br.ReadString(); br.ReadString(); return;
                case TArray: { int n = br.ReadInt32(); for (int i = 0; i < n; i++) SkipValue(br); return; }
                case TList: { int n = br.ReadInt32(); for (int i = 0; i < n; i++) SkipValue(br); return; }
                case TDict: { int n = br.ReadInt32(); for (int i = 0; i < n; i++) { SkipValue(br); SkipValue(br); } return; }
                case TEnum: br.ReadString(); return;
                case TObject: { int m = br.ReadInt32(); for (int i = 0; i < m; i++) { br.ReadString(); SkipValue(br); } return; }
                case TCustom: { BinaryValueSerializationRegistry.Skip(br); return; }
            }
        }

        // 公开：反射写组件块（适配器可复用）
        public static void WriteComponentsReflective(Entity entity, SerializationContext sctx, BinaryWriter writer, Func<IComponent, bool> filter) {
            var comps = entity.GetComponents();
            var list = new List<IComponent>();
            for (int i = 0; i < comps.Length; i++) { var c = comps[i]; if (c == null) continue; if (Attribute.IsDefined(c.GetType(), typeof(DontSerializeComponentAttribute))) continue; if (filter != null && !filter(c)) continue; list.Add(c); }
            writer.Write(list.Count);
            for (int i = 0; i < list.Count; i++) {
                var comp = list[i];
                var type = comp.GetType();
                writer.Write(type.FullName);
            GeneratedBinarySerializationRegistry.ComponentWriter cw;
            if (GeneratedBinarySerializationRegistry.TryGetWriter(type, out cw) && cw != null) {
                writer.Write((byte)1);
                using (var ms = new MemoryStream()) using (var bw = new BinaryWriter(ms)) { cw(comp, sctx, bw); bw.Flush(); var buf = ms.ToArray(); writer.Write(buf.Length); writer.Write(buf); }
            } else {
                writer.Write((byte)0);
                using (var ms = new MemoryStream()) using (var bw = new BinaryWriter(ms)) { WriteComponentData(bw, comp, sctx); bw.Flush(); var buf = ms.ToArray(); writer.Write(buf.Length); writer.Write(buf); }
            }
            }
        }

        // 公开：反射读组件块（适配器可复用）
        public static void PopulateComponentsReflective(Entity entity, DeserializationContext dctx, BinaryReader reader, IContext ctx, Func<string, bool> filter) {
            var typeIndex = BuildTypeIndexMap(ctx);
            int cc = reader.ReadInt32();
            for (int i = 0; i < cc; i++) {
                var typeName = reader.ReadString();
                var kind = reader.ReadByte();
                var len = reader.ReadInt32();
                long start = reader.BaseStream.Position;
                if (filter != null && !filter(typeName)) { reader.BaseStream.Position = start + len; continue; }
                var compType = TryResolveComponentType(typeName);
                if (compType == null) { reader.BaseStream.Position = start + len; continue; }
                int index; if (!typeIndex.TryGetValue(compType, out index)) { reader.BaseStream.Position = start + len; continue; }
                if (Attribute.IsDefined(compType, typeof(DontSerializeComponentAttribute))) { reader.BaseStream.Position = start + len; continue; }
                if (kind == 1) {
                    GeneratedBinarySerializationRegistry.ComponentReader cr;
                    if (GeneratedBinarySerializationRegistry.TryGetReader(compType, out cr) && cr != null) cr(entity, index, new BinaryReader(new MemoryStream(reader.ReadBytes(len))), dctx);
                } else {
                    var comp = entity.CreateComponent(index, compType);
                    ReadComponentData(new BinaryReader(new MemoryStream(reader.ReadBytes(len))), comp, dctx);
                    entity.AddComponent(index, comp);
                }
                reader.BaseStream.Position = start + len;
            }
        }

        // 上下文 vars 反射枚举（仅具体类型）
        static IEnumerable<MemberInfo> GetSerializableContextMembers(Type ctxType) {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
            foreach (var f in ctxType.GetFields(flags)) { if (f.IsStatic) continue; if (Attribute.IsDefined(f, typeof(DontSerializeComponentAttribute))) continue; if (Attribute.IsDefined(f, typeof(DontSerializeAttribute))) continue; yield return f; }
            foreach (var p in ctxType.GetProperties(flags)) { if (!p.CanRead || !p.CanWrite) continue; if (Attribute.IsDefined(p, typeof(DontSerializeComponentAttribute))) continue; if (Attribute.IsDefined(p, typeof(DontSerializeAttribute))) continue; yield return p; }
        }

        bool ShouldSerializeEntity(IContext ctx, Entity e, SerializationContext sctx) {
            var key = e.ClassKey;
            if (ClassKeyBlacklist != null && !string.IsNullOrEmpty(key) && ClassKeyBlacklist.Contains(key)) return false;
            if (ClassKeyWhitelist != null && ClassKeyWhitelist.Count > 0) { if (string.IsNullOrEmpty(key) || !ClassKeyWhitelist.Contains(key)) return false; }
            if (EntityFilter != null) return EntityFilter(ctx, e, sctx);
            return true;
        }

        // helpers (复制自 Json 版本并做最小调整) ----------------------------------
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

        static IEnumerable<MemberInfo> GetSerializableMembers(Type type) {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
            foreach (var f in type.GetFields(flags)) { if (f.IsStatic) continue; if (Attribute.IsDefined(f, typeof(DontSerializeAttribute))) continue; yield return f; }
            foreach (var p in type.GetProperties(flags)) { if (!p.CanRead || !p.CanWrite) continue; if (Attribute.IsDefined(p, typeof(DontSerializeAttribute))) continue; yield return p; }
        }

        static Type GetMemberType(MemberInfo m) { var fi = m as FieldInfo; if (fi != null) return fi.FieldType; var pi = m as PropertyInfo; if (pi != null) return pi.PropertyType; return typeof(object); }
        static object GetValue(object obj, MemberInfo m) { var fi = m as FieldInfo; if (fi != null) return fi.GetValue(obj); var pi = m as PropertyInfo; if (pi != null) return pi.GetValue(obj, null); return null; }
        static void SetValue(object obj, MemberInfo m, object value) { var fi = m as FieldInfo; if (fi != null) { fi.SetValue(obj, value); return; } var pi = m as PropertyInfo; if (pi != null) { pi.SetValue(obj, value, null); return; } }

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

        static Type TryResolveComponentType(string fullName) {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) { var t = asm.GetType(fullName, false, false); if (t != null) return t; }
            return null;
        }
    }
}
