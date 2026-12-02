using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;

namespace EFCore.ProviderRouter.Toolkit.Tests;

public class ProviderRouterTests
{
    private const string Source = """
        using EFCore.ProviderRouter.Toolkit;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Metadata.Builders;

        [assembly: EntityTypeConfigurations("mssql", "App.Base", "App.Sql")]
        [assembly: EntityTypeConfigurations("pgsql", "App.Base", "App.Pg")]

        namespace App {
            public class A { public int Id { get; set; } }
            public class B { public int Id { get; set; } }
            public abstract class Config<T> : IEntityTypeConfiguration<T> where T : class {
                public abstract void Configure(EntityTypeBuilder<T> builder);
            }
        }
        namespace App.Base {
            internal class AConfig : App.Config<App.A> {
                public override void Configure(EntityTypeBuilder<App.A> b) => b.HasAnnotation("route", "base-a").HasAnnotation("base-applied", true);
            }
            public class BConfig : IEntityTypeConfiguration<App.B> {
                public void Configure(EntityTypeBuilder<App.B> b) => b.HasAnnotation("route", "base-b");
            }
        }
        namespace App.Sql {
            public class AConfig : App.Config<App.A> {
                public override void Configure(EntityTypeBuilder<App.A> b) => b.HasAnnotation("route", "sql-a");
            }
        }
        namespace App.Pg {
            public class BConfig : IEntityTypeConfiguration<App.B> {
                public void Configure(EntityTypeBuilder<App.B> b) => b.HasAnnotation("route", "pg-b");
            }
        }
        """;

    [Theory]
    [InlineData("mssql", "sql-a", "base-b", "")]
    [InlineData("pgsql", "base-a", "pg-b", "")]
    [InlineData(null, null, null, "")]
    [InlineData("", null, null, "")]
    [InlineData("unknown", null, null, "")]
    [InlineData("mssql", "sql-a", "base-b", ".Entities")]
    [InlineData("pgsql", "base-a", "pg-b", ".Entities")]
    [InlineData("mssql", "sql-a", "base-b", ".Entities.Mapping")]
    [InlineData("pgsql", "base-a", "pg-b", ".Entities.Mapping")]
    public void GeneratedCodeRoutesRealEfModel(
        string? provider, string? expectedA, string? expectedB, string namespaceSuffix)
    {
        // Arrange
        var source = Source;
        foreach (var registeredNamespace in new[] { "App.Sql", "App.Base", "App.Pg" })
        {
            source = source.Replace("namespace " + registeredNamespace + " {",
                "namespace " + registeredNamespace + namespaceSuffix + " {");
        }

        // Similar prefixes must not introduce duplicate configurations or affect routing.
        source += $$"""
            namespace App.SqlOther { public class Ignored : global::App.Sql{{namespaceSuffix}}.AConfig {} }
            namespace App.BaseOther { public class Ignored : global::App.Sql{{namespaceSuffix}}.AConfig {} }
            """;
        var (compilation, result) = Generate(source);
        Assert.Empty(result.Diagnostics);

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));

        stream.Position = 0;
        var assembly = AssemblyLoadContext.Default.LoadFromStream(stream);
        var model = new ModelBuilder();
        var extensionType = assembly.GetTypes().Single(type =>
            type.Namespace == "Microsoft.EntityFrameworkCore" &&
            type.Name.StartsWith("ProviderModelBuilderExtensions", StringComparison.Ordinal));
        var applyConfigurations = extensionType.GetMethods().Single(method =>
            method.Name.EndsWith("ConfigurationsForProvider", StringComparison.Ordinal));

        // Act
        // Reflection keeps this test independent of the assembly-specific generated method name.
        applyConfigurations.Invoke(null, [model, provider]);

        // Assert
        Assert.Equal(expectedA, model.Model.FindEntityType(assembly.GetType("App.A")!)?.FindAnnotation("route")?.Value);
        Assert.Equal(expectedB, model.Model.FindEntityType(assembly.GetType("App.B")!)?.FindAnnotation("route")?.Value);

        if (provider is "mssql" or "pgsql")
        {
            Assert.Equal(true, model.Model.FindEntityType(assembly.GetType("App.A")!)!
                .FindAnnotation("base-applied")?.Value);
        }

        var generated = result.Results.Single().GeneratedSources.Single(s => s.HintName == "ProviderModelBuilderExtensions.g.cs").SourceText.ToString();
        Assert.DoesNotContain("Reflection", generated);
        Assert.DoesNotContain("Activator", generated);
        if (provider == "mssql")
        {
            var providerCase = generated.Split("case \"mssql\":")[1].Split("break;")[0];
            Assert.Contains("new global::App.Base" + namespaceSuffix + ".AConfig()", providerCase);
            Assert.True(providerCase.IndexOf(".AConfig()", StringComparison.Ordinal) <
                providerCase.IndexOf("new global::App.Sql", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("App.Base")]
    [InlineData("App.Sql")]
    public void ConcreteGenericTemplatesAreNotInstantiated(string templateNamespace)
    {
        // Arrange: The template is concrete and registered, but only its closed subclass can be applied.
        var source = Source.Replace("public class AConfig : App.Config<App.A> {",
                "public class AConfig : global::" + templateNamespace + ".Template<App.A> {")
            + "namespace " + templateNamespace + " { "
            + "public class Template<T> : global::App.Config<T> where T : class { "
            + "public override void Configure(global::Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> b) {} } "
            + "public class Container<T> { public class Nested : global::App.Config<global::App.A> { "
            + "public override void Configure(global::Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<global::App.A> b) {} } } }";

        // Act
        var (compilation, result) = Generate(source);

        // Assert: Open templates, including types nested in generic containers, do not produce diagnostics.
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = result.Results.Single().GeneratedSources
            .Single(s => s.HintName == "ProviderModelBuilderExtensions.g.cs").SourceText.ToString();
        Assert.Contains("new global::App.Sql.AConfig()", generated);
        Assert.DoesNotContain(".Template<", generated);
        Assert.DoesNotContain(".Container<", generated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InheritedProviderConfigurationSkipsBaseValidation(bool abstractBase)
    {
        // Arrange: The provider inherits the contract through two base classes.
        var source = Source
            .Replace("[assembly: EntityTypeConfigurations(\"pgsql\", \"App.Base\", \"App.Pg\")]", "")
            .Replace("public class AConfig : App.Config<App.A> {",
                "public class AConfig : Intermediate {")
            .Replace("internal class AConfig : App.Config<App.A> {",
                "public " + (abstractBase ? "abstract " : "") +
                "class AConfig : App.Config<App.A> { protected AConfig(int value) {}")
            .Replace("namespace App.Sql {", "namespace App.Sql { " +
                "public abstract class Intermediate : App.Base.AConfig { protected Intermediate() : base(1) {} }");

        // Act
        var (compilation, result) = Generate(source);

        // Assert: Only the derived configuration is instantiated for this provider.
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = result.Results.Single().GeneratedSources
            .Single(s => s.HintName == "ProviderModelBuilderExtensions.g.cs").SourceText.ToString();
        var providerCase = generated.Split("case \"mssql\":")[1].Split("break;")[0];
        Assert.DoesNotContain("new global::App.Base.AConfig()", providerCase);
        Assert.Contains("new global::App.Sql.AConfig()", providerCase);
    }

    [Theory]
    [InlineData("\"App\", \"App.Middle\", \"App.Sql\"")]
    [InlineData("new string[] { \"App\", \"App.Middle\", \"App.Sql\" }")]
    public void OrderedLayersAssignNestedNamespacesOnce(string namespaces)
    {
        // Arrange: Register a parent and two children, using a constant provider key.
        var source = Source
            .Replace("[assembly: EntityTypeConfigurations(\"mssql\", \"App.Base\", \"App.Sql\")]",
                "[assembly: EntityTypeConfigurations(App.ProviderKeys.Sql, " + namespaces + ")]")
            .Replace("[assembly: EntityTypeConfigurations(\"pgsql\", \"App.Base\", \"App.Pg\")]", "")
            .Replace("namespace App.Pg", "namespace Other.Pg")
            + "namespace App { public static class ProviderKeys { public const string Sql = \"mssql\"; } }"
            + "namespace App.Middle { public class MiddleConfig : global::App.Config<global::App.A> { "
            + "public override void Configure(global::Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<global::App.A> b) {} } }";

        // Act
        var (compilation, result) = Generate(source);

        // Assert: Each configuration runs once, in the declared layer order.
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = result.Results.Single().GeneratedSources
            .Single(s => s.HintName == "ProviderModelBuilderExtensions.g.cs").SourceText.ToString();
        var baseIndex = generated.IndexOf("new global::App.Base.AConfig()", StringComparison.Ordinal);
        var middleIndex = generated.IndexOf("new global::App.Middle.MiddleConfig()", StringComparison.Ordinal);
        var sqlIndex = generated.IndexOf("new global::App.Sql.AConfig()", StringComparison.Ordinal);
        Assert.True(baseIndex >= 0 && baseIndex < middleIndex && middleIndex < sqlIndex);
        Assert.Equal(1, generated.Split("new global::App.Sql.AConfig()").Length - 1);
        Assert.DoesNotContain("Other.Pg", generated);
    }

    [Theory]
    [InlineData("App.Sql")]
    [InlineData("App.Base")]
    public void InheritanceChainSelectsOnlyMostDerivedConfiguration(string ancestorNamespace)
    {
        // Arrange: A concrete ancestor shares either the same layer or an earlier layer.
        var source = Source.Replace("public class AConfig : App.Config<App.A> {",
                "public class AConfig : global::" + ancestorNamespace + ".Ancestor {")
            .Replace("internal class AConfig", "public class AConfig")
            + "namespace " + ancestorNamespace + " { public class Ancestor : global::App.Base.AConfig {} }";

        // Act
        var (compilation, result) = Generate(source);

        // Assert
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = result.Results.Single().GeneratedSources
            .Single(s => s.HintName == "ProviderModelBuilderExtensions.g.cs").SourceText.ToString();
        var providerCase = generated.Split("case \"mssql\":")[1].Split("break;")[0];
        Assert.Contains("new global::App.Sql.AConfig()", providerCase);
        Assert.DoesNotContain("new global::App.Base.AConfig()", providerCase);
        Assert.DoesNotContain(".Ancestor()", providerCase);
    }

    [Theory]
    [InlineData("\"p\"")]
    [InlineData("\"p\", null")]
    [InlineData("\"p\", \"App\", \"App\"")]
    [InlineData("\"p\", \" \"")]
    public void InvalidNamespaceListHasDiagnostic(string arguments)
    {
        // Arrange
        var source = "[assembly: EFCore.ProviderRouter.Toolkit.EntityTypeConfigurations(" + arguments + ")]";

        // Act
        var (_, result) = Generate(source);

        // Assert
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "EFR001");
    }

    [Theory]
    [InlineData("[assembly: EntityTypeConfigurations(\"mssql\", \"App.Base\", \"Other\")]", "EFR001")]
    [InlineData("[assembly: EntityTypeConfigurations(\"\", \"Other\", \"App.Base\")]", "EFR001")]
    public void InvalidRegistrationHasDiagnostic(string registration, string id)
    {
        // Arrange
        var source = Source.Replace("namespace App {", registration + "\nnamespace App {");

        // Act
        var (_, result) = Generate(source);

        // Assert
        Assert.Contains(result.Diagnostics, d => d.Id == id);
    }

    [Theory]
    [InlineData("App.Sql")]
    [InlineData("App.Sql.Entities.Mapping")]
    public void DuplicateConfigurationHasDiagnostic(string namespaceName)
    {
        // Arrange
        var source = Source + "namespace " + namespaceName +
            " { public class Duplicate : global::App.Config<global::App.A> { public override void Configure(global::Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<global::App.A> b) {} } }";

        // Act
        var (_, result) = Generate(source);

        // Assert
        Assert.Contains(result.Diagnostics, d => d.Id == "EFR003");
    }

    [Theory]
    [InlineData("public AConfig(int value) {}")]
    [InlineData("private AConfig() {}")]
    [InlineData("public required string Value { get; set; }")]
    public void UnconstructibleConfigurationHasDiagnostic(string member)
    {
        // Arrange
        var source = Source.Replace(
            "public class AConfig : App.Config<App.A> {",
            "public class AConfig : App.Config<App.A> { " + member);

        // Act
        var (_, result) = Generate(source);

        // Assert
        Assert.Contains(result.Diagnostics, d => d.Id == "EFR002");
    }

    [Fact]
    public void NoRegistrationOnlyEmitsMarker()
    {
        // Arrange
        const string source = "public class Empty {}";

        // Act
        var (compilation, result) = Generate(source);

        // Assert
        Assert.Single(result.Results.Single().GeneratedSources);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void SupportsNestedMultiEntityConfigurationAndIgnoresAbstractAndOtherNamespaces()
    {
        // Arrange
        var source = """
            using EFCore.ProviderRouter.Toolkit;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            [assembly: EntityTypeConfigurations("p", "App.Base", "App.Specific")]
            namespace App {
                public class A {}
                public class B {}
            }
            namespace App.Specific {
                public class Container {
                    public class Both : IEntityTypeConfiguration<App.A>, IEntityTypeConfiguration<App.B> {
                        public void Configure(EntityTypeBuilder<App.A> b) {}
                        public void Configure(EntityTypeBuilder<App.B> b) {}
                    }
                }
                public abstract class Abstract : IEntityTypeConfiguration<App.A> {
                    public abstract void Configure(EntityTypeBuilder<App.A> b);
                }
            }
            namespace App.SpecificOther.Child {
                public class Ignored : IEntityTypeConfiguration<App.A> {
                    private Ignored() {}
                    public void Configure(EntityTypeBuilder<App.A> b) {}
                }
            }
            """;
        // Act
        var (compilation, result) = Generate(source);

        // Assert
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = result.Results.Single().GeneratedSources.Last().SourceText.ToString();
        Assert.Contains("ApplyConfiguration<global::App.A>(new global::App.Specific.Container.Both())", generated);
        Assert.Contains("ApplyConfiguration<global::App.B>(new global::App.Specific.Container.Both())", generated);
        Assert.DoesNotContain("Ignored", generated);
        Assert.DoesNotContain("new global::App.Specific.Abstract", generated);
    }

    [Fact]
    public void MissingEfCoreHasDiagnostic()
    {
        // Arrange
        var compilation = CSharpCompilation.Create("MissingEfCore",
            [CSharpSyntaxTree.ParseText("[assembly: EFCore.ProviderRouter.Toolkit.EntityTypeConfigurations(\"p\", \"A\", \"B\")]")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        // Act
        var driver = CSharpGeneratorDriver.Create(new ProviderRouterGenerator()).RunGenerators(compilation);

        // Assert
        Assert.Contains(driver.GetRunResult().Diagnostics, d => d.Id == "EFR004");
    }

    [Theory]
    [InlineData("App.Sql", "App.class", "App.@class")]
    [InlineData("App.Base", "App.event", "App.@event")]
    public void KeywordNamespacesSelectConfigurations(string original, string registered, string declared)
    {
        // Arrange
        var source = Source.Replace(original, registered)
            .Replace("namespace " + registered, "namespace " + declared);

        // Act
        var (compilation, result) = Generate(source);

        // Assert
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = result.Results.Single().GeneratedSources
            .Single(s => s.HintName == "ProviderModelBuilderExtensions.g.cs").SourceText.ToString();
        Assert.Contains("new global::" + declared + ".AConfig()", generated);
    }

    [Fact]
    public void ConsumerCanCallExtensionsFromTwoAssemblies()
    {
        // Arrange
        var references = new List<MetadataReference>();
        // These assembly names normalize to the same readable prefix.
        foreach (var name in new[] { "Sales.Data", "Sales-Data", "Sales_Data" })
        {
            var (assembly, result) = Generate(Source, name, references);
            Assert.Empty(result.Diagnostics);

            using var stream = new MemoryStream();
            var emit = assembly.Emit(stream);
            Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));

            references.Add(MetadataReference.CreateFromImage(stream.ToArray()));
        }

        // Both assemblies expose extensions in Microsoft.EntityFrameworkCore, so unique method names
        // let consumer code select each assembly through normal extension-method syntax.
        var (consumer, _) = Generate("""
            using Microsoft.EntityFrameworkCore;

            public class Consumer {
                public void Configure(ModelBuilder builder) {
                    builder.ApplySalesDataConfigurationsForProvider("mssql");
                    builder.ApplySalesData1ConfigurationsForProvider("pgsql");
                    builder.ApplySalesData2ConfigurationsForProvider("mssql");
                }
            }
            """);
        // Act
        consumer = consumer.AddReferences(references);

        // Assert
        Assert.Empty(consumer.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    private static (Compilation, GeneratorDriverRunResult) Generate(
        string source,
        string? assemblyName = null,
        IEnumerable<MetadataReference>? additionalReferences = null)
    {
        var platformAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator);
        var references = platformAssemblies
            .Append(typeof(ModelBuilder).Assembly.Location)
            .Append(typeof(Microsoft.EntityFrameworkCore.Infrastructure.ModelSource).Assembly.Location)
            .Distinct();

        var compilationName = assemblyName ?? "RouterTests_" + Guid.NewGuid().ToString("N");
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12);
        var compilation = CSharpCompilation.Create(
            compilationName,
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            references.Select(file => MetadataReference.CreateFromFile(file))
                .Concat(additionalReferences ?? []),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ProviderRouterGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (output, driver.GetRunResult());
    }
}
