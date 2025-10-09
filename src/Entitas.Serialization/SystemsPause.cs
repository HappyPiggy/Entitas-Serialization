using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Entitas.Serialization
{
    /// 简易的 Systems 暂停器：构造时 Deactivate 所有 ReactiveSystems，Dispose 时恢复。
    public sealed class SystemsPauseGuard : IDisposable
    {
        readonly Entitas.Systems _systems;
        readonly bool _active;

        public SystemsPauseGuard(Entitas.Systems systems, bool deactivateImmediately = true)
        {
            _systems = systems;
            _active = deactivateImmediately && systems != null;
            if (_active)
                _systems.DeactivateReactiveSystems();
        }

        public void Dispose()
        {
            if (_active)
                _systems.ActivateReactiveSystems();
        }
    }

    public static class SerializationRunner
    {
        /// 在暂停指定 Systems 的情况下保存。
        public static void SaveWithSystems(JsonEntitySerializer serializer, System.Collections.Generic.IEnumerable<Entitas.IContext> contexts, Entitas.Systems systems, System.IO.Stream output)
        {
            using (new SystemsPauseGuard(systems))
                serializer.Save(contexts, output);
        }

        /// 在暂停指定 Systems 的情况下加载。
        public static void LoadWithSystems(JsonEntitySerializer serializer, System.Collections.Generic.IEnumerable<Entitas.IContext> contexts, Entitas.Systems systems, System.IO.Stream input)
        {
            using (new SystemsPauseGuard(systems))
                serializer.Load(contexts, input);
        }

        /// 在暂停 Systems 的情况下保存；可选将序列化结果 dump 成 JSON 文件。
        /// dumpIndented=true 时会对 dump 文件进行缩进美化；否则按原始字节输出。
        public static void SaveWithSystems(JsonEntitySerializer serializer,
            IEnumerable<Entitas.IContext> contexts,
            Entitas.Systems systems,
            Stream output,
            bool dumpJson,
            string dumpFilePath = null,
            bool dumpIndented = true)
        {
            using var _ = new SystemsPauseGuard(systems);

            using var buffer = new MemoryStream();
            serializer.Save(contexts, buffer);

            // 写回调用方输出
            buffer.Position = 0;
            buffer.CopyTo(output);
            try { output.Flush(); } catch { /* ignore */ }

            if (!dumpJson)
                return;

            // 使用唯一文件名，避免并发测试或多次调用时文件占用冲突
            dumpFilePath ??= Path.Combine(Environment.CurrentDirectory, $"entitas_dump_{Guid.NewGuid():N}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(dumpFilePath) ?? Environment.CurrentDirectory);

            buffer.Position = 0;
            if (!dumpIndented)
            {
                using var fs = File.Create(dumpFilePath);
                buffer.CopyTo(fs);
                fs.Flush();
            }
            else
            {
                using var doc = JsonDocument.Parse(buffer);
                using var fs = File.Create(dumpFilePath);
                using var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true });
                doc.WriteTo(writer);
                writer.Flush();
            }
        }

        /// 不传 Systems 的便捷重载。
        public static void Save(JsonEntitySerializer serializer,
            IEnumerable<Entitas.IContext> contexts,
            Stream output,
            bool dumpJson,
            string dumpFilePath = null,
            bool dumpIndented = true)
        {
            SaveWithSystems(serializer, contexts, systems: null, output, dumpJson, dumpFilePath, dumpIndented);
        }
    }
}
