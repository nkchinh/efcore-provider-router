using EFCore.ProviderRouter.Toolkit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

[assembly: EntityTypeConfigurations("mssql", "Sample.SqlServer", "Sample.Base")]
[assembly: EntityTypeConfigurations("pgsql", "Sample.PostgreSql", "Sample.Base")]

var modelBuilder = new ModelBuilder();
var providerKey = args.Length == 0 ? "mssql" : args[0];
modelBuilder.ApplyProviderRouterSampleConfigurationsForProvider(providerKey);

var configuration = modelBuilder.Model
    .FindEntityType(typeof(Sample.Customer))?
    .FindAnnotation("configuration")?
    .Value;

Console.WriteLine(configuration ?? "No configuration");

namespace Sample
{
    public sealed class Customer
    {
        public int Id { get; set; }
    }
}

namespace Sample.Base
{
    public sealed class CustomerConfiguration : IEntityTypeConfiguration<Customer>
    {
        public void Configure(EntityTypeBuilder<Customer> builder) =>
            builder.HasAnnotation("configuration", "base");
    }
}

namespace Sample.SqlServer
{
    public sealed class CustomerConfiguration : IEntityTypeConfiguration<Customer>
    {
        public void Configure(EntityTypeBuilder<Customer> builder) =>
            builder.HasAnnotation("configuration", "sqlserver");
    }
}
