using System.Collections.Generic;

namespace Entitas.Serialization {

    /// Adapter that can fully take over serialization and deserialization
    /// for a class of entities. This backport uses Dictionary<string, object>
    /// as the JSON representation to avoid dependency on a specific JSON DOM.
    public interface IEntitySerializationAdapter {
        // Write a full entity object: { pid, class, components: [] }
        // Return true if handled; false to fall back to default reflective path.
        bool TrySerialize(Entity entity, SerializationContext sctx, Dictionary<string, object> entityJson);

        // Read from entityJson to populate components into entity.
        // Return true if handled; false to fall back to default reflective path.
        bool TryDeserialize(Entity entity, DeserializationContext dctx, Dictionary<string, object> entityJson);

        // Optional: invoked after entity is fully restored (either by adapter or default path).
        void AfterDeserialized(Entity entity, DeserializationContext dctx);
    }
}

