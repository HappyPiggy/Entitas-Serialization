using System;
using System.Collections.Generic;

namespace Entitas.Serialization {

    /// Context data for save process: tracks entity -> (contextName, id).
    public sealed class SerializationContext {
        public readonly Dictionary<Entity, Tuple<string, string>> EntityMeta = new Dictionary<Entity, Tuple<string, string>>(EntityEqualityComparer<Entity>.comparer);

        public void EnsureRegistered(string contextName, Entity entity) {
            if (EntityMeta.ContainsKey(entity)) return;

            // Prefer existing persistent id on entity
            string id = null;
            try {
                var components = entity.GetComponents();
                for (int i = 0; i < components.Length; i++) {
                    var comp = components[i];
                    if (comp == null) continue;
                    var pid = tryGetPersistentId(comp);
                    if (!string.IsNullOrEmpty(pid)) { id = pid; break; }
                }
            } catch { /* ignore */ }

            if (id == null) id = Guid.NewGuid().ToString("N");
            EntityMeta[entity] = Tuple.Create(contextName, id);
        }

        public string GetId(Entity entity) {
            Tuple<string, string> meta;
            if (!EntityMeta.TryGetValue(entity, out meta)) return Guid.NewGuid().ToString("N");
            return meta.Item2;
        }

        public string GetContext(Entity entity) {
            Tuple<string, string> meta;
            return EntityMeta.TryGetValue(entity, out meta) ? meta.Item1 : string.Empty;
        }

        static string tryGetPersistentId(object comp) {
            var pidComp = comp as IPersistentIdComponent;
            if (pidComp != null) return pidComp.Id;

            var t = comp.GetType();
            var m = t.GetMember("Id", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
            if (m != null && m.Length > 0) {
                var mi = m[0];
                var fi = mi as System.Reflection.FieldInfo;
                if (fi != null && fi.FieldType == typeof(string)) return (string)fi.GetValue(comp);
                var pi = mi as System.Reflection.PropertyInfo;
                if (pi != null && pi.CanRead && pi.PropertyType == typeof(string)) return (string)pi.GetValue(comp, null);
            }
            m = t.GetMember("Value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
            if (m != null && m.Length > 0) {
                var mi = m[0];
                var fi = mi as System.Reflection.FieldInfo;
                if (fi != null && fi.FieldType == typeof(string)) return (string)fi.GetValue(comp);
                var pi = mi as System.Reflection.PropertyInfo;
                if (pi != null && pi.CanRead && pi.PropertyType == typeof(string)) return (string)pi.GetValue(comp, null);
            }
            return null;
        }
    }
}

