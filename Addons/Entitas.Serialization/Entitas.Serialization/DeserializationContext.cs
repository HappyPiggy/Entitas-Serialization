using System;
using System.Collections.Generic;

namespace Entitas.Serialization {

    /// Context data for load process.
    public sealed class DeserializationContext {
        // (context, id) -> entity
        public readonly Dictionary<string, Dictionary<string, Entity>> IdToEntity = new Dictionary<string, Dictionary<string, Entity>>();

        public void Register(string contextName, string id, Entity entity) {
            Dictionary<string, Entity> map;
            if (!IdToEntity.TryGetValue(contextName, out map)) {
                map = new Dictionary<string, Entity>();
                IdToEntity[contextName] = map;
            }
            map[id] = entity;
        }

        public Entity Resolve(string contextName, string id) {
            Dictionary<string, Entity> map;
            if (IdToEntity.TryGetValue(contextName, out map)) {
                Entity e;
                if (map.TryGetValue(id, out e)) return e;
            }
            return null;
        }
    }
}

