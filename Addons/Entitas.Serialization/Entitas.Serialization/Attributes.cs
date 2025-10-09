using System;

namespace Entitas.Serialization {

    /// Mark a field or property to skip serialization.
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class DontSerializeAttribute : Attribute { }

    /// Mark a component type to skip serialization and deserialization globally.
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class DontSerializeComponentAttribute : Attribute { }
}

