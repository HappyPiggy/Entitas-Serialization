using System.IO;

namespace Entitas.Serialization {

    // 二进制实体适配器：可完全接管实体组件块的序列化/反序列化，并在加载后执行钩子。
    public interface IBinaryEntitySerializationAdapter {
        // 写：实现者负责写入完整的组件块（包含组件数量、每个组件条目）
        bool TrySerialize(Entity entity, SerializationContext sctx, BinaryWriter writer);
        // 读：已知该实体的组件数量由调用方预先读出并传递 reader；
        // 这里的约定更宽松：适配器可直接从 reader 中读取并构建该实体的组件。
        bool TryDeserialize(Entity entity, DeserializationContext dctx, BinaryReader reader, IContext ctx);
        void AfterDeserialized(Entity entity, DeserializationContext dctx);
    }
}

