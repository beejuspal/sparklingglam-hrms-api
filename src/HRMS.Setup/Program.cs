using System.Net.Mail;
using Dapper;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.EmployeeAdministration;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

if (args.Length != 1 || args[0] is not ("--bootstrap" or "--set-eligibility" or "--set-manager"))
{
    Console.Error.WriteLine("Usage: HRMS.Setup --bootstrap | --set-eligibility | --set-manager. Operator-only setup. To bootstrap a database other than development, set HRMS_MIGRATION_DATABASE to its exact name.");
    return 2;
}
try
{
    var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    var settings = configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>();
    var connectionString = configuration.GetConnectionString("Migrations");
    var target = new SqlConnectionStringBuilder(connectionString ?? "");
    // Creating the first administrator elsewhere (production) needs the database named a second time and the organization id.
    // Every other operation stays limited to the local development database.
    var confirmed = args[0] == "--bootstrap" && target.InitialCatalog.Length > 0 &&
        string.Equals(target.InitialCatalog, configuration["HRMS_MIGRATION_DATABASE"], StringComparison.Ordinal) &&
        !new[] { "master", "model", "msdb", "tempdb" }.Contains(target.InitialCatalog, StringComparer.OrdinalIgnoreCase);
    var local = target.InitialCatalog == "SparklingGlamHrms_Development" &&
        target.DataSource.Equals("DESKTOP-TRTIUPB", StringComparison.OrdinalIgnoreCase) && settings?.IsValid() == true;
    if (settings is null || settings.OrganizationId == Guid.Empty || !(confirmed || local))
        throw new InvalidOperationException("Local operator configuration is missing or invalid.");
    var email = configuration[args[0] == "--set-manager" ? "HRMS_EMPLOYEE_EMAIL" : "HRMS_BOOTSTRAP_EMAIL"]?.Trim() ?? "";
    var address = new MailAddress(email);
    if (address.Address != email || email.Length > 320) throw new InvalidOperationException("A valid mailbox is required.");
    var normalized = email.ToUpperInvariant();
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync();
    await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
    var organization = settings.OrganizationId;
    if (args[0] == "--set-manager")
    {
        if (!bool.TryParse(configuration["HRMS_MANAGER_ENABLED"], out var enabled)) throw new InvalidOperationException("Specify manager assignment explicitly.");
        var changed = await ManagerRoleOperator.ApplyAsync(connection, transaction, organization, normalized, enabled, DateTime.UtcNow, CancellationToken.None);
        await transaction.CommitAsync();
        Console.WriteLine(changed ? "Manager assignment updated; existing sessions and pending codes revoked." : "Manager assignment already matches the requested state.");
        return 0;
    }
    if (args[0] == "--set-eligibility")
    {
        if (!bool.TryParse(configuration["HRMS_ACCOUNT_ELIGIBLE"], out var eligible)) throw new InvalidOperationException("Specify account eligibility explicitly.");
        var changed = await connection.ExecuteAsync("""
            UPDATE auth.Users WITH (UPDLOCK) SET IsEmploymentEligible=@Eligible,
              Status=CASE WHEN @Eligible=1 THEN 'Active' ELSE 'Inactive' END,
              SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME()
            WHERE OrganizationId=@Organization AND NormalizedEmail=@Email;
            UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='eligibility-changed'
            FROM auth.UserSessions s JOIN auth.Users u ON u.Id=s.UserId AND u.OrganizationId=s.OrganizationId
            WHERE u.OrganizationId=@Organization AND u.NormalizedEmail=@Email AND s.RevokedAtUtc IS NULL;
            UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME()
            FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.Id=t.UserSessionId AND s.OrganizationId=t.OrganizationId
            JOIN auth.Users u ON u.Id=s.UserId AND u.OrganizationId=s.OrganizationId
            WHERE u.OrganizationId=@Organization AND u.NormalizedEmail=@Email AND t.Status='Active';
            INSERT auth.AuthenticationAuditLogs(Id,OrganizationId,UserId,Action,Outcome,CorrelationId)
            SELECT NEWID(),@Organization,u.Id,'OperatorEligibilityChanged',CASE WHEN @Eligible=1 THEN 'Activated' ELSE 'Deactivated' END,@Correlation
            FROM auth.Users u WHERE u.OrganizationId=@Organization AND u.NormalizedEmail=@Email;
            """, new { Organization = organization, Email = normalized, Eligible = eligible, Correlation = Guid.NewGuid().ToString("N") }, transaction);
        if (changed == 0) throw new InvalidOperationException("The target account is unavailable.");
        await transaction.CommitAsync();
        Console.WriteLine("Account eligibility updated; existing sessions revoked.");
        return 0;
    }
    var code = configuration["HRMS_ORGANIZATION_CODE"] ?? "";
    var name = configuration["HRMS_ORGANIZATION_NAME"] ?? "";
    if (code.Length is < 1 or > 40 || name.Length is < 1 or > 200) throw new InvalidOperationException("Organization identity is required.");
    var existing = await connection.QuerySingleOrDefaultAsync<Guid?>("SELECT Id FROM org.Organizations WITH (UPDLOCK,HOLDLOCK) WHERE Code=@Code;", new { Code = code }, transaction);
    if (existing.HasValue && existing.Value != organization) throw new InvalidOperationException("Organization configuration does not match the existing organization.");
    if (!existing.HasValue)
        await connection.ExecuteAsync("""
            INSERT org.Organizations(Id,Code,Name,TimeZoneId,Currency,Status)
            VALUES(@Organization,@Code,@Name,'Asia/Kathmandu','NPR','Active');
            """, new { Organization = organization, Code = code, Name = name }, transaction);
    var roleCodes = new[] { "SuperAdmin", "AdminHR", "Manager", "Finance", "Employee" };
    foreach (var role in roleCodes)
        await connection.ExecuteAsync("""
            IF NOT EXISTS(SELECT 1 FROM auth.Roles WHERE OrganizationId=@Organization AND Code=@Role)
              INSERT auth.Roles(Id,OrganizationId,Code,Name,IsSystem) VALUES(NEWID(),@Organization,@Role,@Role,1);
            """, new { Organization = organization, Role = role }, transaction);
    var user = await connection.QuerySingleOrDefaultAsync<Guid?>("SELECT Id FROM auth.Users WITH(UPDLOCK,HOLDLOCK) WHERE OrganizationId=@Organization AND NormalizedEmail=@Email;",
        new { Organization = organization, Email = normalized }, transaction);
    if (user.HasValue)
    {
        var intendedAdmin = await connection.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM auth.Users u JOIN auth.UserRoles ur ON ur.UserId=u.Id AND ur.OrganizationId=u.OrganizationId
            JOIN auth.Roles r ON r.Id=ur.RoleId AND r.OrganizationId=ur.OrganizationId
            WHERE u.OrganizationId=@Organization AND u.Id=@User AND u.AccountKind='Administrator' AND r.Code='SuperAdmin';
            """, new { Organization = organization, User = user }, transaction);
        if (intendedAdmin != 1) throw new InvalidOperationException("Bootstrap cannot elevate an existing account.");
    }
    else
    {
        var priorAdmin = await connection.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.Roles r ON r.Id=ur.RoleId AND r.OrganizationId=ur.OrganizationId
            WHERE ur.OrganizationId=@Organization AND r.Code='SuperAdmin';
            """, new { Organization = organization }, transaction);
        if (priorAdmin != 0) throw new InvalidOperationException("Initial administrator already exists; use an approved administration workflow.");
    }
    if (!user.HasValue)
    {
        user = Guid.NewGuid();
        await connection.ExecuteAsync("""
            INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible)
            VALUES(@User,@Organization,@Email,@Normalized,'Administrator','Administrator','Active',1);
            """, new { User = user, Organization = organization, Email = email, Normalized = normalized }, transaction);
    }
    // Bootstrap does not reactivate an existing account. Role grants match migrations 0014, 0015, 0017 and 0018 so a fresh database gets
    // leave settings, salary and payroll access: SuperAdmin and AdminHR approve payroll; Finance prepares it but cannot approve.
    await connection.ExecuteAsync("""
        DECLARE @Affected TABLE (UserId uniqueidentifier PRIMARY KEY);
        DECLARE @ChangedRoles TABLE (RoleId uniqueidentifier);
        INSERT auth.UserRoles(OrganizationId,UserId,RoleId)
        OUTPUT inserted.UserId INTO @Affected
        SELECT @Organization,@User,r.Id FROM auth.Roles r WHERE r.OrganizationId=@Organization AND r.Code='SuperAdmin'
        AND NOT EXISTS(SELECT 1 FROM auth.UserRoles ur WHERE ur.OrganizationId=@Organization AND ur.UserId=@User AND ur.RoleId=r.Id);
        INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
        OUTPUT inserted.RoleId INTO @ChangedRoles
        SELECT @Organization,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
        WHERE r.OrganizationId=@Organization AND
          ((r.Code='SuperAdmin' AND p.Code IN ('auth.permissions.manage','auth.sessions.manage','auditlogs.view','reports.view','users.manage'))
           OR (r.Code IN ('SuperAdmin','AdminHR') AND p.Code IN ('employees.read','employees.create','employees.update','attendance.read.own','attendance.read.all','attendance.correction.approve','attendance.correction.manage','scheduling.manage','holiday.manage','leave.read.all','leave.request.manage','leave.request.approve'))
           OR (r.Code IN ('SuperAdmin','AdminHR') AND p.Code IN ('leave.manage','salary.manage','payroll.approve'))
           OR (r.Code='Finance' AND p.Code IN ('salary.manage','salary.read.own'))
           OR (r.Code IN ('Employee','Manager','AdminHR') AND p.Code='salary.read.own')
           OR (r.Code='Employee' AND p.Code IN ('employees.read.own','attendance.read.own','attendance.write.own','attendance.correction.create','holiday.select.own','leave.read.own','leave.request.create'))
           OR (r.Code='Manager' AND p.Code IN ('employees.read.own','employees.read.team','attendance.read.own','attendance.read.team','leave.request.approve','attendance.correction.approve','holiday.select.own','leave.read.own','leave.read.team','leave.request.create')))
          AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=@Organization AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
        INSERT @Affected(UserId) SELECT DISTINCT ur.UserId FROM auth.UserRoles ur
        WHERE ur.OrganizationId=@Organization AND EXISTS(SELECT 1 FROM @ChangedRoles r WHERE r.RoleId=ur.RoleId)
          AND NOT EXISTS(SELECT 1 FROM @Affected a WHERE a.UserId=ur.UserId);
        UPDATE u SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME()
        FROM auth.Users u JOIN @Affected a ON a.UserId=u.Id WHERE u.OrganizationId=@Organization;
        UPDATE s SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='operator-role-change'
        FROM auth.UserSessions s JOIN @Affected a ON a.UserId=s.UserId WHERE s.OrganizationId=@Organization AND s.RevokedAtUtc IS NULL;
        UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME()
        FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.Id=t.UserSessionId AND s.OrganizationId=t.OrganizationId
        JOIN @Affected a ON a.UserId=s.UserId WHERE t.OrganizationId=@Organization AND t.Status='Active';
        INSERT auth.AuthenticationAuditLogs(Id,OrganizationId,UserId,Action,Outcome,CorrelationId)
        VALUES(NEWID(),@Organization,@User,'OperatorBootstrap','Completed',@Correlation);
        """, new { Organization = organization, User = user, Correlation = Guid.NewGuid().ToString("N") }, transaction);
    await transaction.CommitAsync();
    Console.WriteLine("Organization and initial administrator provisioned. No password or public registration was created.");
    return 0;
}
catch (Exception)
{
    Console.Error.WriteLine("Operator setup failed. Check the target, input and migration state; sensitive diagnostics were withheld.");
    return 1;
}
