using System;
using System.Collections.Generic;

namespace Entitas.Serialization
{
    /// 在保存过程中传递的上下文对象。
    /// 维护实体与其 (contextName, pid) 的映射，以便处理实体引用令牌。
    public sealed class SerializationContext
    {
        public readonly Dictionary<Entitas.Entity, (string context, string id)> EntityMeta = new Dictionary<Entitas.Entity, (string, string)>(Entitas.EntityEqualityComparer<Entitas.Entity>.Comparer);

        public void EnsureRegistered(string contextName, Entitas.Entity entity)
        {
            if (EntityMeta.ContainsKey(entity))
                return;

            // 优先从实体现有组件中读取持久ID（实现了 IPersistentIdComponent 的组件）
            string id = null;
            try
            {
                var components = entity.GetComponents();
                for (var i = 0; i < components.Length; i++)
                {
                    var comp = components[i];
                    if (comp == null) continue;
                    if (comp is IPersistentIdComponent pidComp)
                    {
                        id = pidComp.Id;
                        if (!string.IsNullOrEmpty(id)) break;
                    }
                }
            }
            catch
            {
                // ignore
            }

            id ??= Guid.NewGuid().ToString("N");
            EntityMeta[entity] = (contextName, id);
        }

        public string GetId(Entitas.Entity entity)
        {
            if (!EntityMeta.TryGetValue(entity, out var meta))
                meta = ("", Guid.NewGuid().ToString("N"));
            return meta.id;
        }

        public string GetContext(Entitas.Entity entity)
        {
            if (!EntityMeta.TryGetValue(entity, out var meta))
                return string.Empty;
            return meta.context;
        }
    }
}
