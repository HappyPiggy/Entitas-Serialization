using Newtonsoft.Json.Linq;

namespace Entitas.Serialization {

    /// Provider that selects an adapter for an entity either by inspecting
    /// the instance (during save) or the entity JSON (during load).
    public interface IEntitySerializationAdapterProvider {
        bool TryGetForEntity(Entity entity, SerializationContext sctx, out IEntitySerializationAdapter adapter);
        bool TryGetForJson(IContext ctx, JToken entityJson, out IEntitySerializationAdapter adapter);
    }
}
