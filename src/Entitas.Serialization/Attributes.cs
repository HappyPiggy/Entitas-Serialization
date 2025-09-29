using System;

namespace Entitas.Serialization
{
    /// 标注在字段或属性上以跳过序列化。
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class DontSerializeAttribute : Attribute { }
}

