using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Entitas.Serialization {

    /// Adapter that can fully take over serialization and deserialization
    /// for a class of entities (JSON.NET variant for net35 backport).
    public interface IEntitySerializationAdapter {
        // Write a full entity object to the provided writer.
        // Return true if handled; false to fall back to default reflective path.
        bool TrySerialize(Entity entity, SerializationContext sctx, JsonWriter writer);

        // Read from entityJson to populate components into entity.
        // Return true if handled; false to fall back to default reflective path.
        bool TryDeserialize(Entity entity, DeserializationContext dctx, JToken entityJson);

        // Optional: invoked after entity is fully restored (either by adapter or default path).
        void AfterDeserialized(Entity entity, DeserializationContext dctx);
    }
}
