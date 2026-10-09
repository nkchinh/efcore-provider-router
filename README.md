# EFCore.ProviderRouter.Toolkit

An incremental source generator that routes `IEntityTypeConfiguration<TEntity>` implementations by provider key. It generates direct constructor calls and `ModelBuilder.ApplyConfiguration<TEntity>` calls, so configuration discovery and application do not use runtime assembly scanning or reflection.

## Usage

The project that contains your configurations must reference EF Core and the generator as an analyzer:

```xml
<ProjectReference Include="../EFCore.ProviderRouter.Toolkit/EFCore.ProviderRouter.Toolkit.csproj"
                  OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
```

When consuming a packed NuGet package:

```xml
<PackageReference Include="EFCore.ProviderRouter.Toolkit" Version="0.0.0" PrivateAssets="all" />
```

Register provider-specific and fallback namespaces in your persistence project:

```csharp
using EFCore.ProviderRouter.Toolkit;

[assembly: EntityTypeConfigurations("mssql", "Infrastructure.Data.SqlServer", "Infrastructure.Data.Base")]
[assembly: EntityTypeConfigurations("pgsql", "Infrastructure.Data.PostgreSQL", "Infrastructure.Data.Base")]
```

Call the generated extension from your `DbContext`. For an assembly named `Infrastructure.Data`:

```csharp
using Microsoft.EntityFrameworkCore;

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ApplyInfrastructureDataConfigurationsForProvider(_providerKey);
}
```

`_providerKey` is managed by your application. If you use `Database.ProviderName`, register that exact string (for example, `Microsoft.EntityFrameworkCore.SqlServer`). Keys are case-sensitive. A null, empty, or unregistered key applies no configurations.

## Rules

- The generator examines classes in the current assembly within each registered namespace and all its descendant namespaces, for both specific and fallback configurations. Namespace boundaries are respected: `App.Sql` includes `App.Sql.Entities` but excludes `App.SqlOther`. Referenced assemblies are not scanned. Register semantic namespace names without C# keyword escapes: use `App.class` for a namespace declared as `App.@class`.
- For each entity, the provider's specific namespace takes precedence when it contains a configuration; otherwise, its base namespace is used. The base configuration is not also applied after an override.
- Inherited interfaces, closed generic base classes, accessible nested classes, internal classes, and classes configuring multiple entities are supported.
- Abstract classes are ignored. A concrete configuration must have no open type parameters and must be constructible from generated code with a parameterless constructor. Required members must be covered by a constructor marked with `SetsRequiredMembers`.
- Multiple configuration classes for the same entity in the same layer produce a build diagnostic, including configurations in different descendant namespaces. The generator does not choose based on file order or namespace depth.
- The generated extension is `Apply{AssemblyName}ConfigurationsForProvider` in `Microsoft.EntityFrameworkCore` and returns `void`. Separators such as `.`, `-`, and `_`, and other characters that are not valid C# identifier parts, are removed from the assembly name. The containing class is `ProviderModelBuilderExtensions{AssemblyName}`. If that class name already exists in the current assembly or a referenced assembly, the generator appends the first available number (`1`, `2`, ...), for example `ApplySalesData1ConfigurationsForProvider`. No number is added when the name is available. Independently compiled assemblies that do not reference one another cannot detect each other's names; their normalized names must remain distinct.

The generator avoids reflection for locating and applying entity configurations. Native AOT and trimming support for the full application also depends on EF Core, the provider, and the application's model.

If one `DbContext` type uses multiple providers in the same process, configure an `IModelCacheKeyFactory` so the model cache key includes the provider key, or use a separate context type for each provider. EF Core's default model cache is keyed by context type.

## Diagnostics

| ID | Cause |
| --- | --- |
| EFR001 | A key or namespace is null, empty, whitespace-only, or a key is duplicated. |
| EFR002 | A configuration class cannot be constructed directly. |
| EFR003 | Multiple configurations exist for the same entity in the same layer. |
| EFR004 | An EF Core reference is missing. |

## Build, test, and pack

```shell
dotnet build EFCore.ProviderRouter.slnx
dotnet test EFCore.ProviderRouter.slnx
dotnet pack src/EFCore.ProviderRouter.Toolkit -c Release
dotnet run --project samples/ProviderRouter.Sample -- mssql
dotnet run --project samples/ProviderRouter.Sample -- pgsql
```

The generator targets `netstandard2.0` and uses Roslyn 4.14; the compiler host must provide Roslyn 4.14 or later. Tests use .NET 10 and EF Core 10, compile the generated code, and execute it against a real `ModelBuilder`.

The sample uses a project analyzer reference: `mssql` prints `sqlserver`, and `pgsql` prints `base`.

Design reference: [Roslyn Incremental Generators Cookbook](https://github.com/dotnet/roslyn/blob/main/docs/features/incremental-generators.cookbook.md).
