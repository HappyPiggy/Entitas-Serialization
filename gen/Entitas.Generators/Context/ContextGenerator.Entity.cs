using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using static Entitas.Generators.Templates;

namespace Entitas.Generators
{
    partial class ContextGenerator
    {
        static void Entity(SourceProductionContext spc, ContextDeclaration context, AnalyzerConfigOptionsProvider optionsProvider)
        {
            if (!EntitasAnalyzerConfigOptions.ContextEntity(optionsProvider, context.SyntaxTree))
                return;

            spc.AddSource(ContextAwarePath(context, "Entity"),
                GeneratedFileHeader(GeneratorSource(nameof(Entity))) +
                NamespaceDeclaration(context.FullContextPrefix,
                    """
                    public sealed partial class Entity : global::Entitas.Entity
                    {
                        // 开发者可在同名 partial 文件中实现以下可选钩子，
                        // 以覆盖默认的反射序列化或在反序列化完成后执行自定义逻辑。
                        // 为避免对运行时代码增加额外依赖，这些钩子使用 object 参数；
                        // 实现时可在你方工程中将其强制转换为具体类型（例如自定义的 SerializationContext / Utf8JsonWriter / JsonElement）。

                        // 若实现该 partial 方法，请在实现内部完成实体级序列化并将 handled 设为 true；
                        // 未实现时，handled 保持为 false，外部序列化器将回退到默认的“反射 + JSON”。
                        partial void OnTryCustomSerialize(object context, object writer, ref bool handled);

                        // 若实现该 partial 方法，请在实现内部完成实体级反序列化并将 handled 设为 true；
                        // 未实现时，handled 保持为 false，外部反序列化器将回退到默认的“反射 + JSON”。
                        partial void OnTryCustomDeserialize(object context, object json, ref bool handled);

                        // 该 partial 在实体所有组件恢复完成后调用；可用于恢复链接、重建临时变量等。
                        partial void OnAfterEntityDeserializedCore(object context);

                        // 以下为对外可见的包装方法；外部序列化器仅调用这些方法。
                        public bool TryCustomSerialize(object context, object writer)
                        {
                            bool handled = false;
                            OnTryCustomSerialize(context, writer, ref handled);
                            return handled;
                        }

                        public bool TryCustomDeserialize(object context, object json)
                        {
                            bool handled = false;
                            OnTryCustomDeserialize(context, json, ref handled);
                            return handled;
                        }

                        public void OnAfterEntityDeserialized(object context)
                        {
                            OnAfterEntityDeserializedCore(context);
                        }
                    }

                    """));
        }
    }
}
