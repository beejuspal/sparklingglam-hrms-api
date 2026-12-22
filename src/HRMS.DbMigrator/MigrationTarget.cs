using Microsoft.Data.SqlClient;

namespace HRMS.DbMigrator;

public static class MigrationTarget
{
    /// <summary>
    /// Development and test databases are always allowed. Any other database, such as production, must be named
    /// a second time by the operator (HRMS_MIGRATION_DATABASE) so a wrong connection string alone cannot change it.
    /// </summary>
    public static bool IsAllowed(string? connectionString, string? confirmedDatabase = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }
        try
        {
            var parsed = new SqlConnectionStringBuilder(connectionString);
            var name = parsed.InitialCatalog;
            if (name is "SparklingGlamHrms_Development" or "SparklingGlamHrms_Tests") return true;
            return name.Length > 0 && string.Equals(name, confirmedDatabase, StringComparison.Ordinal) &&
                !new[] { "master", "model", "msdb", "tempdb" }.Contains(name, StringComparer.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
