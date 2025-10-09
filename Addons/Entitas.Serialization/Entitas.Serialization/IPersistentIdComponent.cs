namespace Entitas.Serialization {

    /// Marks a component as the persistent id carrier for an entity.
    /// The serializer will prefer this component and auto-fill it during load.
    public interface IPersistentIdComponent : IComponent {
        string Id { get; set; }
    }
}

