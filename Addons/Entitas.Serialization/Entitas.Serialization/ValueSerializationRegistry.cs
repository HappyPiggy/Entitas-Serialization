using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Entitas.Serialization {

    // Zero-intrusion value-level serializer registry. Lets callers plug custom
    // writers/readers for specific types without modifying those types.
    public static class ValueSerializationRegistry {
        public delegate void ValueWriter(object value, SerializationContext sctx, JsonWriter writer);
        public delegate object ValueReader(JToken token, Type targetType, DeserializationContext dctx);

        static readonly Dictionary<Type, ValueWriter> s_writers = new Dictionary<Type, ValueWriter>();
        static readonly Dictionary<Type, ValueReader> s_readers = new Dictionary<Type, ValueReader>();

        public static void Register(Type type, ValueWriter writer, ValueReader reader) {
            if (type == null) throw new ArgumentNullException("type");
            if (writer != null) s_writers[type] = writer;
            if (reader != null) s_readers[type] = reader;
        }

        public static void Clear() {
            s_writers.Clear();
            s_readers.Clear();
        }

        public static bool TryWrite(object value, SerializationContext sctx, JsonWriter writer) {
            if (value == null) return false;
            ValueWriter vw;
            if (!s_writers.TryGetValue(value.GetType(), out vw) || vw == null)
                return false;
            vw(value, sctx, writer);
            return true;
        }

        public static bool TryRead(Type targetType, JToken token, DeserializationContext dctx, out object result) {
            result = null;
            if (targetType == null) return false;
            ValueReader vr;
            if (!s_readers.TryGetValue(targetType, out vr) || vr == null)
                return false;
            result = vr(token, targetType, dctx);
            return true;
        }
    }
}

