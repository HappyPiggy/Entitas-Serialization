namespace Entitas.Serialization {

    // 适配器提供者：按实体或按实体头（classKey）选择二进制适配器
    public interface IBinaryEntitySerializationAdapterProvider {
        bool TryGetForEntity(Entity entity, SerializationContext sctx, out IBinaryEntitySerializationAdapter adapter);
        bool TryGetForEntityHeader(IContext ctx, string classKey, out IBinaryEntitySerializationAdapter adapter);
    }
}

