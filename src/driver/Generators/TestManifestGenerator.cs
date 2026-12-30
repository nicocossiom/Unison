using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Unison.Driver.Generators;

/// <summary>
/// Writes the project's tests as JSON into an <c>AssemblyMetadata</c> attribute named <c>Unison.Tests</c>:
/// what servers and the Studio list without running anything. Each declared test (<c>[UnisonTest]</c>) carries its
/// method's source, with the file (relative to the project's folder) and line it starts on.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class TestManifestGenerator : IIncrementalGenerator
{
    /// <summary>The metadata key the manifest is written under.</summary>
    public const string MetadataKey = "Unison.Tests";

    /// <summary>
    /// The metadata key the project's folder is written under, which the manifest's files are relative to: test
    /// explorers open a test's source from it.
    /// </summary>
    public const string ProjectFolderKey = "Unison.ProjectFolder";

    private const string Driver = "Unison.Driver.";

    private static readonly DiagnosticDescriptor WrongShape = new(
        "Unison001",
        "A Unison test has the wrong shape",
        "{0} must return a Task and take a UnisonTestContext, an AutomationSession, or nothing, then the arguments of its cases",
        "Unison",
        DiagnosticSeverity.Error,
        true
    );

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<Entry> entries = context
            .SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is MethodDeclarationSyntax { AttributeLists.Count: > 0 },
                static (syntax, cancellation) =>
                    syntax.SemanticModel.GetDeclaredSymbol(syntax.Node, cancellation) is IMethodSymbol method
                        ? Describe(method, syntax.Node)
                        : null
            )
            .SelectMany(static (entries, _) => entries ?? ImmutableArray<Entry>.Empty);
        IncrementalValueProvider<string?> folder = context.AnalyzerConfigOptionsProvider.Select(
            static (options, _) => options.GlobalOptions.TryGetValue("build_property.ProjectDir", out string? given) ? given : null
        );
        context.RegisterSourceOutput(entries.Collect().Combine(folder), static (output, all) => Write(output, all.Left, all.Right));
    }

    /// <summary>
    /// One test as JSON without its closing brace, with what is needed to order and check it, and its
    /// method's source, file and line.
    /// </summary>
    private sealed record Entry(string Id, string Json, string? Problem, Location? Where, string? Code, string? Path, int Line);

    private static ImmutableArray<Entry>? Describe(IMethodSymbol method, SyntaxNode syntax)
    {
        ImmutableArray<AttributeData> attributes = method.GetAttributes();
        AttributeData? declared = attributes.FirstOrDefault(each => Is(each, Driver + "UnisonTestAttribute"));
        if (declared is null)
            return null;

        string id = $"{TypeName(method.ContainingType)}.{method.Name}";
        string name = method.Name;
        if (declared.ConstructorArguments.FirstOrDefault().Value is string given)
            name = given;
        string? description = Named(declared, "Description") as string;
        string? scenario = Named(declared, "Scenario") as string;
        List<string> tags = [.. Strings(declared, "Tags")];

        List<AttributeData> actors = [.. attributes.Where(each => Is(each, Driver + "ActorAttribute"))];
        for (INamedTypeSymbol? type = method.ContainingType; type is not null; type = type.BaseType)
        {
            foreach (AttributeData inherited in type.GetAttributes().Where(each => Is(each, Driver + "ActorAttribute")))
            {
                if (actors.All(actor => !string.Equals(GivenName(actor), GivenName(inherited), StringComparison.OrdinalIgnoreCase)))
                    actors.Add(inherited);
            }
        }

        List<AttributeData> parameters = [.. attributes.Where(each => Is(each, Driver + "UnisonParameterAttribute"))];
        for (INamedTypeSymbol? type = method.ContainingType; type is not null; type = type.BaseType)
        {
            foreach (AttributeData inherited in type.GetAttributes().Where(each => Is(each, Driver + "UnisonParameterAttribute")))
            {
                if (parameters.All(each => !string.Equals(GivenName(each), GivenName(inherited), StringComparison.OrdinalIgnoreCase)))
                    parameters.Add(inherited);
            }
        }

        StringBuilder json = new();
        json.Append("{\"id\":").Append(Quote(id)).Append(",\"name\":").Append(Quote(name));
        if (description is not null)
            json.Append(",\"description\":").Append(Quote(description));
        if (scenario is not null)
            json.Append(",\"scenario\":").Append(Quote(scenario));
        if (tags.Count > 0)
            json.Append(",\"tags\":[").Append(string.Join(",", tags.Select(Quote))).Append(']');
        if (Named(declared, "Skip") is string skip)
            json.Append(",\"skip\":").Append(Quote(skip));
        if (Named(declared, "Explicit") is true)
            json.Append(",\"explicit\":true");
        if (Named(declared, "Retries") is int retries and > 0)
            json.Append(",\"retries\":").Append(retries);
        if (Named(declared, "TimeoutSeconds") is int timeout and > 0)
            json.Append(",\"timeoutSeconds\":").Append(timeout);
        if (actors.Count > 0)
        {
            json.Append(",\"actors\":[");
            json.Append(
                string.Join(
                    ",",
                    actors.Select(actor =>
                    {
                        StringBuilder one = new();
                        one.Append("{\"name\":").Append(Quote(GivenName(actor)));
                        int count = Named(actor, "Count") is int n ? Math.Max(1, n) : 1;
                        one.Append(",\"count\":").Append(count);
                        one.Append(",\"placement\":").Append(Quote(Placement(Named(actor, "Placement"))));
                        if (Named(actor, "Os") is string os)
                            one.Append(",\"os\":").Append(Quote(os));
                        List<string> apps = [.. Strings(actor, "Apps")];
                        if (apps.Count > 0)
                            one.Append(",\"apps\":[").Append(string.Join(",", apps.Select(Quote))).Append(']');
                        if (Named(actor, "Elevated") is true)
                            one.Append(",\"elevated\":true");
                        if (Named(actor, "OwnComputer") is true)
                            one.Append(",\"ownComputer\":true");
                        return one.Append('}').ToString();
                    })
                )
            );
            json.Append(']');
        }
        if (parameters.Count > 0)
        {
            json.Append(",\"parameters\":[");
            json.Append(
                string.Join(
                    ",",
                    parameters.Select(parameter =>
                    {
                        StringBuilder one = new();
                        one.Append("{\"name\":").Append(Quote(GivenName(parameter)));
                        string fallback =
                            parameter.ConstructorArguments.Length > 1 && parameter.ConstructorArguments[1].Value is string given
                                ? given
                                : "";
                        one.Append(",\"default\":").Append(Quote(fallback));
                        List<string> choices = [.. Strings(parameter, "Choices")];
                        if (choices.Count > 0)
                            one.Append(",\"choices\":[").Append(string.Join(",", choices.Select(Quote))).Append(']');
                        if (Named(parameter, "Description") is string about)
                            one.Append(",\"description\":").Append(Quote(about));
                        return one.Append('}').ToString();
                    })
                )
            );
            json.Append(']');
        }
        List<AttributeData> cases = [.. attributes.Where(each => Is(each, Driver + "UnisonCaseAttribute"))];
        List<ImmutableArray<TypedConstant>> arguments = [.. cases.Select(CaseArguments)];
        int contextual =
            method.Parameters.Length > 0
            && method.Parameters[0].Type.ToDisplayString() is Driver + "UnisonTestContext" or Driver + "AutomationSession"
                ? 1
                : 0;
        bool returnsTask = method.ReturnType.ToDisplayString() is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask";
        int taken = method.Parameters.Length - contextual;
        bool takes = cases.Count == 0 ? taken == 0 : arguments.All(each => each.Length == taken);
        string? problem = !returnsTask || !takes || method.IsGenericMethod ? method.Name : null;
        (string code, int line) = SourceOf(syntax);
        Location? where = problem is null ? null : method.Locations.FirstOrDefault();
        string described = json.ToString();
        if (cases.Count == 0)
            return ImmutableArray.Create(new Entry(id, described, problem, where, code, syntax.SyntaxTree.FilePath, line));
        ImmutableArray<Entry>.Builder entries = ImmutableArray.CreateBuilder<Entry>();
        for (int i = 0; i < cases.Count; i++)
        {
            string text = string.Join(", ", arguments[i].Select(Literal));
            string caseName = Named(cases[i], "Name") as string ?? $"{name} ({text})";
            string caseId = $"{id}({text})";
            string one =
                described.Replace(
                    "{\"id\":" + Quote(id) + ",\"name\":" + Quote(name),
                    "{\"id\":" + Quote(caseId) + ",\"name\":" + Quote(caseName)
                )
                + ",\"case\":"
                + Quote(text);
            entries.Add(new Entry(caseId, one, problem, where, code, syntax.SyntaxTree.FilePath, line));
        }
        return entries.ToImmutable();
    }

    /// <summary>A case's arguments: those of its <c>params</c> array, or one null.</summary>
    private static ImmutableArray<TypedConstant> CaseArguments(AttributeData attribute) =>
        attribute.ConstructorArguments.FirstOrDefault() is { Kind: TypedConstantKind.Array, IsNull: false } array
            ? array.Values
            : attribute.ConstructorArguments;

    /// <summary>A constant as C# writes it, as the driver writes a case's arguments at run time.</summary>
    private static string Literal(TypedConstant constant)
    {
        if (constant.IsNull)
            return "null";
        if (constant.Kind == TypedConstantKind.Enum && constant.Type is INamedTypeSymbol type)
        {
            IFieldSymbol? member = type.GetMembers()
                .OfType<IFieldSymbol>()
                .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, constant.Value));
            return member?.Name ?? System.Convert.ToString(constant.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        }
        return constant.Value switch
        {
            string text => Escape(text, '"'),
            char one => Escape(one.ToString(), '\''),
            bool flag => flag ? "true" : "false",
            float single => single.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            double number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            IFormattable number => number.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            { } other => other.ToString() ?? "",
            null => "null",
        };
    }

    private static string Escape(string text, char mark)
    {
        StringBuilder quoted = new();
        quoted.Append(mark);
        foreach (char each in text)
        {
            switch (each)
            {
                case '\\':
                    quoted.Append("\\\\");
                    break;
                case '\n':
                    quoted.Append("\\n");
                    break;
                case '\r':
                    quoted.Append("\\r");
                    break;
                case '\t':
                    quoted.Append("\\t");
                    break;
                case < ' ':
                    quoted.Append("\\u").Append(((int)each).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    break;
                default:
                    if (each == mark)
                        quoted.Append('\\');
                    quoted.Append(each);
                    break;
            }
        }
        return quoted.Append(mark).ToString();
    }

    /// <summary>
    /// A method's source from the start of the line its first attribute is on to its end, without the indentation its
    /// lines share; and that line, from 1.
    /// </summary>
    private static (string Code, int Line) SourceOf(SyntaxNode method)
    {
        SourceText text = method.SyntaxTree.GetText();
        int first = text.Lines.GetLineFromPosition(method.Span.Start).LineNumber;
        int last = text.Lines.GetLineFromPosition(method.Span.End).LineNumber;
        List<string> lines = [];
        for (int number = first; number <= last; number++)
            lines.Add(text.Lines[number].ToString().TrimEnd());
        int indent = lines.Where(line => line.Length > 0).Select(line => line.Length - line.TrimStart().Length).DefaultIfEmpty(0).Min();
        return (string.Join("\n", lines.Select(line => line.Length >= indent ? line.Substring(indent) : "")), first + 1);
    }

    /// <summary>A file's path relative to the project's folder, with '/'; only its name when it is outside the folder.</summary>
    private static string Relative(string path, string? folder) =>
        (
            folder is { Length: > 0 } && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                ? path.Substring(folder.Length).TrimStart('\\', '/')
                : System.IO.Path.GetFileName(path)
        ).Replace('\\', '/');

    /// <summary>An entry's whole JSON: what it describes, then its source, file and line when it has them.</summary>
    private static string Complete(Entry entry, string? folder)
    {
        StringBuilder json = new(entry.Json);
        if (entry.Code is not null)
            json.Append(",\"code\":").Append(Quote(entry.Code));
        if (entry.Path is { Length: > 0 } path)
            json.Append(",\"file\":").Append(Quote(Relative(path, folder))).Append(",\"line\":").Append(entry.Line);
        return json.Append('}').ToString();
    }

    private static void Write(SourceProductionContext output, ImmutableArray<Entry> all, string? folder)
    {
        foreach (Entry wrong in all.Where(entry => entry.Problem is not null))
            output.ReportDiagnostic(Diagnostic.Create(WrongShape, wrong.Where, wrong.Problem));
        if (all.IsEmpty)
            return;
        IEnumerable<Entry> tests = all.GroupBy(entry => entry.Id)
            .Select(group => group.First())
            .OrderBy(entry => entry.Id, StringComparer.Ordinal);
        string manifest = $"{{\"kind\":\"declared\",\"tests\":[{string.Join(",", tests.Select(entry => Complete(entry, folder)))}]}}";
        string source =
            $"// <auto-generated/>\n[assembly: global::System.Reflection.AssemblyMetadata(\"{MetadataKey}\", {SymbolDisplay.FormatLiteral(manifest, true)})]\n";
        if (folder is { Length: > 0 })
            source +=
                $"[assembly: global::System.Reflection.AssemblyMetadata(\"{ProjectFolderKey}\", {SymbolDisplay.FormatLiteral(folder, true)})]\n";
        output.AddSource("UnisonTestManifest.g.cs", source);
    }

    private static bool Is(AttributeData attribute, string name) => attribute.AttributeClass?.ToDisplayString() == name;

    /// <summary>An <c>ActorPlacement</c> by its name, as the manifest writes it, from its value in an attribute.</summary>
    private static string Placement(object? value) =>
        value switch
        {
            1 => "Together",
            2 => "Spread",
            _ => "Apart",
        };

    /// <summary>An attribute's first argument as text: the name of an actor or a parameter.</summary>
    private static string GivenName(AttributeData attribute) => attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "";

    private static object? Named(AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(pair => pair.Key == name).Value
            is { IsNull: false, Kind: not TypedConstantKind.Array } value
            ? value.Value
            : null;

    private static IEnumerable<string> Strings(AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(pair => pair.Key == name).Value is { IsNull: false, Kind: TypedConstantKind.Array } array
            ? array.Values.Select(each => each.Value as string).Where(each => each is not null).Select(each => each!)
            : [];

    /// <summary>A type's name as .NET's reflection and test filters write it: namespace, then nested types after '+'.</summary>
    private static string TypeName(INamedTypeSymbol type)
    {
        string name = type.MetadataName;
        for (INamedTypeSymbol? outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
            name = outer.MetadataName + "+" + name;
        return type.ContainingNamespace is { IsGlobalNamespace: false } space ? space.ToDisplayString() + "." + name : name;
    }

    private static string Quote(string text)
    {
        StringBuilder quoted = new("\"");
        foreach (char each in text)
        {
            switch (each)
            {
                case '"':
                    quoted.Append("\\\"");
                    break;
                case '\\':
                    quoted.Append("\\\\");
                    break;
                case < ' ':
                    quoted.Append("\\u").Append(((int)each).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    break;
                default:
                    quoted.Append(each);
                    break;
            }
        }
        return quoted.Append('"').ToString();
    }
}
