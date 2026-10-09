using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace EFCore.ProviderRouter.Toolkit;

[Generator(LanguageNames.CSharp)]
public sealed class ProviderRouterGenerator : IIncrementalGenerator
{
    private const string Marker = "EFCore.ProviderRouter.Toolkit.EntityTypeConfigurationsAttribute";
    private const string ConfigurationInterface = "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration`1";

    private static readonly DiagnosticDescriptor InvalidRegistration = Error(
        "EFR001",
        "Invalid provider registration",
        "{0}");

    private static readonly DiagnosticDescriptor InvalidConfiguration = Error(
        "EFR002",
        "Configuration cannot be constructed",
        "Configuration '{0}' must be accessible, closed, and have an accessible parameterless constructor without required members");

    private static readonly DiagnosticDescriptor AmbiguousConfiguration = Error(
        "EFR003",
        "Ambiguous entity configuration",
        "Provider '{0}' has multiple {1} configurations for entity '{2}'");

    private static readonly DiagnosticDescriptor MissingEfCore = Error(
        "EFR004",
        "EF Core reference missing",
        "Reference Microsoft.EntityFrameworkCore to use EntityTypeConfigurations");

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        context.RegisterPostInitializationOutput(static output =>
            output.AddSource(
                "EntityTypeConfigurationsAttribute.g.cs",
                SourceText.From(AttributeSource, Encoding.UTF8)));

        // Semantic discovery includes inherited interfaces and closed generic base classes.
        // Symbols stay inside this projection; only generated text and diagnostics leave it.
        var result = context.CompilationProvider.Select(static (compilation, cancellation) =>
        {
            cancellation.ThrowIfCancellationRequested();
            return Generate(compilation, cancellation);
        });

        context.RegisterSourceOutput(
            result.Select(static (value, _) => value.Source),
            static (output, source) =>
            {
                if (source is not null)
                {
                    output.AddSource(
                        "ProviderModelBuilderExtensions.g.cs",
                        SourceText.From(source, Encoding.UTF8));
                }
            });

        context.RegisterSourceOutput(
            result,
            static (output, value) =>
            {
                foreach (var diagnostic in value.Diagnostics)
                {
                    output.ReportDiagnostic(diagnostic);
                }
            });
    }

    private static GenerationResult Generate(Compilation compilation, System.Threading.CancellationToken cancellation)
    {
        var diagnostics = new List<Diagnostic>();
        var registrations = new List<Registration>();

        var registrationAttributes = compilation.Assembly.GetAttributes()
            .Where(attribute => attribute.AttributeClass?.ToDisplayString() == Marker);

        foreach (var attribute in registrationAttributes)
        {
            var location = attribute.ApplicationSyntaxReference?.GetSyntax(cancellation).GetLocation();
            var args = attribute.ConstructorArguments;

            if (args.Length != 2 || args[0].Value is not string key || string.IsNullOrWhiteSpace(key) ||
                args[1].Kind != TypedConstantKind.Array || args[1].IsNull || args[1].Values.Length == 0 ||
                args[1].Values.Any(value => value.Value is not string ns || string.IsNullOrWhiteSpace(ns)))
            {
                diagnostics.Add(Diagnostic.Create(InvalidRegistration, location,
                    "A nonempty provider key and at least one nonempty configuration namespace are required."));
                continue;
            }

            var namespaces = args[1].Values.Select(value => (string)value.Value!).ToArray();
            if (namespaces.Distinct(StringComparer.Ordinal).Count() != namespaces.Length)
            {
                diagnostics.Add(Diagnostic.Create(InvalidRegistration, location,
                    "Configuration namespaces must be distinct within a provider registration."));
                continue;
            }

            var registration = new Registration(key, namespaces);

            if (registrations.Any(existing => existing.Key == registration.Key))
            {
                diagnostics.Add(
                    Diagnostic.Create(
                        InvalidRegistration,
                        location,
                        $"Duplicate provider key '{registration.Key}'."));
            }
            else
            {
                registrations.Add(registration);
            }
        }

        if (registrations.Count == 0)
            return new GenerationResult(null, diagnostics);

        var contract = compilation.GetTypeByMetadataName(ConfigurationInterface);

        var modelBuilderType = compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.ModelBuilder");
        if (contract is null || modelBuilderType is null)
        {
            diagnostics.Add(Diagnostic.Create(MissingEfCore, Location.None));
            return new GenerationResult(null, diagnostics);
        }

        var configurations = new List<Configuration>();
        foreach (var type in GetTypes(compilation.Assembly.GlobalNamespace))
        {
            cancellation.ThrowIfCancellationRequested();
            if (type.TypeKind != TypeKind.Class || type.IsAbstract || HasOpenTypeParameters(type))
            {
                continue;
            }

            // Registration strings contain semantic names, without C# keyword escapes such as @class.
            var namespaceName = type.ContainingNamespace.ToDisplayString(
                SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None));
            var isRegisteredNamespace = registrations.Any(registration =>
                registration.Namespaces.Any(ns => IsInNamespace(namespaceName, ns)));

            if (!isRegisteredNamespace)
            {
                continue;
            }

            var configurationInterfaces = type.AllInterfaces
                .Where(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, contract))
                .ToArray();

            if (configurationInterfaces.Length == 0)
            {
                continue;
            }

            var fullyQualifiedTypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            foreach (var configurationInterface in configurationInterfaces)
            {
                var entityTypeName = configurationInterface.TypeArguments[0]
                    .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

                configurations.Add(new Configuration(namespaceName, fullyQualifiedTypeName, entityTypeName, type));
            }
        }

        // Include the assembly name so extensions from referenced configuration assemblies remain distinct.
        // Remove separators and invalid identifier characters to form a legal, readable method name.
        var assemblyIdentifier = new string(compilation.Assembly.Name
            .Where(c => c != '_' && SyntaxFacts.IsIdentifierPartCharacter(c))
            .ToArray());

        // Keep the readable name unless a referenced assembly already exposes it.
        // Check actual generated types so references using suffixes also reserve their names.
        var availableIdentifier = assemblyIdentifier;
        var suffix = 0;
        while (compilation.Assembly.GetTypeByMetadataName(
                   "Microsoft.EntityFrameworkCore.ProviderModelBuilderExtensions" + availableIdentifier) is not null ||
               compilation.SourceModule.ReferencedAssemblySymbols.Any(assembly =>
                   assembly.GetTypeByMetadataName(
                       "Microsoft.EntityFrameworkCore.ProviderModelBuilderExtensions" + availableIdentifier) is not null))
        {
            suffix++;
            availableIdentifier = assemblyIdentifier + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        assemblyIdentifier = availableIdentifier;

        var source = new StringBuilder($$"""
            // <auto-generated/>
            #nullable enable
            namespace Microsoft.EntityFrameworkCore
            {
                public static class ProviderModelBuilderExtensions{{assemblyIdentifier}}
                {
                    public static void Apply{{assemblyIdentifier}}ConfigurationsForProvider(this global::Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder, string? providerName)
                    {
                        if (string.IsNullOrEmpty(providerName)) return;
                        if (modelBuilder is null) throw new global::System.ArgumentNullException(nameof(modelBuilder));
                        switch (providerName)
                        {
            """).AppendLine();

        var validatedTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var registration in registrations.OrderBy(registration => registration.Key, StringComparer.Ordinal))
        {
            source.Append("                case ").Append(SymbolDisplay.FormatLiteral(registration.Key, true)).AppendLine(":");
            // A nested namespace explicitly registered as a layer belongs to that layer only.
            var layers = registration.Namespaces.Select(ns => configurations.Where(configuration =>
                registration.Namespaces.Where(candidate => IsInNamespace(configuration.Namespace, candidate))
                    .OrderByDescending(candidate => candidate.Length).FirstOrDefault() == ns).ToList()).ToArray();
            var selectedConfigurations = new List<Configuration>();
            for (var index = 0; index < layers.Length; index++)
            {
                // Later derived configurations replace their ancestors before validation or ambiguity checks.
                var laterConfigurations = layers.Skip(index + 1).SelectMany(layer => layer).ToArray();
                var candidates = layers[index].Where(configuration =>
                    !laterConfigurations.Any(later => later.Entity == configuration.Entity &&
                        InheritsFrom(later.Symbol, configuration.Symbol))).ToList();
                selectedConfigurations.AddRange(Select(candidates, registration.Key,
                    registration.Namespaces[index], diagnostics).Values
                    .OrderBy(configuration => configuration.Entity, StringComparer.Ordinal));
            }

            foreach (var configuration in selectedConfigurations)
            {
                // Validate only classes that generated code actually instantiates.
                if (!CanConstruct(configuration.Symbol, compilation))
                {
                    if (validatedTypes.Add(configuration.Symbol))
                    {
                        diagnostics.Add(Diagnostic.Create(
                            InvalidConfiguration,
                            configuration.Symbol.Locations.FirstOrDefault(),
                            configuration.Symbol.ToDisplayString()));
                    }

                    continue;
                }

                source.Append("                    modelBuilder.ApplyConfiguration<")
                    .Append(configuration.Entity)
                    .Append(">(new ")
                    .Append(configuration.Type)
                    .AppendLine("());");
            }

            source.AppendLine("                    break;");
        }

        source.AppendLine("            }")
            .AppendLine("        }")
            .AppendLine("    }")
            .AppendLine("}");
        return new GenerationResult(source.ToString(), diagnostics);
    }

    private static Dictionary<string, Configuration> Select(
        List<Configuration> configurations,
        string providerKey,
        string layer,
        List<Diagnostic> diagnostics)
    {
        var selected = new Dictionary<string, Configuration>(StringComparer.Ordinal);
        var entityGroups = configurations.GroupBy(configuration => configuration.Entity);

        foreach (var group in entityGroups)
        {
            // Within a layer, retain only the most derived class in each inheritance chain.
            var matchingConfigurations = group
                .Where(configuration => !group.Any(other =>
                    InheritsFrom(other.Symbol, configuration.Symbol)))
                .OrderBy(configuration => configuration.Type, StringComparer.Ordinal)
                .ToArray();

            if (matchingConfigurations.Length > 1)
            {
                diagnostics.Add(
                    Diagnostic.Create(
                        AmbiguousConfiguration,
                        Location.None,
                        providerKey,
                        layer,
                        group.Key));
            }
            else
            {
                selected.Add(group.Key, matchingConfigurations[0]);
            }
        }

        return selected;
    }

    private static bool InheritsFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var ancestor = type.BaseType; ancestor is not null; ancestor = ancestor.BaseType)
        {
            // Compare definitions so closed generic ancestors match their declarations.
            if (SymbolEqualityComparer.Default.Equals(ancestor.OriginalDefinition, baseType.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInNamespace(string namespaceName, string registeredNamespace)
    {
        // Include descendants while keeping similarly named sibling namespaces separate.
        return namespaceName == registeredNamespace ||
            namespaceName.StartsWith(registeredNamespace + ".", StringComparison.Ordinal);
    }

    private static bool HasOpenTypeParameters(INamedTypeSymbol type)
    {
        // Open generic classes are templates, including non-generic classes inside generic containers.
        // Their closed, non-generic subclasses are discovered through AllInterfaces as usual.
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.Arity != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanConstruct(INamedTypeSymbol type, Compilation compilation)
    {
        // Generated code instantiates these types directly, so every containing type must be accessible and closed.
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.Arity != 0 ||
                current.IsFileLocal ||
                !compilation.IsSymbolAccessibleWithin(current, compilation.Assembly))
            {
                return false;
            }
        }

        var constructor = type.InstanceConstructors.FirstOrDefault(constructor =>
            constructor.Parameters.Length == 0 &&
            compilation.IsSymbolAccessibleWithin(constructor, compilation.Assembly));

        if (constructor is null)
        {
            return false;
        }

        var setsRequiredMembers = constructor.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.ToDisplayString() ==
            "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");

        if (setsRequiredMembers)
        {
            return true;
        }

        // Without the attribute, a parameterless constructor cannot initialize required members.
        for (var current = type; current is not null; current = current.BaseType)
        {
            var declaresRequiredMember = current.GetMembers().Any(member =>
                member is IPropertySymbol property && property.IsRequired ||
                member is IFieldSymbol field && field.IsRequired);

            if (declaresRequiredMember)
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<INamedTypeSymbol> GetTypes(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamedTypeSymbol type)
            {
                yield return type;
                foreach (var nested in GetTypes(type))
                {
                    yield return nested;
                }
            }
            else if (member is INamespaceSymbol ns)
            {
                foreach (var child in GetTypes(ns))
                {
                    yield return child;
                }
            }
        }
    }

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, "EFCore.ProviderRouter", DiagnosticSeverity.Error, true);

    private sealed class Registration(string key, string[] namespaces)
    {
        public string Key { get; } = key;
        public string[] Namespaces { get; } = namespaces;
    }

    private sealed class Configuration(string ns, string type, string entity, INamedTypeSymbol symbol)
    {
        public string Namespace { get; } = ns;
        public string Type { get; } = type;
        public string Entity { get; } = entity;
        public INamedTypeSymbol Symbol { get; } = symbol;
    }

    private sealed class GenerationResult(string? source, List<Diagnostic> diagnostics)
    {
        public string? Source { get; } = source;
        public List<Diagnostic> Diagnostics { get; } = diagnostics;
    }

    private const string AttributeSource = """
        // <auto-generated/>
        #nullable enable
        namespace EFCore.ProviderRouter.Toolkit
        {
            [global::System.AttributeUsage(global::System.AttributeTargets.Assembly, AllowMultiple = true)]
            internal sealed class EntityTypeConfigurationsAttribute : global::System.Attribute
            {
                public EntityTypeConfigurationsAttribute(string providerKey, params string[] configurationNamespaces)
                {
                    ProviderKey = providerKey;
                    ConfigurationNamespaces = configurationNamespaces;
                }
                public string ProviderKey { get; }
                public string[] ConfigurationNamespaces { get; }
            }
        }
        """;
}
