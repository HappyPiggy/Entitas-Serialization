using System;
using System.Collections.Generic;
using System.IO;

namespace Entitas.Serialization {

    // 值类型二进制注册表：为特定类型注册自定义写/读，支持跳过（长度前缀）。
    public static class BinaryValueSerializationRegistry {
        public delegate void ValueWriter(object value, SerializationContext sctx, BinaryWriter writer);
        public delegate object ValueReader(BinaryReader reader, Type targetType, DeserializationContext dctx);

        static readonly Dictionary<Type, ValueWriter> s_writers = new Dictionary<Type, ValueWriter>();
        static readonly Dictionary<Type, ValueReader> s_readers = new Dictionary<Type, ValueReader>();

        public static void Register(Type type, ValueWriter writer, ValueReader reader) {
            if (type == null) throw new ArgumentNullException("type");
            if (writer != null) s_writers[type] = writer;
            if (reader != null) s_readers[type] = reader;
        }

        public static void Clear() { s_writers.Clear(); s_readers.Clear(); }

        public static bool HasWriter(Type t) { ValueWriter w; return t != null && s_writers.TryGetValue(t, out w) && w != null; }

        // 写：写入 payload 长度 + payload
        public static void Write(object value, SerializationContext sctx, BinaryWriter bw) {
            if (value == null) { bw.Write(0); return; }
            ValueWriter w; if (!s_writers.TryGetValue(value.GetType(), out w) || w == null) { bw.Write(0); return; }
            using (var ms = new MemoryStream()) using (var inner = new BinaryWriter(ms)) { w(value, sctx, inner); inner.Flush(); var buf = ms.ToArray(); bw.Write(buf.Length); bw.Write(buf); }
        }

        // 读：读取长度 + payload，然后调用 reader
        public static object Read(Type targetType, BinaryReader br, DeserializationContext dctx) {
            var len = br.ReadInt32();
            ValueReader r; if (!s_readers.TryGetValue(targetType, out r) || r == null) { br.ReadBytes(len); return null; }
            using (var ms = new MemoryStream(br.ReadBytes(len))) using (var inner = new BinaryReader(ms)) { return r(inner, targetType, dctx); }
        }

        public static void Skip(BinaryReader br) { var len = br.ReadInt32(); br.ReadBytes(len); }
    }
}

