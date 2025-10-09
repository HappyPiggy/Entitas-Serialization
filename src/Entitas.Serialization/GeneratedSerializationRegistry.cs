using System;
using System.Collections.Generic;
using System.Text.Json;
using Entitas;

namespace Entitas.Serialization
{
    /// 注册表：供源码生成器或外部在启动时注册组件的强类型读写器。
    /// JsonEntitySerializer 将优先调用这里的 Writer/Reader，失败时回退默认反射路径。
    public static class GeneratedSerializationRegistry
    {
        // Writer 负责仅写入 data 对象的内容；外层 {type, data} 由调用方包装。
        public delegate void ComponentWriter(IComponent component, SerializationContext sctx, Utf8JsonWriter writer);

        // Reader 负责创建并回填组件，并将其添加到实体。
        public delegate void ComponentReader(Entity entity, int index, JsonElement data, DeserializationContext dctx);

        static readonly Dictionary<Type, ComponentWriter> s_writers = new Dictionary<Type, ComponentWriter>();
        static readonly Dictionary<Type, ComponentReader> s_readers = new Dictionary<Type, ComponentReader>();
        static readonly Dictionary<Type, int> s_writerInvokeCounts = new Dictionary<Type, int>();
        static readonly Dictionary<Type, int> s_readerInvokeCounts = new Dictionary<Type, int>();

        /// 注册某组件类型的写读实现；可多次调用以覆盖。
        public static void Register(Type componentType, ComponentWriter writer, ComponentReader reader)
        {
            if (componentType == null) throw new ArgumentNullException(nameof(componentType));
            if (writer != null)
            {
                s_writers[componentType] = writer;
                s_writerInvokeCounts[componentType] = 0;
            }
            if (reader != null)
            {
                s_readers[componentType] = reader;
                s_readerInvokeCounts[componentType] = 0;
            }
        }

        /// 清空注册表（测试用）。
        public static void Clear()
        {
            s_writers.Clear();
            s_readers.Clear();
            s_writerInvokeCounts.Clear();
            s_readerInvokeCounts.Clear();
        }

        /// 查询某组件类型是否已注册（测试与诊断用）。
        public static bool IsRegistered(Type componentType)
        {
            if (componentType == null) return false;
            return s_writers.ContainsKey(componentType) && s_readers.ContainsKey(componentType);
        }

        /// 尝试写入组件（包含 { "type", "data" } 包装）。成功返回 true。
        public static bool TryWriteComponent(IComponent component, SerializationContext sctx, Utf8JsonWriter writer)
        {
            if (component == null)
                return false;

            var type = component.GetType();
            if (!s_writers.TryGetValue(type, out var cw) || cw == null)
                return false;

            writer.WriteStartObject();
            writer.WriteString("type", type.FullName);
            writer.WritePropertyName("data");
            cw(component, sctx, writer);
            writer.WriteEndObject();
            if (s_writerInvokeCounts.ContainsKey(type))
                s_writerInvokeCounts[type] += 1;
            else
                s_writerInvokeCounts[type] = 1;
            return true;
        }

        /// 尝试读取组件（根据类型找到 Reader，自行创建与 AddComponent）。成功返回 true。
        public static bool TryReadComponent(Entity entity, int index, Type componentType, JsonElement data, DeserializationContext dctx)
        {
            if (entity == null || componentType == null)
                return false;

            if (!s_readers.TryGetValue(componentType, out var cr) || cr == null)
                return false;

            cr(entity, index, data, dctx);
            if (s_readerInvokeCounts.ContainsKey(componentType))
                s_readerInvokeCounts[componentType] += 1;
            else
                s_readerInvokeCounts[componentType] = 1;
            return true;
        }

        // 仅测试与诊断使用：获取指定组件被快路径调用的次数（0 表示未调用/未注册）。
        public static int GetWriteInvokeCount(Type componentType)
            => componentType != null && s_writerInvokeCounts.TryGetValue(componentType, out var c) ? c : 0;

        public static int GetReadInvokeCount(Type componentType)
            => componentType != null && s_readerInvokeCounts.TryGetValue(componentType, out var c) ? c : 0;
    }
}
