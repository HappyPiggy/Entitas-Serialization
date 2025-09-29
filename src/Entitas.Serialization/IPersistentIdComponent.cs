namespace Entitas.Serialization
{
    /// 标记组件为“持久ID组件”，序列化器将优先使用并在加载时自动回填。
    /// 你的 PersistentId 组件可实现该接口以获得更佳的类型安全；
    /// 若未实现该接口，序列化器亦会尝试通过反射设置名为 Id 或 Value 的 string 属性/字段。
    public interface IPersistentIdComponent : Entitas.IComponent
    {
        string Id { get; set; }
    }
}

