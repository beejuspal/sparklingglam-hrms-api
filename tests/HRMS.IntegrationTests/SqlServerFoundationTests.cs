using Dapper;
using HRMS.DbMigrator;
using Microsoft.Data.SqlClient;

namespace HRMS.IntegrationTests;

public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HRMS_TEST_CONNECTION_STRING")))
        {
            Skip = "SQL Server verification pending: manually create the dedicated test database and configure HRMS_TEST_CONNECTION_STRING.";
        }
    }
}

public sealed class SqlServerFoundationTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task DedicatedTestDatabaseAppliesMigrationsAndReplaysWithoutDuplicateScripts()
    {
        var value = Environment.GetEnvironmentVariable("HRMS_TEST_CONNECTION_STRING");
        var parsed = new SqlConnectionStringBuilder(value);
        Assert.Equal("SparklingGlamHrms_Tests", parsed.InitialCatalog);
        var first = MigrationRunner.Build(value!).PerformUpgrade();
        Assert.True(first.Successful, "First migration run failed; sensitive SQL diagnostics withheld.");
        var replay = MigrationRunner.Build(value!);
        Assert.Empty(replay.GetScriptsToExecute());
        var second = replay.PerformUpgrade();
        Assert.True(second.Successful, "Migration replay failed; sensitive SQL diagnostics withheld.");
        Assert.Empty(second.Scripts);
        await using var connection = new SqlConnection(value);
        await connection.OpenAsync();
        var count = await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.SchemaVersions WHERE ScriptName LIKE @Suffix;", new { Suffix = "%0001_OrganizationFoundation.sql" });
        Assert.Equal(1, count);
        var table = await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE s.name=@Schema AND t.name=@Table;", new { Schema = "org", Table = "Organizations" });
        Assert.Equal(1, table);
    }
}
