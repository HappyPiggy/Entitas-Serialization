# Entitas.Serialization

面向 Entitas 的通用 JSON 序列化与反序列化库。用于把一个或多个 `IContext` 的实体快照保存为 JSON，并在之后恢复到同结构的上下文中。默认使用反射 + System.Text.Json，支持可插拔的“适配器”定制路径与源码生成器加速路径（fast‑path）。

## 核心能力

- 保存 / 读取多个上下文：`JsonEntitySerializer.Save/Load`；可通过 `SerializationRunner.SaveWithSystems/LoadWithSystems` 在暂停指定 `Systems` 的情况下进行（避免运行中系统干扰）。
- 组件序列化策略：
  - 反射默认路径：把组件的公共字段 / 属性写入 `data`；
  - 生成器快路径：通过 `GeneratedSerializationRegistry` 注册的强类型读写器绕过反射；
  - 适配器定制路径：实现 `IEntitySerializationAdapter` 可完全接管某类实体的写入与读取；
  - 过滤：`[DontSerializeComponent]` 跳过整类组件；`[DontSerialize]` 跳过组件中的具体字段 / 属性。
- 实体引用：组件中若含 `Entitas.Entity` 或其集合，会写为引用令牌并在读取时回填目标实体。
- 唯一组件：与生成器配合使用时，`Unique` 组件在读回后仍保持唯一约束。
- 上下文状态：写入 `creationIndex` 并在加载完后恢复，以保持后续新建实体的 ID 连续性；同时支持“上下文变量”（见下）。

## 快速上手

```csharp
// 创建序列化器
var serializer = new JsonEntitySerializer
{
    // 打开后：保存时自动为实体写回持久 ID 组件（实现 IPersistentIdComponent）
    WriteBackPersistentIdOnSave = true,
    // 可选：提供适配器选择器（按实体或 JSON 选择接管写读的适配器）
    AdapterProvider = myProvider
};

// 保存（可选暂停 systems；可选额外 dump 出可读性更好的 JSON 文本）
using var save = File.Create("save.bin");
SerializationRunner.SaveWithSystems(
    serializer,
    contexts: new[] { (Entitas.IContext)gameContext },
    systems: gameSystems,
    output: save,
    dumpJson: true,
    dumpFilePath: "save.pretty.json",
    dumpIndented: true);

// 读取（会先清空目标上下文；可通过 serializer.ClearContextsOnLoad 控制）
using var load = File.OpenRead("save.bin");
SerializationRunner.LoadWithSystems(
    serializer,
    contexts: new[] { (Entitas.IContext)gameContext },
    systems: gameSystems,
    input: load);
```

## 实体类别（ClassKey）与适配器（Adapter）

- 使用 `context.CreateEntity("Enemy")` 为实体打上 `ClassKey`；保存时会写入实体的 `class` 字段，可用于选择适配器或做保存过滤。
- 通过 `IEntitySerializationAdapter` 可完全接管某类实体的写入/读取，并在 `AfterDeserialized` 中做收尾（例如打标、补组件）。
- 通过 `IEntitySerializationAdapterProvider` 在保存（基于实体）或读取（基于 JSON）阶段为实体选出适配器。

极简示例（按 ClassKey 选择适配器）：

```csharp
sealed class EnemyAdapter : IEntitySerializationAdapter
{
    public bool TrySerialize(Entity e, SerializationContext sctx, Utf8JsonWriter w)
    {
        if (e.ClassKey != "Enemy") return false; // 不接管
        w.WriteStartObject();
        w.WriteString("pid", sctx.GetId(e));
        w.WriteString("class", e.ClassKey);
        w.WritePropertyName("components");
        w.WriteStartArray();
        // 复用默认路径写其余组件（也可自定义某些组件的 JSON 形状）
        JsonEntitySerializer.WriteComponentsReflective(e, sctx, w, c => c.GetType() != typeof(ViewPrefabComponent));
        w.WriteEndArray();
        w.WriteEndObject();
        return true;
    }

    public bool TryDeserialize(Entity e, DeserializationContext dctx, JsonElement json)
    {
        if (!json.TryGetProperty("class", out var v) || v.GetString() != "Enemy") return false;
        JsonEntitySerializer.PopulateComponentsReflective(e, dctx, json, typeFullName => typeFullName != typeof(ViewPrefabComponent).FullName);
        return true;
    }

    public void AfterDeserialized(Entity e, DeserializationContext dctx)
    {
        // 读回后做收尾（例如补一个标记组件）
    }
}

sealed class ClassKeyAdapterProvider : IEntitySerializationAdapterProvider
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, IEntitySerializationAdapter> _map = new();
    public ClassKeyAdapterProvider Register(string key, IEntitySerializationAdapter a) { _map[key] = a; return this; }
    public bool TryGetForEntity(Entity e, SerializationContext s, out IEntitySerializationAdapter a)
        => _map.TryGetValue(e.ClassKey ?? string.Empty, out a);
    public bool TryGetForJson(IContext c, JsonElement j, out IEntitySerializationAdapter a)
        => j.TryGetProperty("class", out var v) && _map.TryGetValue(v.GetString() ?? string.Empty, out a);
}
```

## 生成器快路径（可选）

为常用组件生成强类型读写器，避免反射开销，并内置对 `Entity` 引用、集合等结构的处理。

- 引用 `Entitas.Generators.Attributes`，在组件上标注 `[Context(typeof(YourContext))]`；
- 在某个 `static partial class ContextInitialization` 里声明 `[ContextInitialization]` 的 `partial` 方法；
- 编译时引入 `Entitas.Generators`（作为 Analyzer）；
- 程序启动时调用生成的方法（如 `ContextInitialization.InitializeYourContext()`）以注册到 `GeneratedSerializationRegistry`。

参考：`tests/Entitas.Generators.IntegrationTests` 与 `tests/Entitas.Serialization.Tests/GeneratedFastPathSerializationTests.cs`。

## 保存过滤与序列化过滤

- 保存实体过滤：
  - `JsonEntitySerializer.ClassKeyBlacklist`：按 `ClassKey` 黑名单跳过；
  - `JsonEntitySerializer.ClassKeyWhitelist`：白名单（非空时仅包含白名单）；
  - `JsonEntitySerializer.EntityFilter`：自定义谓词 `(ctx, entity, sctx) => bool`。
- 组件过滤：
  - `[DontSerializeComponent]` 跳过整类组件（保存不写、读取不回填）；
  - `[DontSerialize]` 跳过组件内的字段 / 属性（反射与生成器应保持一致语义）。

## 持久 ID（Persistent Id）

- 若上下文中存在实现了 `IPersistentIdComponent` 的组件类型，序列化器会：
  - 保存时写出实体 `pid`，并在打开 `WriteBackPersistentIdOnSave` 后自动添加 / 填充该组件；
  - 读取时若 JSON 未显式包含该组件，会为实体创建该组件并回填 `Id`；
- 未实现接口时，序列化器会尝试通过反射设置名为 `Id` 或 `Value` 的 `string` 字段 / 属性。

## JSON 数据格式

简化示例（SchemaVersion=2）：

```json
{
  "version": 2,
  "contexts": [
    {
      "name": "Game",
      "state": { "creationIndex": 123 },
      "vars": { /* 上下文自定义变量（仅序列化该具体类型上声明的 public 实例字段/属性）*/ },
      "entities": [
        {
          "pid": "a1b2c3...",
          "class": "Enemy", // 可选
          "components": [
            { "type": "MyGame.HealthComponent", "data": { "Hp": 100 } },
            { "type": "MyGame.TargetComponent", "data": { "Target": { "__entityRef": true, "context": "Game", "id": "a1b2c3..." } } }
          ]
        }
      ]
    }
  ]
}
```

注意：

- 实体引用写为对象令牌：`{ "__entityRef": true, "context": "...", "id": "..." }`，读取时根据 `(context,id)` 回填。
- `Dictionary<K,V>` 写为 `[{"k":...,"v":...}]` 的数组；
- `float/double` 的 `NaN/Infinity` 会按字符串保存并在读取时恢复；
- 未知组件或类型不匹配会被跳过（便于版本演进）。

## 上下文变量（Context Vars）

除 `creationIndex` 外，序列化器还会把上下文类型“自身声明的”（不含继承）public 实例字段/属性写入 `vars`，并在读取完成后回填。适合保存运行时配置、全局开关等简单值或其组合对象。

## 示例与测试

- 示例：`samples/SerializationDemo/`（演示按 `ClassKey` 选择适配器并自定义某组件 JSON 形状）。
- 单元测试：`tests/Entitas.Serialization.Tests/**`（过滤、适配器、生成器快路径、Unique 组件等覆盖）。

## 兼容性与依赖

- 依赖：`System.Text.Json 6.*`；
- Schema 版本：当前 `JsonEntitySerializer.SchemaVersion == 2`；
- 与 Unity 无直接耦合，可在纯 .NET 项目中使用；在 Unity 项目中也可按需集成（参见根目录 README 与 Unity 相关说明）。

