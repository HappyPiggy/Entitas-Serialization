using System;
using System.Collections.Generic;

namespace Entitas.Serialization
{
    /// 在加载过程中传递的上下文对象。
    /// 目前仅作为占位符，后续可扩展迁移器、类型缓存、日志等。
    public sealed class DeserializationContext
    {
        // id -> entity 的映射在两阶段加载过程中使用
        public readonly Dictionary<(string context, string id), Entitas.Entity> IdToEntity = new Dictionary<(string, string), Entitas.Entity>();

        public Entitas.Entity Resolve(string contextName, string id)
        {
            IdToEntity.TryGetValue((contextName, id), out var e);
            return e;
        }
    }
}

