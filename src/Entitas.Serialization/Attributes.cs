using System;

namespace Entitas.Serialization
{
    /// 标注在字段或属性上以跳过序列化。
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class DontSerializeAttribute : Attribute { }

    /// 标注在组件类型上以全局跳过该组件的序列化与回填。
    /// 注意：这不会阻止运行时向实体添加该组件，只是在保存时不写出、
    /// 读取旧数据时也不会回填该组件。
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class DontSerializeComponentAttribute : Attribute { }
}
