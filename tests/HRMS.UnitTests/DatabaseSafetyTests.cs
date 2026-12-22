using HRMS.DbMigrator;
using HRMS.Infrastructure.Database;
using Microsoft.Extensions.Configuration;

namespace HRMS.UnitTests;

public sealed class DatabaseSafetyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Server=localhost;Database=master;Integrated Security=True")]
    [InlineData("Server=localhost;Database=Payroll_Production;Integrated Security=True")]
    [InlineData("not a connection string")]
    public void MigratorRejectsMissingMalformedOrUnapprovedTargets(string? value)
    {
        Assert.False(MigrationTarget.IsAllowed(value));
    }

    [Theory]
    [InlineData("SparklingGlamHrms_Development")]
    [InlineData("SparklingGlamHrms_Tests")]
    public void MigratorAcceptsExplicitFoundationDatabases(string name)
    {
        Assert.True(MigrationTarget.IsAllowed($"Server=localhost;Database={name};Integrated Security=True"));
    }

    [Theory]
    [InlineData("Payroll_Production", "Payroll_Production", true)]
    [InlineData("Payroll_Production", "payroll_production", false)]
    [InlineData("Payroll_Production", "Other", false)]
    [InlineData("master", "master", false)]
    public void MigratorNeedsOtherDatabasesNamedTwice(string database, string confirmed, bool allowed)
    {
        Assert.Equal(allowed, MigrationTarget.IsAllowed($"Server=db;Database={database};User Id=migrator;Password=x", confirmed));
    }

    [Fact]
    public async Task UnconfiguredDatabaseReadinessFailsWithoutOpeningConnection()
    {
        var configuration = new ConfigurationBuilder().Build();
        var factory = new SqlConnectionFactory(configuration);
        Assert.False(factory.IsConfigured);
        Assert.False(await new DatabaseReadiness(factory).CheckAsync(CancellationToken.None));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.OpenAsync(CancellationToken.None));
        Assert.Equal("Database connection is not configured.", error.Message);
    }
}
