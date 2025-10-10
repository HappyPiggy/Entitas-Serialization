using System;
using System.Collections.Generic;
using System.IO;
using Entitas;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Entitas.Serialization {

    /// Convenience helpers to save/load with optional systems pausing
    /// and optional JSON dump for debugging.
    public static class SerializationRunner {

        // When true and dumpTo is null, dumps will be written to DefaultDumpDirectory by default.
        public static bool DumpToDiskByDefault = true;
        public static string DefaultDumpDirectory = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dist");

        public static void SaveWithSystems(
            IEntitySerializer serializer,
            IEnumerable<IContext> contexts,
            Systems systems,
            Stream output,
            bool dumpJson = false,
            TextWriter dumpTo = null
        ) {
            if (systems != null) systems.DeactivateReactiveSystems();
            try {
                serializer.Save(contexts, output);

                if (dumpJson) TryDumpJson(output, dumpTo);
            }
            finally {
                if (systems != null) systems.ActivateReactiveSystems();
            }
        }

        public static void LoadWithSystems(
            IEntitySerializer serializer,
            IEnumerable<IContext> contexts,
            Systems systems,
            Stream input
        ) {
            if (systems != null) systems.DeactivateReactiveSystems();
            try {
                serializer.Load(contexts, input);
            }
            finally {
                if (systems != null) systems.ActivateReactiveSystems();
            }
        }

        // Overloads aligned with master: dump to a specified file with optional indentation.
        public static void SaveWithSystems(
            IEntitySerializer serializer,
            IEnumerable<IContext> contexts,
            Systems systems,
            Stream output,
            bool dumpJson,
            string dumpFilePath = null,
            bool dumpIndented = true
        ) {
            if (systems != null) systems.DeactivateReactiveSystems();
            try {
                using (var buffer = new MemoryStream()) {
                    serializer.Save(contexts, buffer);

                    // copy back to caller output (net35: MemoryStream.WriteTo)
                    buffer.Position = 0;
                    buffer.WriteTo(output);
                    try { output.Flush(); } catch { /* ignore */ }

                    if (!dumpJson) return;

                    // choose path if none provided
                    if (string.IsNullOrEmpty(dumpFilePath)) {
                        var name = "entitas_dump_" + Guid.NewGuid().ToString("N") + ".json";
                        dumpFilePath = System.IO.Path.Combine(Environment.CurrentDirectory, name);
                    }
                    var dir = System.IO.Path.GetDirectoryName(dumpFilePath);
                    if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

                    buffer.Position = 0;
                    // 若非 JSON 序列化器或不需要缩进，直接写出原始内容
                    if (!dumpIndented || !(serializer is JsonEntitySerializer)) {
                        using (var fs = File.Create(dumpFilePath))
                            buffer.WriteTo(fs);
                    } else {
                        using (var sr = new NonClosingStreamReader(buffer, System.Text.Encoding.UTF8))
                        using (var jr = new JsonTextReader(sr)) {
                            try {
                                var token = JToken.Load(jr);
                                var pretty = token.ToString(Formatting.Indented);
                                using (var tw = new StreamWriter(dumpFilePath, false, System.Text.Encoding.UTF8))
                                    tw.Write(pretty);
                            } catch {
                                // 非 JSON 或解析失败时，回退为原始内容
                                buffer.Position = 0;
                                using (var fs = File.Create(dumpFilePath))
                                    buffer.WriteTo(fs);
                            }
                        }
                    }
                }
            }
            finally {
                if (systems != null) systems.ActivateReactiveSystems();
            }
        }

        // Convenience overload without systems parameter.
        public static void Save(
            IEntitySerializer serializer,
            IEnumerable<IContext> contexts,
            Stream output,
            bool dumpJson,
            string dumpFilePath = null,
            bool dumpIndented = true
        ) {
            SaveWithSystems(serializer, contexts, null, output, dumpJson, dumpFilePath, dumpIndented);
        }

        static void TryDumpJson(Stream stream, TextWriter dumpTo) {
            if (stream == null || !stream.CanSeek) return;
            var pos = stream.Position;
            try {
                stream.Position = 0;
                using (var sr = new NonClosingStreamReader(stream, System.Text.Encoding.UTF8))
                using (var jr = new JsonTextReader(sr)) {
                    var token = JToken.Load(jr);
                    var pretty = token.ToString(Formatting.Indented);
                    if (dumpTo != null) {
                        dumpTo.WriteLine(pretty);
                    } else if (DumpToDiskByDefault) {
                        try {
                            var dumpRoot = DefaultDumpDirectory;
                            var dumpDir = System.IO.Path.Combine(dumpRoot, "dumps");
                            System.IO.Directory.CreateDirectory(dumpDir);
                            var ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                            var name = "dump-" + ts + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json";
                            var path = System.IO.Path.Combine(dumpDir, name);
                            using (var tw = new StreamWriter(path, false, System.Text.Encoding.UTF8))
                                tw.Write(pretty);
                            Console.WriteLine(path);
                        } catch { Console.WriteLine(pretty); }
                    } else {
                        Console.WriteLine(pretty);
                    }
                }
            } catch { /* ignore dump failures */ }
            finally { stream.Position = pos; }
        }
    }
}
