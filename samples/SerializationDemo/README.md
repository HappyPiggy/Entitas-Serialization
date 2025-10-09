# Serialization Demo (Adapter/Provider + custom component)

This sample now demonstrates:
- Defining a `ViewPrefabComponent` that holds a prefab identifier.
- Using an external Adapter (via `IEntitySerializationAdapter`) to customize JSON for that component while reusing the default reflective path for others.
- Selecting the Adapter by a per-entity class key written to the entity JSON (`class`) and stamped at creation time via `CreateEntity(classKey)`.

Notes:
- The previous typed-entity hooks have been removed. See the new adapter/provider usage in code instead.
