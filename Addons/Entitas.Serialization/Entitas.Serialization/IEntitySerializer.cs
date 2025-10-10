using System.Collections.Generic;
using System.IO;

namespace Entitas.Serialization {

    // 抽象实体序列化器接口，允许使用者提供自定义实现并在 SerializationRunner 中传入。
    public interface IEntitySerializer {
        void Save(IEnumerable<IContext> contexts, Stream output);
        void Load(IEnumerable<IContext> contexts, Stream input);
    }
}

