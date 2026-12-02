---
name: efcore-provider-router
description: Integrate EFCore.ProviderRouter.Toolkit into C# EF Core projects for compile-time provider-specific entity configuration routing. Use when installing the analyzer, registering provider keys, layering IEntityTypeConfiguration implementations, replacing reflection-based configuration discovery, handling model caching, or resolving EFR001–EFR004 diagnostics.
---

# EF Core Provider Router

Generate direct constructor and ModelBuilder.ApplyConfiguration calls by provider key without runtime assembly scanning. The toolkit does not configure database connections, choose EF Core providers, or manage migrations.

## Inspect the consuming project

Identify the configuration assembly, actual AssemblyName, EF Core version, existing DbContext.OnModelCreating, provider key and namespace layout. Starting with toolkit 0.0.3, the generator targets netstandard2.0 and requires Roslyn 4.8 or later (including .NET SDK 8.0.100 or later). The test and sample projects target .NET 8 / EF Core 8 and .NET 10 / EF Core 10. Earlier toolkit releases require Roslyn 4.14. Check the compiler host separately from the application target framework; do not assume every EF Core version is supported.

## Install the analyzer

For NuGet consumption:

```sh
dotnet add path/to/Infrastructure.Data.csproj package EFCore.ProviderRouter.Toolkit
```

Verify availability and select a compatible published version; respect Central Package Management. Set PrivateAssets="all" on the package reference. Do not use the README placeholder version as a published release.

For a source checkout, use a project analyzer reference instead:

```xml
<ProjectReference Include="../EFCore.ProviderRouter.Toolkit/EFCore.ProviderRouter.Toolkit.csproj"
                  OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
```

Adjust the relative path. Use one installation method. Reference Microsoft.EntityFrameworkCore in the configuration project and configure the actual database provider separately.

## Register provider keys and layers

In the project containing configuration classes, add assembly-level attributes outside any namespace:

```csharp
using EFCore.ProviderRouter.Toolkit;

[assembly: EntityTypeConfigurations("mssql", "Infrastructure.Data.Base", "Infrastructure.Data.SqlServer")]
[assembly: EntityTypeConfigurations("pgsql", "Infrastructure.Data.Base", "Infrastructure.Data.PostgreSQL")]
```

The generator supplies the attribute; do not define it manually. Each key must be unique and have at least one distinct nonempty namespace. Shared layers come first and provider layers last.

Example (assuming Customer exists in Infrastructure.Data and has a Name property):

```csharp
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Infrastructure.Data.Base
{
    internal sealed class CustomerConfiguration : IEntityTypeConfiguration<Customer>
    {
        public void Configure(EntityTypeBuilder<Customer> builder)
            => builder.Property(x => x.Name).HasMaxLength(200);
    }
}

namespace Infrastructure.Data.SqlServer
{
    internal sealed class CustomerConfiguration : IEntityTypeConfiguration<Customer>
    {
        public void Configure(EntityTypeBuilder<Customer> builder)
            => builder.Property(x => x.Name).HasMaxLength(100);
    }
}
```

Independent configurations in different layers run in layer order. SQL Server overrides the shared maximum length; PostgreSQL retains the shared mapping unless its own layer overrides it.

## Apply the generated extension

For an assembly named Infrastructure.Data, inside the existing context subclass:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    modelBuilder.ApplyInfrastructureDataConfigurationsForProvider(_providerKey);
}
```

Import Microsoft.EntityFrameworkCore. The application supplies _providerKey, preferably immutable during the context lifetime. Preserve existing model-building behavior and remove redundant ApplyConfigurationsFromAssembly calls for the same classes.

- Keys are case-sensitive. Null, empty or unknown keys apply nothing. Validate unexpected keys in application code if necessary.
- When using Database.ProviderName, register the exact string (e.g. Microsoft.EntityFrameworkCore.SqlServer or Npgsql.EntityFrameworkCore.PostgreSQL).
- The extension returns void and is named Apply{AssemblyName}ConfigurationsForProvider. Dots, hyphens, underscores and invalid identifier characters are removed from the assembly name. Its class is ProviderModelBuilderExtensions{AssemblyName}. Collisions in current or referenced assemblies can append a numeric suffix to both names; inspect generated code rather than guessing.
- Only the current compilation is scanned. For multiple configuration assemblies, register and install the analyzer in each, reference the assemblies and call their generated extensions explicitly. Independently compiled assemblies must have distinct normalized names.

## Configuration selection rules

- Registered namespaces include descendants, respecting namespace boundaries. Use semantic names without keyword escapes, e.g. App.class instead of App.@class.
- Overlapping registered namespaces assign classes to the most specific namespace layer regardless of argument order.
- Independent configurations across layers run in argument order. Multiple independent configurations or inheritance branches targeting the same entity in one layer are ambiguous; file order does not resolve ambiguity.
- Within a layer only the most derived concrete class in an inheritance chain is selected. A later derived configuration replaces its ancestors for the same entity across layers. The derived class decides whether to call base.Configure(builder).
- Selected classes must be accessible and have an accessible parameterless constructor. Required members must be covered by a constructor marked SetsRequiredMembers that actually initializes them. Constructor injection is not supported.
- Abstract and open generic classes (including classes nested in generic containers) are ignored. Closed non-generic subclasses, inherited interfaces, internal and accessible nested classes, and classes implementing configurations for multiple entities are supported.

## Model caching

If a single DbContext type builds different models based on the routing key, use distinct context types or include the key in the model cache key. The default EF Core cache key does not include custom application routing keys.

Assuming AppDbContext.ProviderKey is the immutable routing key:

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

public sealed class ProviderModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime)
        => context is AppDbContext app
            ? (context.GetType(), app.ProviderKey, designTime)
            : (object)(context.GetType(), designTime);
}
```

Register in context options configuration:

```csharp
optionsBuilder.ReplaceService<IModelCacheKeyFactory, ProviderModelCacheKeyFactory>();
```

Adapt the interface to the installed EF Core version, preserve existing custom cache-key behavior and other model-shaping values, and include the design-time flag. Ensure design-time creation and migrations use the intended provider and key.

## Diagnostics and verification

| ID | Resolution |
| --- | --- |
| EFR001 | Fix missing, empty or whitespace keys/namespaces, duplicate keys or repeated namespaces in one registration. |
| EFR002 | Make selected concrete classes accessible and directly constructible; fix parameterless constructors and required members. |
| EFR003 | Resolve same-layer ambiguity by deliberate layering, consolidation or an unambiguous inheritance chain. |
| EFR004 | Reference Microsoft.EntityFrameworkCore in the configuration project. |

If the attribute or extension is missing, check analyzer installation, compiler version, registrations, actual assembly name and build diagnostics. Inspect generated code with:

```sh
dotnet build -p:EmitCompilerGeneratedFiles=true
```

Look for EntityTypeConfigurationsAttribute.g.cs and ProviderModelBuilderExtensions.g.cs under the intermediate generated output. Never edit generated files.

Before completing integration:

- Build and test the consuming solution.
- Verify the EF Core model for each registered key, including shared mappings, overrides, inheritance and unknown-key behavior where relevant.
- For multiple routing keys in one context type, verify model cache isolation and design-time context creation.
- Do not claim full application Native AOT or trimming compatibility: this generator removes reflection from configuration discovery/application only.

Consult the installed version and [upstream README](https://github.com/nkchinh/efcore-provider-router#readme), [sample](https://github.com/nkchinh/efcore-provider-router/tree/main/samples/ProviderRouter.Sample), and [tests](https://github.com/nkchinh/efcore-provider-router/tree/main/tests/EFCore.ProviderRouter.Toolkit.Tests).
