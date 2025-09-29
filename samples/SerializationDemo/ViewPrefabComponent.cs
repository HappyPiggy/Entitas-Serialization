using Entitas;
using Entitas.Generators.Attributes; // optional: only needed if you want codegen to produce typed APIs

namespace Samples.SerializationDemo.Components
{
    // Example component used to demonstrate custom (de)serialization for a prefab reference.
    // In a real project you likely add [Context(typeof(GameContext))] so the generator
    // produces typed APIs like HasViewPrefab()/ReplaceViewPrefab().
    [Context(typeof(GameContext))] // remove if you don't run codegen in your sample
    public sealed class ViewPrefabComponent : IComponent
    {
        public string Id; // prefab identifier (address/guid/path)
    }
}

