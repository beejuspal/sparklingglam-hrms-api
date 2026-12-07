using Microsoft.Data.SqlClient;

namespace HRMS.DbMigrator;

public static class MigrationTarget
{
    public static bool IsAllowed(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }
        try
        {
            var parsed = new SqlConnectionStringBuilder(connectionString);
            return parsed.InitialCatalog is "SparklingGlamHrms_Development" or "SparklingGlamHrms_Tests";
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
