using DbUp;
using DbUp.Engine;

namespace HRMS.DbMigrator;

public static class MigrationRunner
{
    public static UpgradeEngine Build(string connectionString)
    {
        if (!MigrationTarget.IsAllowed(connectionString))
        {
            throw new ArgumentException("Migration target is not approved.", nameof(connectionString));
        }
        return DeployChanges.To.SqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(typeof(MigrationRunner).Assembly)
            .WithTransactionPerScript()
            .JournalToSqlTable("dbo", "SchemaVersions")
            .LogToNowhere()
            .Build();
    }
}
