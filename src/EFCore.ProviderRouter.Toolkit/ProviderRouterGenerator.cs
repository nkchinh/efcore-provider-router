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

            if (args.Length != 3 || args.Any(a => a.Value is not string s || string.IsNullOrWhiteSpace(s)))
            {
                diagnostics.Add(
                    Diagnostic.Create(InvalidRegistration, location, "Provider key and namespaces must be nonempty strings."));

                continue;
            }

            var registration = new Registration(
                (string)args[0].Value!,
                (string)args[1].Value!,
                (string)args[2].Value!);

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
            if (type.TypeKind != TypeKind.Class || type.IsAbstract)
            {
                continue;
            }

            // Registration strings contain semantic names, without C# keyword escapes such as @class.
            var namespaceName = type.ContainingNamespace.ToDisplayString(
                SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None));
            var isRegisteredNamespace = registrations.Any(registration =>
                IsInNamespace(namespaceName, registration.Specific) ||
                IsInNamespace(namespaceName, registration.Base));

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

            if (!CanConstruct(type, compilation))
            {
                diagnostics.Add(
                    Diagnostic.Create(
                        InvalidConfiguration,
                        type.Locations.FirstOrDefault(),
                        type.ToDisplayString()));
                continue;
            }

            var fullyQualifiedTypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            foreach (var configurationInterface in configurationInterfaces)
            {
                var entityTypeName = configurationInterface.TypeArguments[0]
                    .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

                configurations.Add(new Configuration(namespaceName, fullyQualifiedTypeName, entityTypeName));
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

        foreach (var registration in registrations.OrderBy(registration => registration.Key, StringComparer.Ordinal))
        {
            source.Append("                case ").Append(SymbolDisplay.FormatLiteral(registration.Key, true)).AppendLine(":");
            var specificConfigurations = Select(
                configurations,
                registration.Specific,
                registration.Key,
                "specific",
                diagnostics);
            var fallbackConfigurations = Select(
                configurations,
                registration.Base,
                registration.Key,
                "base",
                diagnostics);

            // Use the specific configuration for an entity when present; otherwise use its base fallback.
            var selectedConfigurations = specificConfigurations.Values
                .Concat(fallbackConfigurations
                    .Where(pair => !specificConfigurations.ContainsKey(pair.Key))
                    .Select(pair => pair.Value))
                .OrderBy(configuration => configuration.Entity, StringComparer.Ordinal);

            foreach (var configuration in selectedConfigurations)
            {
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
        string namespaceName,
        string providerKey,
        string layer,
        List<Diagnostic> diagnostics)
    {
        var selected = new Dictionary<string, Configuration>(StringComparer.Ordinal);
        var entityGroups = configurations
            .Where(configuration => IsInNamespace(configuration.Namespace, namespaceName))
            .GroupBy(configuration => configuration.Entity);

        foreach (var group in entityGroups)
        {
            var matchingConfigurations = group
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

    private static bool IsInNamespace(string namespaceName, string registeredNamespace)
    {
        // Include descendants while keeping similarly named sibling namespaces separate.
        return namespaceName == registeredNamespace ||
            namespaceName.StartsWith(registeredNamespace + ".", StringComparison.Ordinal);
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

    private sealed class Registration(string key, string specific, string @base)
    {
        public string Key { get; } = key;
        public string Specific { get; } = specific;
        public string Base { get; } = @base;
    }

    private sealed class Configuration(string ns, string type, string entity)
    {
        public string Namespace { get; } = ns;
        public string Type { get; } = type;
        public string Entity { get; } = entity;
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
                public EntityTypeConfigurationsAttribute(string providerKey, string specificNamespace, string baseNamespace)
                {
                    ProviderKey = providerKey;
                    SpecificNamespace = specificNamespace;
                    BaseNamespace = baseNamespace;
                }
                public string ProviderKey { get; }
                public string SpecificNamespace { get; }
                public string BaseNamespace { get; }
            }
        }
        """;
}
