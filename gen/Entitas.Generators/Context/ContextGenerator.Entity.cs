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
                    // Generated typed entity marker. Extend via partial class if needed.
                    public sealed partial class Entity : global::Entitas.Entity
                    {
                    }

                    """));
        }
    }
}
