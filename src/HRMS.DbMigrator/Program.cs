using System.Reflection;
using HRMS.DbMigrator;

var assembly = Assembly.GetExecutingAssembly();
if (args.Length == 1 && args[0] == "--plan")
{
    foreach (var name in assembly.GetManifestResourceNames().Where(name => name.EndsWith(".sql", StringComparison.Ordinal)).Order())
    {
        Console.WriteLine(name);
    }
    Console.WriteLine("Offline manifest only. No database connection or pending-script comparison was performed.");
    return 0;
}
if (args.Length != 1 || args[0] != "--apply")
{
    Console.Error.WriteLine("Usage: HRMS.DbMigrator --plan | --apply. Databases must already exist.");
    return 2;
}
var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Migrations");
var confirmedDatabase = Environment.GetEnvironmentVariable("HRMS_MIGRATION_DATABASE");
if (!MigrationTarget.IsAllowed(connectionString, confirmedDatabase))
{
    Console.Error.WriteLine("Migration target missing or unsafe. For any database other than development or test, set HRMS_MIGRATION_DATABASE to its exact name. System databases are forbidden.");
    return 2;
}
try
{
    Console.WriteLine($"Applying migrations to database {new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString).InitialCatalog}.");
    var upgrader = MigrationRunner.Build(connectionString!, confirmedDatabase);
    var result = upgrader.PerformUpgrade();
    Console.WriteLine(result.Successful ? "Migrations completed successfully." : "Migration failed. Configuration and SQL exception details have been withheld.");
    return result.Successful ? 0 : 1;
}
catch (Exception)
{
    Console.Error.WriteLine("Migration failed. Configuration and SQL exception details have been withheld.");
    return 1;
}
