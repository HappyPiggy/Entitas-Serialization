using System;
using System.Collections.Generic;

namespace Entitas.Serialization {

    /// Registry to optionally register fast-path component writers/readers.
    public static class GeneratedSerializationRegistry {
        public delegate void ComponentWriter(IComponent component, SerializationContext sctx, Dictionary<string, object> data);
        public delegate void ComponentReader(Entity entity, int index, Dictionary<string, object> data, DeserializationContext dctx);

        static readonly Dictionary<Type, ComponentWriter> s_writers = new Dictionary<Type, ComponentWriter>();
        static readonly Dictionary<Type, ComponentReader> s_readers = new Dictionary<Type, ComponentReader>();

        public static void Register(Type componentType, ComponentWriter writer, ComponentReader reader) {
            if (componentType == null) throw new ArgumentNullException("componentType");
            if (writer != null) s_writers[componentType] = writer;
            if (reader != null) s_readers[componentType] = reader;
        }

        public static void Clear() {
            s_writers.Clear();
            s_readers.Clear();
        }

        public static bool TryWriteComponent(IComponent component, SerializationContext sctx, List<object> componentsArray) {
            if (component == null) return false;
            ComponentWriter cw;
            if (!s_writers.TryGetValue(component.GetType(), out cw) || cw == null)
                return false;

            var pack = new Dictionary<string, object>();
            pack["type"] = component.GetType().FullName;
            var data = new Dictionary<string, object>();
            pack["data"] = data;
            cw(component, sctx, data);
            componentsArray.Add(pack);
            return true;
        }

        public static bool TryReadComponent(Entity entity, int index, Type componentType, Dictionary<string, object> data, DeserializationContext dctx) {
            if (entity == null || componentType == null) return false;
            ComponentReader cr;
            if (!s_readers.TryGetValue(componentType, out cr) || cr == null)
                return false;
            cr(entity, index, data, dctx);
            return true;
        }
    }
}

