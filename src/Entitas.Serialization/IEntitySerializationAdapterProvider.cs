using System.Text.Json;

namespace Entitas.Serialization
{
    /// Provider that selects an adapter for an entity either by inspecting
    /// the instance (during save) or the entity JSON (during load).
    public interface IEntitySerializationAdapterProvider
    {
        bool TryGetForEntity(Entitas.Entity entity, SerializationContext sctx, out IEntitySerializationAdapter adapter);
        bool TryGetForJson(Entitas.IContext ctx, JsonElement entityJson, out IEntitySerializationAdapter adapter);
    }
}

