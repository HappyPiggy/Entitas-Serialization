using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Entitas.Serialization {

    /// Registry to optionally register fast-path component writers/readers.
    public static class GeneratedSerializationRegistry {
        public delegate void ComponentWriter(IComponent component, SerializationContext sctx, JsonWriter writer);
        public delegate void ComponentReader(Entity entity, int index, JToken data, DeserializationContext dctx);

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

        /// Writes a full component object: { "type": fullName, "data": { ... } }
        public static bool TryWriteComponent(IComponent component, SerializationContext sctx, JsonWriter writer) {
            if (component == null) return false;
            ComponentWriter cw;
            if (!s_writers.TryGetValue(component.GetType(), out cw) || cw == null)
                return false;

            writer.WriteStartObject();
            writer.WritePropertyName("type");
            writer.WriteValue(component.GetType().FullName);
            writer.WritePropertyName("data");
            writer.WriteStartObject();
            cw(component, sctx, writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
            return true;
        }

        public static bool TryReadComponent(Entity entity, int index, Type componentType, JToken data, DeserializationContext dctx) {
            if (entity == null || componentType == null) return false;
            ComponentReader cr;
            if (!s_readers.TryGetValue(componentType, out cr) || cr == null)
                return false;
            cr(entity, index, data, dctx);
            return true;
        }
    }
}
