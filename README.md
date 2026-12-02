# EFCore.ProviderRouter.Toolkit

An incremental source generator that routes `IEntityTypeConfiguration<TEntity>` implementations by provider key. It generates direct constructor calls and `ModelBuilder.ApplyConfiguration<TEntity>` calls, so configuration discovery and application do not use runtime assembly scanning or reflection.

## Agent skill

Install the [EF Core Provider Router agent skill](skills/efcore-provider-router/SKILL.md) from your consuming project directory to give AI coding agents guidance on integrating the analyzer, registering provider-specific configurations, handling model caching, and troubleshooting diagnostics.

```sh
npx skills add nkchinh/efcore-provider-router --skill efcore-provider-router
```

The [skills CLI](https://github.com/vercel-labs/skills) requires Node.js/npm and prompts you to select supported coding agents. This installs agent instructions only; install the NuGet package or add the analyzer project reference separately as described in [Usage](#usage).

## Compatibility

The analyzer targets `netstandard2.0` and references Roslyn 4.8.0. Use a compiler host with Roslyn 4.8 or later (including .NET SDK 8.0.100 or later). The consuming application's target framework and the compiler host version are separate requirements. The test and sample projects target .NET 8 / EF Core 8 and .NET 10 / EF Core 10.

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

Register configuration namespaces in application order (shared layers first, provider layers last):

```csharp
using EFCore.ProviderRouter.Toolkit;

[assembly: EntityTypeConfigurations("mssql", "Infrastructure.Data.Base", "Infrastructure.Data.SqlServer")]
[assembly: EntityTypeConfigurations("pgsql", "Infrastructure.Data.Base", "Infrastructure.Data.PostgreSQL")]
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

- The generator examines classes in the current assembly within each registered namespace and all its descendant namespaces, Namespace boundaries are respected: `App.Sql` includes `App.Sql.Entities` but excludes `App.SqlOther`. Referenced assemblies are not scanned. Register semantic namespace names without C# keyword escapes: use `App.class` for a namespace declared as `App.@class`.
- The attribute accepts a provider key and `params string[] configurationNamespaces`. Supply at least one distinct, nonempty namespace. Independent configurations are applied in namespace argument order. A later derived configuration replaces its ancestors for the same entity, including indirect and generic inheritance; ancestors are not instantiated separately. The derived configuration controls whether to call `base.Configure(builder)`.
- If registered namespaces overlap, the most specific registered namespace owns the configuration, regardless of argument order. Each configuration belongs to one layer per provider registration.
- Inherited interfaces, closed generic base classes, accessible nested classes, internal classes, and classes configuring multiple entities are supported.
- Abstract classes and open generic templates (including classes nested in generic containers) are ignored. Closed, non-generic subclasses of generic templates are discovered normally. A selected concrete configuration must have no open type parameters and must be constructible from generated code with a parameterless constructor. Required members must be covered by a constructor marked with `SetsRequiredMembers`.
- Within a layer, an inheritance chain selects only its most derived concrete configuration. Multiple independent configurations or inheritance branches for the same entity produce a build diagnostic, including configurations in different descendant namespaces. File order does not resolve ambiguity.
- The generated extension is `Apply{AssemblyName}ConfigurationsForProvider` in `Microsoft.EntityFrameworkCore` and returns `void`. Separators such as `.`, `-`, and `_`, and other characters that are not valid C# identifier parts, are removed from the assembly name. The containing class is `ProviderModelBuilderExtensions{AssemblyName}`. If that class name already exists in the current assembly or a referenced assembly, the generator appends the first available number (`1`, `2`, ...), for example `ApplySalesData1ConfigurationsForProvider`. No number is added when the name is available. Independently compiled assemblies that do not reference one another cannot detect each other's names; their normalized names must remain distinct.

The generator avoids reflection for locating and applying entity configurations. Native AOT and trimming support for the full application also depends on EF Core, the provider, and the application's model.

If one `DbContext` type uses multiple providers in the same process, configure an `IModelCacheKeyFactory` so the model cache key includes the provider key, or use a separate context type for each provider. EF Core's default model cache is keyed by context type.

## Diagnostics

| ID | Cause |
| --- | --- |
| EFR001 | A key or namespace is null, empty, or whitespace-only; no namespaces are supplied; a key or a namespace within one registration is duplicated. |
| EFR002 | A configuration class cannot be constructed directly. |
| EFR003 | Multiple configurations exist for the same entity in the same layer. |
| EFR004 | An EF Core reference is missing. |

## Build, test, and pack

With the .NET 10 SDK and both .NET 8 and .NET 10 runtimes installed:

```shell
dotnet build EFCore.ProviderRouter.slnx
dotnet test EFCore.ProviderRouter.slnx
dotnet pack src/EFCore.ProviderRouter.Toolkit -c Release
dotnet run --project samples/ProviderRouter.Sample -f net8.0 -- mssql
dotnet run --project samples/ProviderRouter.Sample -f net10.0 -- pgsql
```

With only the .NET 8 SDK, build projects directly because the SDK does not support the `.slnx` solution format. Set `RouterTargetFrameworks` to restrict the multi-targeted tests and sample to .NET 8:

```shell
dotnet test tests/EFCore.ProviderRouter.Toolkit.Tests -p:RouterTargetFrameworks=net8.0
dotnet run --project samples/ProviderRouter.Sample -f net8.0 -p:RouterTargetFrameworks=net8.0 -- mssql
dotnet run --project samples/ProviderRouter.Sample -f net8.0 -p:RouterTargetFrameworks=net8.0 -- pgsql
dotnet pack src/EFCore.ProviderRouter.Toolkit -c Release
```

Tests compile the generated code using Roslyn 4.8 / C# 12 and execute it against a real `ModelBuilder` on each target framework. The generator itself uses C# 12 and targets `netstandard2.0`.

The sample uses a project analyzer reference: `mssql` prints `sqlserver`, and `pgsql` prints `base`.

Design reference: [Roslyn Incremental Generators Cookbook](https://github.com/dotnet/roslyn/blob/main/docs/features/incremental-generators.cookbook.md).

## CI and NuGet releases

The existing Build and test workflow checks compatibility on .NET 8 and .NET 10 on pushes to `main` and pull requests. The release workflow builds, tests and verifies sample routing on both target frameworks before publishing.

To publish a new version of [EFCore.ProviderRouter.Toolkit](https://www.nuget.org/packages/EFCore.ProviderRouter.Toolkit), first merge the intended release changes into `main` and choose an unused NuGet version. For example, if `1.2.3` is not already published:

```sh
git switch main
git pull --ff-only
git tag v1.2.3
git push origin v1.2.3
```

Prerelease tags such as `v1.2.3-beta.1` are supported. The publish workflow derives the package version from the tag, builds and tests the solution, packs only the toolkit project, and publishes the resulting package to NuGet.org.

Publishing uses NuGet Trusted Publishing (OIDC), with repository `nkchinh/efcore-provider-router`, workflow `publish.yml`, environment `nuget`, and package scope `EFCore.ProviderRouter.Toolkit`. The GitHub environment requires the `NUGET_USER` secret containing the NuGet username. No long-lived NuGet API key is required. Restrict release tag creation to trusted maintainers and consider environment approval rules.

Monitor the release in the [Actions tab](https://github.com/nkchinh/efcore-provider-router/actions). Published versions cannot be overwritten; choose a new version for subsequent releases.
