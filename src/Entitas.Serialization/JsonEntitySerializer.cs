using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace Entitas.Serialization
{
    /// 基于反射 + System.Text.Json 的实体序列化器。
    /// - 默认路径：对未自定义的实体与组件使用反射进行读写；
    /// - 自定义路径：若 AdapterProvider 为实体提供适配器，则优先走适配器；否则回退默认反射。
    public sealed class JsonEntitySerializer
    {
        public const int SchemaVersion = 2;

        // 默认 JSON 选项（用于兜底反序列化）；
        // 注意：静态存储以便静态辅助方法也能使用。若多实例并存，后创建的实例会覆盖该默认。
        static JsonSerializerOptions s_DefaultJsonOptions;
        readonly JsonSerializerOptions _jsonOptions;

        /// 打开后：保存时若实体没有持久ID组件，将自动创建并写回；
        /// 若已有但 Id 为空，也会写入生成的 Id。
        public bool WriteBackPersistentIdOnSave { get; set; }

        /// 外部适配器提供者。若能根据实体或 JSON 选出适配器，则交由适配器处理；
        /// 否则使用默认的“反射 + JSON”路径。
        public IEntitySerializationAdapterProvider AdapterProvider { get; set; }

        /// 读取时是否先清空传入的 context（DestroyAllEntities + ResetCreationIndex）。
        /// 默认开启，以避免与现有实体混合。
        public bool ClearContextsOnLoad { get; set; } = true;

        /// 实体保存过滤：
        /// - 若设置了 ClassKeyBlacklist，命中则跳过；
        /// - 若设置了 ClassKeyWhitelist（非空），未命中则跳过；
        /// - 若设置了 EntityFilter，返回 true 才写出；
        /// - 默认全部写出。
        public System.Collections.Generic.HashSet<string> ClassKeyWhitelist { get; set; }
        public System.Collections.Generic.HashSet<string> ClassKeyBlacklist { get; set; }
        public Func<Entitas.IContext, Entitas.Entity, SerializationContext, bool> EntityFilter { get; set; }

        public JsonEntitySerializer(JsonSerializerOptions options = null)
        {
            _jsonOptions = options ?? new JsonSerializerOptions
            {
                WriteIndented = false,
                IncludeFields = false
            };
            // 让静态辅助方法也能获得与本实例一致的默认选项
            s_DefaultJsonOptions = _jsonOptions;
        }

        public void Save(IEnumerable<Entitas.IContext> contexts, Stream output)
        {
            using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = false, SkipValidation = false });
            var sctx = new SerializationContext();
            writer.WriteStartObject();
            writer.WriteNumber("version", SchemaVersion);
            writer.WriteStartArray("contexts");

            // 预注册所有实体，确保引用令牌能获得 context 与 pid
            var ctxList = contexts.ToList();
            foreach (var c in ctxList)
                foreach (var e in EnumerateEntities(c))
                    sctx.EnsureRegistered(c.ContextInfo.Name, e);

            foreach (var ctx in ctxList)
            {
                writer.WriteStartObject();
                writer.WriteString("name", ctx.ContextInfo.Name);
                // 写入 Context 级状态（目前仅 creationIndex），用于保持后续新实体的Id连续性
                writer.WritePropertyName("state");
                writer.WriteStartObject();
                writer.WriteNumber("creationIndex", TryGetCreationIndex(ctx));
                writer.WriteEndObject();
                // 写入 Context 自定义变量（仅序列化该具体类型上声明的公共实例字段/属性）
                writer.WritePropertyName("vars");
                writer.WriteStartObject();
                foreach (var m in GetSerializableContextMembers(ctx.GetType()))
                {
                    var value = GetValue(ctx, m);
                    if (value == null) continue;
                    writer.WritePropertyName(m.Name);
                    WriteValue(writer, value, sctx);
                }
                writer.WriteEndObject();
                writer.WriteStartArray("entities");

                // 对当前 context，定位持久ID组件类型及索引（若存在）
                var typeIndex = BuildTypeIndexMap(ctx);
                var pidComponentType = FindPersistentIdComponentType(ctx);
                var pidIndex = pidComponentType != null && typeIndex.TryGetValue(pidComponentType, out var pidx) ? pidx : -1;

                foreach (var e in EnumerateEntities(ctx))
                {
                    if (!ShouldSerializeEntity(ctx, e, sctx))
                        continue;
                    // 注册实体的上下文与 pid，用于实体引用令牌
                    sctx.EnsureRegistered(ctx.ContextInfo.Name, e);

                    // 适配器优先（按实体实例选择）
                    if (AdapterProvider != null && AdapterProvider.TryGetForEntity(e, sctx, out var adapter))
                    {
                        if (adapter.TrySerialize(e, sctx, writer))
                            continue;
                    }

                    // 可选：保存时自动回写 pid（添加或填充持久ID组件）
                    if (WriteBackPersistentIdOnSave && pidIndex >= 0)
                    {
                        if (e.HasComponent(pidIndex))
                        {
                            var comp = e.GetComponent(pidIndex);
                            if (!TryGetPersistentId(comp, out var existing) || string.IsNullOrEmpty(existing))
                            {
                                TrySetPersistentId(comp, sctx.GetId(e));
                                e.ReplaceComponent(pidIndex, comp);
                            }
                        }
                        else
                        {
                            var comp = e.CreateComponent(pidIndex, pidComponentType);
                            TrySetPersistentId(comp, sctx.GetId(e));
                            e.AddComponent(pidIndex, comp);
                        }
                    }
                    writer.WriteStartObject();
                    writer.WriteString("pid", sctx.GetId(e));
                    if (!string.IsNullOrEmpty(e.ClassKey))
                        writer.WriteString("class", e.ClassKey);
                    writer.WritePropertyName("components");
                    writer.WriteStartArray();

                    foreach (var comp in e.GetComponents())
                    {
                        if (comp == null) continue;
                        // 全局跳过带有 DontSerializeComponent 的组件类型
                        if (Attribute.IsDefined(comp.GetType(), typeof(DontSerializeComponentAttribute)))
                            continue;

                        // 快路径：若已为该类型注册了强类型 Writer，则优先使用
                        if (GeneratedSerializationRegistry.TryWriteComponent(comp, sctx, writer))
                            continue;

                        // 兜底：反射写入
                        writer.WriteStartObject();
                        writer.WriteString("type", comp.GetType().FullName);
                        writer.WritePropertyName("data");
                        WriteComponentData(writer, comp, sctx);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray(); // components
                    writer.WriteEndObject(); // entity
                }

                writer.WriteEndArray(); // entities
                writer.WriteEndObject(); // context
            }

            writer.WriteEndArray(); // contexts
            writer.WriteEndObject(); // root
            writer.Flush();
        }

        public void Load(IEnumerable<Entitas.IContext> contexts, Stream input)
        {
            using var doc = JsonDocument.Parse(input);
            var root = doc.RootElement;
            var dctx = new DeserializationContext();

            var contextsByName = contexts.ToDictionary(c => c.ContextInfo.Name, c => c);

            var version = root.TryGetProperty("version", out var versionElem) && versionElem.ValueKind == JsonValueKind.Number ? versionElem.GetInt32() : 1;

            // 读取目标 creationIndex（若有）；同时在需要时清空上下文
            var desiredCreationIndex = new Dictionary<string, int>();
            foreach (var ctxElem in root.GetProperty("contexts").EnumerateArray())
            {
                var ctxName = ctxElem.GetProperty("name").GetString();
                if (string.IsNullOrEmpty(ctxName))
                    continue;

                if (ctxElem.TryGetProperty("state", out var stateElem) && stateElem.ValueKind == JsonValueKind.Object &&
                    stateElem.TryGetProperty("creationIndex", out var ciElem) && ciElem.ValueKind == JsonValueKind.Number)
                {
                    desiredCreationIndex[ctxName] = ciElem.GetInt32();
                }

                if (ClearContextsOnLoad && contextsByName.TryGetValue(ctxName, out var target))
                {
                    // 读取前清空，避免与现有实体混合
                    // 若存在保留实体导致异常，抛出以提示调用侧先解绑。
                    target.Reset();
                }
            }

            // Phase 1: 建壳并建立 (context,pid) -> entity 映射
            foreach (var ctxElem in root.GetProperty("contexts").EnumerateArray())
            {
                var ctxName = ctxElem.GetProperty("name").GetString();
                if (!contextsByName.TryGetValue(ctxName, out var ctx))
                    continue; // 未提供对应 context，跳过

                foreach (var eElem in ctxElem.GetProperty("entities").EnumerateArray())
                {
                    // 更健壮地读取 pid，并在缺失或非法时抛出带上下文的异常
                    if (!eElem.TryGetProperty("pid", out var pidProp) || pidProp.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException($"Entity JSON missing string 'pid' in context '{ctxName}'.");
                    var pid = pidProp.GetString();
                    if (string.IsNullOrEmpty(pid))
                        throw new InvalidDataException($"Entity JSON contains empty 'pid' in context '{ctxName}'.");
                    string classKey = null;
                    if (eElem.TryGetProperty("class", out var cprop) && cprop.ValueKind == JsonValueKind.String)
                        classKey = cprop.GetString();
                    var entity = CreateEntity(ctx, classKey);
                    dctx.IdToEntity[(ctxName, pid)] = entity;
                }
            }

            // Phase 2: 回填组件并调用 After 钩子
            foreach (var ctxElem in root.GetProperty("contexts").EnumerateArray())
            {
                var ctxName = ctxElem.GetProperty("name").GetString();
                if (!contextsByName.TryGetValue(ctxName, out var ctx))
                    continue;

                // Type -> index 映射
                var typeIndex = BuildTypeIndexMap(ctx);
                var pidComponentType = FindPersistentIdComponentType(ctx);
                var pidComponentTypeName = pidComponentType?.FullName;
                var pidIndex = pidComponentType != null && typeIndex.TryGetValue(pidComponentType, out var pidx) ? pidx : -1;

                foreach (var eElem in ctxElem.GetProperty("entities").EnumerateArray())
                {
                    if (!eElem.TryGetProperty("pid", out var pidProp2) || pidProp2.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException($"Entity JSON missing string 'pid' in context '{ctxName}' during population.");
                    var pid = pidProp2.GetString();
                    if (string.IsNullOrEmpty(pid))
                        throw new InvalidDataException($"Entity JSON contains empty 'pid' in context '{ctxName}' during population.");
                    if (!dctx.IdToEntity.TryGetValue((ctxName, pid), out var entity))
                        continue;

                    // 适配器优先（按 JSON 选择）；未接管则回退默认反射
                    var usedAdapter = false;
                    if (AdapterProvider != null && AdapterProvider.TryGetForJson(ctx, eElem, out var adapter))
                    {
                        usedAdapter = adapter.TryDeserialize(entity, dctx, eElem);
                    }

                    if (!usedAdapter)
                    {
                        // 若存在持久ID组件类型，但 JSON 中未显式包含该组件，则提前创建并设置 Id
                        if (pidIndex >= 0 && !EntityJsonContainsComponent(eElem, pidComponentTypeName))
                        {
                            var pidComp = entity.CreateComponent(pidIndex, pidComponentType);
                            TrySetPersistentId(pidComp, pid);
                            entity.AddComponent(pidIndex, pidComp);
                        }

                        foreach (var cElem in eElem.GetProperty("components").EnumerateArray())
                        {
                            var typeName = cElem.GetProperty("type").GetString();
                            if (string.IsNullOrEmpty(typeName))
                                continue;

                            if (!TryResolveComponentType(typeName, out var compType))
                                continue;

                            if (!typeIndex.TryGetValue(compType, out var index))
                                continue; // 未知组件（也许版本不匹配），跳过

                            // 全局跳过带有 DontSerializeComponent 的组件类型（不回填）
                            if (Attribute.IsDefined(compType, typeof(DontSerializeComponentAttribute)))
                                continue;

                            var dataElem = cElem.GetProperty("data");

                            // 快路径：若已为该类型注册了强类型 Reader，则优先使用
                            if (GeneratedSerializationRegistry.TryReadComponent(entity, index, compType, dataElem, dctx))
                                continue;

                            // 兜底：反射回填
                            var comp = entity.CreateComponent(index, compType);
                            PopulateComponentData(dataElem, comp, dctx);
                            entity.AddComponent(index, comp);
                        }
                    }

                    // After 钩子：若适配器存在，调用其收尾
                    if (AdapterProvider != null && AdapterProvider.TryGetForJson(ctx, eElem, out var adapter2))
                        adapter2.AfterDeserialized(entity, dctx);
                }

                // 设置 creationIndex（schema>=2 才有）。在创建完所有实体之后设置，以确保后续新建实体的 Id 与保存时连续。
                if (version >= 2 && desiredCreationIndex.TryGetValue(ctxName, out var ci))
                {
                    TrySetCreationIndex(ctx, ci);
                }

                // 回填 Context 自定义变量（最后进行，保证可解析到实体引用与组件）
                if (ctxElem.TryGetProperty("vars", out var varsElem) && varsElem.ValueKind == JsonValueKind.Object)
                {
                    foreach (var m in GetSerializableContextMembers(ctx.GetType()))
                    {
                        if (!varsElem.TryGetProperty(m.Name, out var memberElem))
                            continue;
                        var targetType = GetMemberType(m);
                        var value = ReadValue(memberElem, targetType, dctx);
                        SetValue(ctx, m, value);
                    }
                }
            }
        }

        // ------------------------
        // 对外公开的“部分自定义 + 部分默认反射”辅助方法
        // 说明：这些是静态帮助方法，方便你在实体的 partial 钩子中调用。
        // - 写入时：处于 components 数组上下文中，可直接写入一个或多个组件条目。
        // - 读取时：传入实体对应的 entityJson（包含 pid / components），可按类型过滤回填。

        /// 写入单个组件条目：形如 { "type": FullName, "data": {...} }
        public static void WriteComponentReflective(Entitas.IComponent component, SerializationContext sctx, Utf8JsonWriter writer)
        {
            if (component == null) return;
            if (Attribute.IsDefined(component.GetType(), typeof(DontSerializeComponentAttribute))) return;
            writer.WriteStartObject();
            writer.WriteString("type", component.GetType().FullName);
            writer.WritePropertyName("data");
            WriteComponentData(writer, component, sctx);
            writer.WriteEndObject();
        }

        /// 写入实体的多个组件条目；可用 filter 选择性包含（返回 true 则写入）。
        public static void WriteComponentsReflective(Entitas.Entity entity, SerializationContext sctx, Utf8JsonWriter writer, Func<Entitas.IComponent, bool> filter = null)
        {
            var comps = entity.GetComponents();
            for (var i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                if (Attribute.IsDefined(c.GetType(), typeof(DontSerializeComponentAttribute))) continue;
                if (filter != null && !filter(c)) continue;
                WriteComponentReflective(c, sctx, writer);
            }
        }

        /// 根据组件 FullName 回填单个组件；成功返回 true。
        public static bool PopulateComponentReflective(Entitas.Entity entity, DeserializationContext dctx, string componentFullName, JsonElement data)
        {
            if (string.IsNullOrEmpty(componentFullName)) return false;
            if (!TryResolveComponentType(componentFullName, out var compType)) return false;

            var typeIndex = BuildTypeIndexMapFromEntity(entity);
            if (!typeIndex.TryGetValue(compType, out var index)) return false;

            var comp = entity.CreateComponent(index, compType);
            PopulateComponentData(data, comp, dctx);
            entity.AddComponent(index, comp);
            return true;
        }

        /// 回填实体的多个组件；可用 filter 选择性包含（传入 JSON 中的 type FullName，返回 true 则回填）。
        public static void PopulateComponentsReflective(Entitas.Entity entity, DeserializationContext dctx, JsonElement entityJson, Func<string, bool> filter = null)
        {
            if (!entityJson.TryGetProperty("components", out var arr)) return;
            foreach (var cElem in arr.EnumerateArray())
            {
                var typeName = cElem.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (string.IsNullOrEmpty(typeName)) continue;
                if (filter != null && !filter(typeName)) continue;
                var data = cElem.GetProperty("data");
                PopulateComponentReflective(entity, dctx, typeName, data);
            }
        }

        // 供源码生成器写读器调用的桥接方法：仅写入 / 回填 data 内容。
        // 注意：保持与默认反射路径一致的行为与过滤规则由调用方保证。
        public static void WriteComponentDataPublic(Entitas.IComponent component, SerializationContext sctx, Utf8JsonWriter writer)
        {
            WriteComponentData(writer, component, sctx);
        }

        public static void PopulateComponentDataPublic(JsonElement data, Entitas.IComponent component, DeserializationContext dctx)
        {
            PopulateComponentData(data, component, dctx);
        }

        // --- 内部工具 ---

        static IEnumerable<Entitas.Entity> EnumerateEntities(Entitas.IContext ctx)
        {
            // 通过反射调用 IContext<TEntity>.GetEntities()
            var mi = ctx.GetType().GetMethod("GetEntities", Type.EmptyTypes);
            if (mi == null)
                yield break;
            var result = mi.Invoke(ctx, null);
            if (result is IEnumerable enumerable)
            {
                foreach (var o in enumerable)
                {
                    if (o is Entitas.Entity e)
                        yield return e;
                }
            }
        }

        static Entitas.Entity CreateEntity(Entitas.IContext ctx, string classKey)
        {
            // Prefer CreateEntity(string) if available; fallback to parameterless.
            var miWithKey = ctx.GetType().GetMethod("CreateEntity", new[] { typeof(string) });
            object obj;
            if (miWithKey != null)
                obj = miWithKey.Invoke(ctx, new object[] { classKey });
            else
            {
                var mi = ctx.GetType().GetMethod("CreateEntity", Type.EmptyTypes);
                obj = mi?.Invoke(ctx, null);
                if (obj is Entitas.Entity e && !string.IsNullOrEmpty(classKey))
                {
                    var setter = typeof(Entitas.Entity).GetMethod("__SetClassKey", BindingFlags.Instance | BindingFlags.NonPublic);
                    setter?.Invoke(e, new object[] { classKey });
                }
            }
            return (Entitas.Entity)obj;
        }

        static Dictionary<Type, int> BuildTypeIndexMap(Entitas.IContext ctx)
        {
            var map = new Dictionary<Type, int>();
            var types = ctx.ContextInfo.ComponentTypes;
            if (types == null) return map;
            for (var i = 0; i < types.Length; i++)
            {
                var t = types[i];
                if (t != null && !map.ContainsKey(t))
                    map.Add(t, i);
            }
            return map;
        }

        // 仅返回“在具体 Context 类型上声明”的公共实例字段/属性，且满足序列化条件
        static IEnumerable<MemberInfo> GetSerializableContextMembers(Type ctxType)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
            foreach (var f in ctxType.GetFields(flags))
            {
                if (f.IsStatic) continue;
                if (Attribute.IsDefined(f, typeof(DontSerializeComponentAttribute))) continue; // 不适用，但防御
                if (Attribute.IsDefined(f, typeof(DontSerializeAttribute))) continue;
                yield return f;
            }

            foreach (var p in ctxType.GetProperties(flags))
            {
                if (!p.CanRead || !p.CanWrite) continue;
                if (Attribute.IsDefined(p, typeof(DontSerializeComponentAttribute))) continue;
                if (Attribute.IsDefined(p, typeof(DontSerializeAttribute))) continue;
                yield return p;
            }
        }

        static int TryGetCreationIndex(Entitas.IContext ctx)
        {
            // 优先反射读取 Context<TEntity>._creationIndex
            var t = ctx.GetType();
            while (t != null)
            {
                var fi = t.GetField("_creationIndex", BindingFlags.Instance | BindingFlags.NonPublic);
                if (fi != null && fi.FieldType == typeof(int))
                {
                    return (int)fi.GetValue(ctx);
                }
                t = t.BaseType;
            }

            // 兜底：取实体最大 Id + 1（可能与真实值不一致，但可用）。
            var maxId = -1;
            foreach (var e in EnumerateEntities(ctx))
                if (e.Id > maxId) maxId = e.Id;
            return maxId + 1;
        }

        static void TrySetCreationIndex(Entitas.IContext ctx, int creationIndex)
        {
            var t = ctx.GetType();
            while (t != null)
            {
                var fi = t.GetField("_creationIndex", BindingFlags.Instance | BindingFlags.NonPublic);
                if (fi != null && fi.FieldType == typeof(int))
                {
                    fi.SetValue(ctx, creationIndex);
                    return;
                }
                t = t.BaseType;
            }
        }

        static Dictionary<Type, int> BuildTypeIndexMapFromEntity(Entitas.Entity entity)
        {
            var map = new Dictionary<Type, int>();
            var types = entity.ContextInfo.ComponentTypes;
            if (types == null) return map;
            for (var i = 0; i < types.Length; i++)
            {
                var t = types[i];
                if (t != null && !map.ContainsKey(t))
                    map.Add(t, i);
            }
            return map;
        }

        static Type FindPersistentIdComponentType(Entitas.IContext ctx)
        {
            var types = ctx.ContextInfo.ComponentTypes;
            if (types == null) return null;
            foreach (var t in types)
            {
                if (t == null) continue;
                if (typeof(IPersistentIdComponent).IsAssignableFrom(t))
                    return t;
                if (t.Name == "PersistentIdComponent")
                    return t;
            }
            return null;
        }

        static bool EntityJsonContainsComponent(JsonElement entityElem, string fullTypeName)
        {
            if (string.IsNullOrEmpty(fullTypeName)) return false;
            if (!entityElem.TryGetProperty("components", out var arr)) return false;
            foreach (var cElem in arr.EnumerateArray())
            {
                if (cElem.TryGetProperty("type", out var tn) && tn.GetString() == fullTypeName)
                    return true;
            }
            return false;
        }

        static void TrySetPersistentId(object comp, string pid)
        {
            if (comp is IPersistentIdComponent pidComp)
            {
                pidComp.Id = pid;
                return;
            }

            var t = comp.GetType();
            var m = t.GetMember("Id", BindingFlags.Instance | BindingFlags.Public).FirstOrDefault()
                    ?? t.GetMember("Value", BindingFlags.Instance | BindingFlags.Public).FirstOrDefault();
            if (m != null)
            {
                if (m is FieldInfo fi && fi.FieldType == typeof(string))
                {
                    fi.SetValue(comp, pid);
                    return;
                }
                if (m is PropertyInfo pi && pi.CanWrite && pi.PropertyType == typeof(string))
                {
                    pi.SetValue(comp, pid);
                    return;
                }
            }
        }

        bool ShouldSerializeEntity(Entitas.IContext ctx, Entitas.Entity e, SerializationContext sctx)
        {
            var key = e.ClassKey;
            if (ClassKeyBlacklist != null && !string.IsNullOrEmpty(key) && ClassKeyBlacklist.Contains(key))
                return false;
            if (ClassKeyWhitelist != null && ClassKeyWhitelist.Count > 0)
            {
                if (string.IsNullOrEmpty(key) || !ClassKeyWhitelist.Contains(key))
                    return false;
            }
            if (EntityFilter != null)
                return EntityFilter(ctx, e, sctx);
            return true;
        }

        static bool TryGetPersistentId(object comp, out string pid)
        {
            if (comp is IPersistentIdComponent pidComp)
            {
                pid = pidComp.Id;
                return true;
            }

            var t = comp.GetType();
            var m = t.GetMember("Id", BindingFlags.Instance | BindingFlags.Public).FirstOrDefault()
                    ?? t.GetMember("Value", BindingFlags.Instance | BindingFlags.Public).FirstOrDefault();
            if (m is FieldInfo fi && fi.FieldType == typeof(string))
            {
                pid = (string)fi.GetValue(comp);
                return true;
            }
            if (m is PropertyInfo pi && pi.CanRead && pi.PropertyType == typeof(string))
            {
                pid = (string)pi.GetValue(comp);
                return true;
            }

            pid = null;
            return false;
        }

        static bool TryResolveComponentType(string fullName, out Type type)
        {
            // 简单解析：在已加载程序集里按 FullName 寻找
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                type = asm.GetType(fullName, throwOnError: false, ignoreCase: false);
                if (type != null)
                    return true;
            }
            type = null;
            return false;
        }

        // 回退：移除 OnEntityCreatedDuringLoad 支持与 typed-entity 回调路径

        static void WriteComponentData(Utf8JsonWriter writer, Entitas.IComponent component, SerializationContext sctx)
        {
            writer.WriteStartObject();
            var type = component.GetType();
            foreach (var m in GetSerializableMembers(type))
            {
                var name = m.Name;
                var value = GetValue(component, m);
                if (value == null)
                    continue;

                writer.WritePropertyName(name);
                WriteValue(writer, value, sctx);
            }
            writer.WriteEndObject();
        }

        static void PopulateComponentData(JsonElement data, Entitas.IComponent component, DeserializationContext dctx)
        {
            var type = component.GetType();
            foreach (var m in GetSerializableMembers(type))
            {
                if (!data.TryGetProperty(m.Name, out var elem))
                    continue;

                var memberType = GetMemberType(m);
                object value = ReadValue(elem, memberType, dctx);
                if (value == null)
                {
                    // 若为非可空值类型，回退为默认值，避免赋 null 抛异常
                    var underlying = Nullable.GetUnderlyingType(memberType);
                    if (memberType.IsValueType && underlying == null)
                        value = Activator.CreateInstance(memberType);
                }
                SetValue(component, m, value);
            }
        }

        static IEnumerable<MemberInfo> GetSerializableMembers(Type type)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
            foreach (var f in type.GetFields(flags))
            {
                if (f.IsStatic) continue;
                if (Attribute.IsDefined(f, typeof(DontSerializeAttribute))) continue;
                yield return f;
            }
            foreach (var p in type.GetProperties(flags))
            {
                if (!p.CanRead || !p.CanWrite) continue;
                if (Attribute.IsDefined(p, typeof(DontSerializeAttribute))) continue;
                yield return p;
            }
        }

        static Type GetMemberType(MemberInfo m) => m switch
        {
            FieldInfo fi => fi.FieldType,
            PropertyInfo pi => pi.PropertyType,
            _ => typeof(object)
        };

        static object GetValue(object obj, MemberInfo m) => m switch
        {
            FieldInfo fi => fi.GetValue(obj),
            PropertyInfo pi => pi.GetValue(obj),
            _ => null
        };

        static void SetValue(object obj, MemberInfo m, object value)
        {
            switch (m)
            {
                case FieldInfo fi:
                    fi.SetValue(obj, value);
                    break;
                case PropertyInfo pi:
                    pi.SetValue(obj, value);
                    break;
            }
        }

        static void WriteValue(Utf8JsonWriter writer, object value, SerializationContext sctx)
        {
            switch (value)
            {
                case null:
                    writer.WriteNullValue();
                    break;
                case string s:
                    writer.WriteStringValue(s);
                    break;
                case bool b:
                    writer.WriteBooleanValue(b);
                    break;
                case byte by:
                    writer.WriteNumberValue(by);
                    break;
                case sbyte sb:
                    writer.WriteNumberValue(sb);
                    break;
                case short sh:
                    writer.WriteNumberValue(sh);
                    break;
                case ushort ush:
                    writer.WriteNumberValue(ush);
                    break;
                case int i:
                    writer.WriteNumberValue(i);
                    break;
                case long l:
                    writer.WriteNumberValue(l);
                    break;
                case uint ui:
                    writer.WriteNumberValue(ui);
                    break;
                case ulong ul:
                    writer.WriteNumberValue(ul);
                    break;
                case float f:
                    // System.Text.Json 不支持 NaN/Infinity 的 number 直写，使用字符串保底
                    if (float.IsNaN(f) || float.IsInfinity(f))
                        writer.WriteStringValue(f.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    else
                        writer.WriteNumberValue(f);
                    break;
                case double d:
                    if (double.IsNaN(d) || double.IsInfinity(d))
                        writer.WriteStringValue(d.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    else
                        writer.WriteNumberValue(d);
                    break;
                case decimal m:
                    writer.WriteNumberValue(m);
                    break;
                default:
                    {
                        var t = value.GetType();
                        // 实体引用令牌
                        if (typeof(Entitas.Entity).IsAssignableFrom(t))
                        {
                            var ent = (Entitas.Entity)value;
                            writer.WriteStartObject();
                            writer.WriteBoolean("__entityRef", true);
                            writer.WriteString("context", sctx.GetContext(ent));
                            writer.WriteString("id", sctx.GetId(ent));
                            writer.WriteEndObject();
                            return;
                        }

                        // IDictionary 支持（序列化为数组条目）
                        if (value is IDictionary dict)
                        {
                            writer.WriteStartArray();
                            foreach (DictionaryEntry entry in dict)
                            {
                                writer.WriteStartObject();
                                writer.WritePropertyName("k");
                                WriteValue(writer, entry.Key, sctx);
                                writer.WritePropertyName("v");
                                WriteValue(writer, entry.Value, sctx);
                                writer.WriteEndObject();
                            }
                            writer.WriteEndArray();
                            return;
                        }

                        // IEnumerable 支持（但排除 string 已前置）
                        if (value is IEnumerable enumerable)
                        {
                            writer.WriteStartArray();
                            foreach (var item in enumerable)
                                WriteValue(writer, item, sctx);
                            writer.WriteEndArray();
                            return;
                        }

                        // 枚举写字符串名称
                        if (t.IsEnum)
                        {
                            writer.WriteStringValue(value.ToString());
                            return;
                        }

                        // 一般对象：递归写 public 字段/属性
                        writer.WriteStartObject();
                        foreach (var m in GetSerializableMembers(t))
                        {
                            var name = m.Name;
                            var v = GetValue(value, m);
                            if (v == null) continue;
                            writer.WritePropertyName(name);
                            WriteValue(writer, v, sctx);
                        }
                        writer.WriteEndObject();
                        return;
                    }
            }
        }

        static object ReadValue(JsonElement elem, Type targetType, DeserializationContext dctx)
        {
            try
            {
                if (targetType == typeof(string)) return elem.ValueKind == JsonValueKind.Null ? null : elem.GetString();
                if (targetType == typeof(bool)) return elem.GetBoolean();
                if (targetType == typeof(byte)) return (byte)elem.GetInt32();
                if (targetType == typeof(sbyte)) return (sbyte)elem.GetInt32();
                if (targetType == typeof(short)) return (short)elem.GetInt32();
                if (targetType == typeof(ushort)) return (ushort)elem.GetInt32();
                if (targetType == typeof(int)) return elem.GetInt32();
                if (targetType == typeof(long)) return elem.GetInt64();
                if (targetType == typeof(uint)) return (uint)elem.GetUInt64();
                if (targetType == typeof(ulong)) return elem.GetUInt64();
                if (targetType == typeof(float))
                {
                    if (elem.ValueKind == JsonValueKind.String)
                    {
                        var s = elem.GetString();
                        if (string.Equals(s, "NaN", StringComparison.OrdinalIgnoreCase)) return float.NaN;
                        if (string.Equals(s, "Infinity", StringComparison.OrdinalIgnoreCase)) return float.PositiveInfinity;
                        if (string.Equals(s, "-Infinity", StringComparison.OrdinalIgnoreCase)) return float.NegativeInfinity;
                        if (float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fv)) return fv;
                        return null;
                    }
                    return elem.GetSingle();
                }
                if (targetType == typeof(double))
                {
                    if (elem.ValueKind == JsonValueKind.String)
                    {
                        var s = elem.GetString();
                        if (string.Equals(s, "NaN", StringComparison.OrdinalIgnoreCase)) return double.NaN;
                        if (string.Equals(s, "Infinity", StringComparison.OrdinalIgnoreCase)) return double.PositiveInfinity;
                        if (string.Equals(s, "-Infinity", StringComparison.OrdinalIgnoreCase)) return double.NegativeInfinity;
                        if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dv)) return dv;
                        return null;
                    }
                    return elem.GetDouble();
                }
                if (targetType == typeof(decimal)) return elem.GetDecimal();

                // 实体引用令牌
                if (typeof(Entitas.Entity).IsAssignableFrom(targetType))
                {
                    if (elem.ValueKind == JsonValueKind.Object)
                    {
                        var ctxName = elem.TryGetProperty("context", out var c) ? c.GetString() : null;
                        var id = elem.TryGetProperty("id", out var i) ? i.GetString() : null;
                        if (!string.IsNullOrEmpty(ctxName) && !string.IsNullOrEmpty(id))
                            return dctx.Resolve(ctxName, id);
                    }
                    return null;
                }

                // 数组
                if (targetType.IsArray && elem.ValueKind == JsonValueKind.Array)
                {
                    var et = targetType.GetElementType();
                    var list = new List<object>();
                    foreach (var x in elem.EnumerateArray())
                        list.Add(ReadValue(x, et, dctx));
                    var arr = Array.CreateInstance(et, list.Count);
                    for (var i = 0; i < list.Count; i++)
                        arr.SetValue(list[i], i);
                    return arr;
                }

                // List<T>
                if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(List<>))
                {
                    var et = targetType.GetGenericArguments()[0];
                    var list = (IList)Activator.CreateInstance(targetType);
                    foreach (var x in elem.EnumerateArray())
                        list.Add(ReadValue(x, et, dctx));
                    return list;
                }

                // Dictionary<K,V>（数组形式的 {k,v}）
                if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
                {
                    var args = targetType.GetGenericArguments();
                    var kt = args[0]; var vt = args[1];
                    var dict = (IDictionary)Activator.CreateInstance(targetType);
                    foreach (var pair in elem.EnumerateArray())
                    {
                        var k = ReadValue(pair.GetProperty("k"), kt, dctx);
                        var v = ReadValue(pair.GetProperty("v"), vt, dctx);
                        dict.Add(k, v);
                    }
                    return dict;
                }

                // 枚举（期望字符串名称）
                if (targetType.IsEnum)
                {
                    if (elem.ValueKind == JsonValueKind.String)
                        return Enum.Parse(targetType, elem.GetString());
                    if (elem.ValueKind == JsonValueKind.Number)
                        return Enum.ToObject(targetType, elem.GetInt32());
                }

                // 常规对象：递归设置 public 字段/属性
                if (elem.ValueKind == JsonValueKind.Object)
                {
                    var obj = Activator.CreateInstance(targetType);
                    foreach (var m in GetSerializableMembers(targetType))
                    {
                        if (elem.TryGetProperty(m.Name, out var p))
                        {
                            var mv = ReadValue(p, GetMemberType(m), dctx);
                            SetValue(obj, m, mv);
                        }
                    }
                    return obj;
                }

                // 兜底：用 System.Text.Json 反序列化为目标类型（使用默认选项）
                return JsonSerializer.Deserialize(elem.GetRawText(), targetType, s_DefaultJsonOptions ?? new JsonSerializerOptions { IncludeFields = false, WriteIndented = false });
            }
            catch
            {
                return null;
            }
        }
    }
}
