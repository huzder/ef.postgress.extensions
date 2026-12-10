using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EF.PostgresExtensions.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class NpgsqlRegistrationGenerator : IIncrementalGenerator
{
    private const string ProviderType = "Microsoft.EntityFrameworkCore.NpgsqlDbContextOptionsBuilderExtensions";
    private const string GeneratedNamespace = "EF.PostgresExtensions.Generated";
    private static readonly SymbolDisplayFormat TypeFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var enabled = context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
            !options.GlobalOptions.TryGetValue("build_property.EFPostgresExtensionsAutoRegistration", out var value)
            || !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase));

        var calls = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InvocationExpressionSyntax invocation && IsCandidate(invocation),
            static (ctx, ct) => BuildInterceptor(ctx, ct))
            .Where(static call => call is not null)
            .Collect();

        context.RegisterSourceOutput(calls.Combine(enabled), static (output, input) =>
        {
            if (!input.Right || input.Left.IsDefaultOrEmpty)
                return;
            Emit(output, input.Left);
        });
    }

    private static bool IsCandidate(InvocationExpressionSyntax invocation)
    {
        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            SimpleNameSyntax simple => simple,
            _ => null
        };
        return name?.Identifier.ValueText == "UseNpgsql";
    }

#pragma warning disable RSEXPERIMENTAL002
    private static string? BuildInterceptor(GeneratorSyntaxContext context, CancellationToken ct)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        if (context.SemanticModel.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method)
            return null;

        var original = (method.ReducedFrom ?? method).OriginalDefinition;
        if (original.ContainingType.ToDisplayString() != ProviderType
            || original.ContainingAssembly.Name != "Npgsql.EntityFrameworkCore.PostgreSQL"
            || !original.IsExtensionMethod || original.Arity > 1
            || original.Parameters.Any(p => p.RefKind != RefKind.None))
            return null;

        // A delegate conversion is not an invocation and expression-tree calls cannot
        // be rewritten as ordinary call sites. Leave those to explicit registration.
        for (var node = invocation.Parent; node is not null; node = node.Parent)
        {
            if (node is AnonymousFunctionExpressionSyntax lambda &&
                context.SemanticModel.GetTypeInfo(lambda, ct).ConvertedType is INamedTypeSymbol type &&
                type.OriginalDefinition.ToDisplayString() == "System.Linq.Expressions.Expression<TDelegate>")
                return null;
        }

        var location = context.SemanticModel.GetInterceptableLocation(invocation, ct);
        if (location is null)
            return null;

        var generic = original.Arity == 1 ? "<" + original.TypeParameters[0].Name + ">" : "";
        var constraint = original.Arity == 1
            ? " where " + original.TypeParameters[0].Name + " : global::Microsoft.EntityFrameworkCore.DbContext"
            : "";
        var parameters = string.Join(", ", original.Parameters.Select((p, i) =>
            (i == 0 && method.ReducedFrom is not null ? "this " : "") +
            p.Type.ToDisplayString(TypeFormat) + " p" + i));
        var arguments = string.Join(", ", original.Parameters.Select((_, i) => "p" + i));

        return location.GetInterceptsLocationAttributeSyntax() + "\n" +
            "        internal static " + original.ReturnType.ToDisplayString(TypeFormat) +
            " __METHOD__" + generic + "(" + parameters + ")" + constraint + "\n" +
            "        {\n" +
            "            var result = global::" + ProviderType + ".UseNpgsql" + generic + "(" + arguments + ");\n" +
            "            global::ef.postgress.extensions.PostgresExtensionsOptions.UsePostgresExtensions(result);\n" +
            "            return result;\n" +
            "        }\n";
    }
#pragma warning restore RSEXPERIMENTAL002

    private static void Emit(SourceProductionContext context, ImmutableArray<string?> calls)
    {
        var source = new StringBuilder(@"// <auto-generated/>
#nullable enable
namespace System.Runtime.CompilerServices
{
    [global::System.AttributeUsage(global::System.AttributeTargets.Method, AllowMultiple = true)]
    file sealed class InterceptsLocationAttribute : global::System.Attribute
    {
        public InterceptsLocationAttribute(int version, string data) { }
    }
}
namespace " + GeneratedNamespace + @"
{
    file static class RegistrationInterceptors
    {
");
        for (var i = 0; i < calls.Length; i++)
            source.Append(calls[i]!.Replace("__METHOD__", "Intercept" + i));
        source.AppendLine("    }").AppendLine("}");
        context.AddSource("PostgresRegistrationInterceptors.g.cs", source.ToString());
    }
}
