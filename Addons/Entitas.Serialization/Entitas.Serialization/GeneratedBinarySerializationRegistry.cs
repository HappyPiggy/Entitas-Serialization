using System;
using System.Collections.Generic;
using System.IO;

namespace Entitas.Serialization {

    // 组件二进制快速路径注册表：与 JSON 版本对等，但使用 BinaryWriter/BinaryReader。
    public static class GeneratedBinarySerializationRegistry {
        public delegate void ComponentWriter(IComponent component, SerializationContext sctx, BinaryWriter writer);
        public delegate void ComponentReader(Entity entity, int index, BinaryReader reader, DeserializationContext dctx);

        static readonly Dictionary<Type, ComponentWriter> s_writers = new Dictionary<Type, ComponentWriter>();
        static readonly Dictionary<Type, ComponentReader> s_readers = new Dictionary<Type, ComponentReader>();

        public static void Register(Type componentType, ComponentWriter writer, ComponentReader reader) {
            if (componentType == null) throw new ArgumentNullException("componentType");
            if (writer != null) s_writers[componentType] = writer;
            if (reader != null) s_readers[componentType] = reader;
        }

        public static void Clear() { s_writers.Clear(); s_readers.Clear(); }

        public static bool TryGetWriter(Type t, out ComponentWriter w) { return s_writers.TryGetValue(t, out w) && w != null; }
        public static bool TryGetReader(Type t, out ComponentReader r) { return s_readers.TryGetValue(t, out r) && r != null; }
    }
}

