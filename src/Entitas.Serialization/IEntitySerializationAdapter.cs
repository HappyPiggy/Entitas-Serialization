using System.Text.Json;

namespace Entitas.Serialization
{
    /// Adapter that can fully take over serialization and deserialization for a class of entities.
    public interface IEntitySerializationAdapter
    {
        // Write a full entity object: { pid, class, components: [] }
        // Return true if handled; false to fall back to default reflective path.
        bool TrySerialize(Entitas.Entity entity, SerializationContext sctx, Utf8JsonWriter writer);

        // Read from entityJson to populate components into entity.
        // Return true if handled; false to fall back to default reflective path.
        bool TryDeserialize(Entitas.Entity entity, DeserializationContext dctx, JsonElement entityJson);

        // Optional: invoked after entity is fully restored (either by adapter or default path).
        void AfterDeserialized(Entitas.Entity entity, DeserializationContext dctx);
    }
}

