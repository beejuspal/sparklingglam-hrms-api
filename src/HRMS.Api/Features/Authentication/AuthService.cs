using System.Data.Common;
using System.Net.Mail;
using System.Security.Cryptography;
using Dapper;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Authentication;

public sealed class AuthService(SqlConnectionFactory connections, IOptions<AuthOptions> options, AuthCrypto crypto, JwtTokens tokens, TimeProvider clock)
{
    private AuthOptions Settings => options.Value;
    private Guid OrganizationId => Settings.OrganizationId;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static CommandDefinition Command(string sql, object? parameters, DbTransaction? transaction, CancellationToken ct) =>
        new(sql, parameters, transaction, commandTimeout: 10, cancellationToken: ct);

    public static string? NormalizeEmail(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 320 || input.Any(char.IsControl)) return null;
        var value = input.Trim();
        if (!MailAddress.TryCreate(value, out var address) || address.Address != value || !value.Contains('@')) return null;
        // Organization mailbox identifiers are deliberately case-insensitive. Never strip dots or plus suffixes.
        return value.ToUpperInvariant();
    }

    private async Task LockIdentityAsync(SqlConnection connection, DbTransaction tx, byte[] key, CancellationToken ct)
    {
        var result = await connection.ExecuteScalarAsync<int>(Command("""
            DECLARE @Result int;
            EXEC @Result=sys.sp_getapplock @Resource=@Resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
            SELECT @Result;
            """, new { Resource = $"hrms-auth:{OrganizationId:N}:{Convert.ToHexString(key)}" }, tx, ct));
        if (result < 0) throw new TimeoutException("Authentication concurrency gate unavailable.");
    }

    private async Task<UserRow?> FindUserAsync(SqlConnection connection, DbTransaction? tx, Guid? userId, string? email, CancellationToken ct)
    {
        var user = await connection.QuerySingleOrDefaultAsync<UserRow>(Command("""
            SELECT u.Id,u.OrganizationId,u.EmployeeId,u.Email,u.DisplayName,u.Status,u.IsEmploymentEligible,u.SecurityVersion,o.Status AS OrganizationStatus,
                o.TimeZoneId,e.Status AS EmploymentStatus,e.JoiningDate,e.LeavingDate
            FROM auth.Users u WITH (UPDLOCK) JOIN org.Organizations o ON o.Id=u.OrganizationId
            LEFT JOIN people.Employees e ON e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.UserId=u.Id
            WHERE u.OrganizationId=@OrganizationId AND ((@UserId IS NOT NULL AND u.Id=@UserId) OR (@UserId IS NULL AND u.NormalizedEmail=@Email));
            """, new { OrganizationId, UserId = userId, Email = email }, tx, ct));
        if (user?.EmployeeId is not null)
            user.IsEmploymentEligible &= EmploymentEligibility.IsEligible(Now, user.TimeZoneId, user.EmploymentStatus, user.JoiningDate, user.LeavingDate);
        return user;
    }

    private async Task<bool> TakeBudgetAsync(SqlConnection connection, DbTransaction tx, byte[] identityKey, string kind, int limit, CancellationToken ct)
    {
        var now = Now;
        var count = await connection.ExecuteScalarAsync<int>(Command("""
            SELECT COUNT(*) FROM auth.AuthRateLimitEvents WHERE OrganizationId=@OrganizationId AND IdentityKey=@IdentityKey AND EventType=@Kind AND OccurredAtUtc>@Since;
            """, new { OrganizationId, IdentityKey = identityKey, Kind = kind, Since = now.AddSeconds(-Settings.RequestWindowSeconds) }, tx, ct));
        if (count >= limit) return false;
        await connection.ExecuteAsync(Command("""
            INSERT auth.AuthRateLimitEvents(Id,OrganizationId,IdentityKey,EventType,OccurredAtUtc) VALUES(@Id,@OrganizationId,@IdentityKey,@Kind,@Now);
            """, new { Id = Guid.NewGuid(), OrganizationId, IdentityKey = identityKey, Kind = kind, Now = now }, tx, ct));
        return true;
    }

    public async Task<OtpOutcome> RequestAsync(string email, string browserContext, string correlationId, CancellationToken ct)
    {
        var normalized = NormalizeEmail(email);
        if (normalized is null) return new(AuthFailure.Invalid);
        var key = crypto.HashIdentity(normalized);
        await using var connection = await connections.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await LockIdentityAsync(connection, tx, key, ct);
        var user = await FindUserAsync(connection, tx, null, normalized, ct);
        var outcome = await CreateChallengeAsync(connection, tx, user, key, browserContext, correlationId, ct);
        await tx.CommitAsync(ct);
        return outcome;
    }

    public async Task<OtpOutcome> ResendAsync(Guid challengeId, string browserContext, string correlationId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        // Only immutable identity/context data is read before acquiring the identity gate.
        var original = await ReadOtpAsync(connection, null, challengeId, ct);
        if (original is null || !CryptographicOperations.FixedTimeEquals(original.BrowserContextHash, AuthCrypto.HashBrowserContext(browserContext)))
            return new(AuthFailure.Invalid);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await LockIdentityAsync(connection, tx, original.IdentityKey, ct);
        var user = original.UserId is Guid id ? await FindUserAsync(connection, tx, id, null, ct) : null;
        var current = await ReadOtpAsync(connection, tx, challengeId, ct);
        if (current is null || current.Status != "Active") return new(AuthFailure.Invalid);
        var outcome = await CreateChallengeAsync(connection, tx, user, original.IdentityKey, browserContext, correlationId, ct);
        await tx.CommitAsync(ct);
        return outcome;
    }

    private async Task<OtpOutcome> CreateChallengeAsync(SqlConnection connection, DbTransaction tx, UserRow? user, byte[] key, string context, string correlationId, CancellationToken ct)
    {
        var now = Now;
        var latest = await connection.ExecuteScalarAsync<DateTime?>(Command("""
            SELECT MAX(OccurredAtUtc) FROM auth.AuthRateLimitEvents WHERE OrganizationId=@OrganizationId AND IdentityKey=@Key AND EventType='Request';
            """, new { OrganizationId, Key = key }, tx, ct));
        if (latest?.AddSeconds(Settings.ResendCooldownSeconds) > now) return new(AuthFailure.Throttled);
        if (!await TakeBudgetAsync(connection, tx, key, "Request", Settings.MaxOtpRequests, ct)) return new(AuthFailure.Throttled);
        var id = Guid.NewGuid();
        var code = crypto.GenerateOtp();
        var expires = now.AddSeconds(Settings.OtpLifetimeSeconds);
        var eligibleUserId = user?.Eligible == true ? user.Id : (Guid?)null;
        await connection.ExecuteAsync(Command("""
            UPDATE auth.LoginOtps SET Status='Invalidated',InvalidatedAtUtc=@Now
            WHERE OrganizationId=@OrganizationId AND IdentityKey=@Key AND Status='Active';
            UPDATE d SET Status='Cancelled',EncryptedPayload=NULL,LeaseOwner=NULL,LeaseUntilUtc=NULL
            FROM auth.AuthEmailDispatches d JOIN auth.LoginOtps o ON o.Id=d.LoginOtpId AND o.OrganizationId=d.OrganizationId
            WHERE o.OrganizationId=@OrganizationId AND o.IdentityKey=@Key AND o.Status='Invalidated' AND d.Status IN ('Pending','Leased');
            INSERT auth.LoginOtps(Id,OrganizationId,UserId,IdentityKey,BrowserContextHash,Purpose,CodeHmac,HmacKeyVersion,Status,ExpiresAtUtc,MaxAttempts,CreatedAtUtc)
            VALUES(@Id,@OrganizationId,@UserId,@Key,@Context,'Login',@Digest,@KeyVersion,'Active',@Expires,@MaxAttempts,@Now);
            """, new
        {
            Id = id,
            OrganizationId,
            UserId = eligibleUserId,
            Key = key,
            Context = AuthCrypto.HashBrowserContext(context),
            Digest = crypto.HashOtp(OrganizationId, eligibleUserId ?? Guid.Empty, id, "Login", code),
            KeyVersion = Settings.CurrentOtpKeyId,
            Expires = expires,
            Settings.MaxOtpAttempts,
            MaxAttempts = Settings.MaxOtpAttempts,
            Now = now
        }, tx, ct));
        // Match encryption/database work for synthetic challenges, but never retain or deliver their payload.
        var payload = crypto.EncryptEmail(new AuthEmailPayload(id, eligibleUserId is null ? "unavailable@example.invalid" : user!.Email, code, expires));
        await connection.ExecuteAsync(Command("""
            INSERT auth.AuthEmailDispatches(Id,OrganizationId,LoginOtpId,EncryptedPayload,EncryptionKeyVersion,Status,ExpiresAtUtc,NextAttemptAtUtc)
            VALUES(@Id,@OrganizationId,@ChallengeId,@Payload,@KeyVersion,@Status,@Expires,@Now);
            """, new
        {
            Id = Guid.NewGuid(),
            OrganizationId,
            ChallengeId = id,
            Payload = eligibleUserId is null ? null : payload,
            KeyVersion = Settings.CurrentEmailKeyId,
            Status = eligibleUserId is null ? "Cancelled" : "Pending",
            Expires = expires,
            Now = now
        }, tx, ct));
        await AuditAsync(connection, tx, eligibleUserId, null, key, "OtpRequested", "Accepted", correlationId, ct);
        return new(AuthFailure.None, new(id, Settings.OtpLifetimeSeconds, Settings.ResendCooldownSeconds, "If your account is eligible, a sign-in code will be emailed."));
    }

    private Task<OtpRow?> ReadOtpAsync(SqlConnection connection, DbTransaction? tx, Guid id, CancellationToken ct) =>
        connection.QuerySingleOrDefaultAsync<OtpRow>(Command("""
            SELECT Id,UserId,IdentityKey,BrowserContextHash,CodeHmac,HmacKeyVersion,Status,ExpiresAtUtc,AttemptCount,MaxAttempts
            FROM auth.LoginOtps WHERE OrganizationId=@OrganizationId AND Id=@Id;
            """, new { OrganizationId, Id = id }, tx, ct));

    public async Task<LoginOutcome> VerifyAsync(Guid challengeId, string code, string context, string device, string correlationId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var original = await ReadOtpAsync(connection, null, challengeId, ct);
        if (original is null || !CryptographicOperations.FixedTimeEquals(original.BrowserContextHash, AuthCrypto.HashBrowserContext(context)))
        {
            // Unknown challenges still perform keyed work; IP limiting applies before this service.
            _ = crypto.HashOtp(OrganizationId, Guid.Empty, challengeId, "Login", code);
            return new(AuthFailure.Invalid);
        }
        await using var tx = await connection.BeginTransactionAsync(ct);
        await LockIdentityAsync(connection, tx, original.IdentityKey, ct);
        var user = original.UserId is Guid id ? await FindUserAsync(connection, tx, id, null, ct) : null;
        var challenge = await ReadOtpAsync(connection, tx, challengeId, ct);
        if (!await TakeBudgetAsync(connection, tx, original.IdentityKey, "Verify", Settings.MaxAccountVerifyAttempts, ct))
        {
            await tx.CommitAsync(ct);
            return new(AuthFailure.Throttled);
        }
        var now = Now;
        var matches = challenge is not null && crypto.VerifyOtp(OrganizationId, challenge.UserId ?? Guid.Empty, challengeId, "Login", code, challenge.CodeHmac, challenge.HmacKeyVersion);
        if (challenge is null || challenge.Status != "Active" || challenge.ExpiresAtUtc <= now || challenge.AttemptCount >= challenge.MaxAttempts || !matches || user?.Eligible != true)
        {
            if (challenge?.Status == "Active")
                await connection.ExecuteAsync(Command("""
                    UPDATE auth.LoginOtps SET AttemptCount=CASE WHEN AttemptCount<MaxAttempts THEN AttemptCount+1 ELSE AttemptCount END,
                    Status=CASE WHEN ExpiresAtUtc<=@Now THEN 'Expired' WHEN AttemptCount+1>=MaxAttempts THEN 'Exhausted' ELSE Status END
                    WHERE OrganizationId=@OrganizationId AND Id=@Id AND Status='Active';
                    """, new { OrganizationId, Id = challengeId, Now = now }, tx, ct));
            await AuditAsync(connection, tx, user?.Id, null, original.IdentityKey, "OtpVerified", "Rejected", correlationId, ct);
            await tx.CommitAsync(ct); // Failure counts/audits deliberately persist.
            return new(AuthFailure.Invalid);
        }
        var sessionId = Guid.NewGuid();
        var refresh = AuthCrypto.NewSecret();
        var absolute = now.AddDays(Settings.SessionAbsoluteDays);
        var idle = Min(now.AddHours(Settings.SessionIdleHours), absolute);
        await connection.ExecuteAsync(Command("""
            UPDATE auth.LoginOtps SET Status='Consumed',ConsumedAtUtc=@Now WHERE OrganizationId=@OrganizationId AND Id=@Id AND Status='Active';
            UPDATE auth.AuthEmailDispatches SET Status='Cancelled',EncryptedPayload=NULL,LeaseOwner=NULL,LeaseUntilUtc=NULL
            WHERE OrganizationId=@OrganizationId AND LoginOtpId=@Id AND Status IN ('Pending','Leased');
            UPDATE auth.Users SET LastAuthenticatedAtUtc=@Now,UpdatedAtUtc=@Now WHERE OrganizationId=@OrganizationId AND Id=@UserId;
            INSERT auth.UserSessions(Id,OrganizationId,UserId,FamilyId,SecurityVersion,AuthMethod,AuthenticatedAtUtc,LastActivityAtUtc,IdleExpiresAtUtc,AbsoluteExpiresAtUtc,DeviceLabel,CreatedAtUtc)
            VALUES(@SessionId,@OrganizationId,@UserId,@SessionId,@SecurityVersion,'email-otp',@Now,@Now,@Idle,@Absolute,@Device,@Now);
            INSERT auth.RefreshTokens(Id,OrganizationId,UserSessionId,TokenHash,Status,ExpiresAtUtc,CreatedAtUtc)
            VALUES(@TokenId,@OrganizationId,@SessionId,@Hash,'Active',@Absolute,@Now);
            """, new
        {
            OrganizationId,
            Id = challengeId,
            Now = now,
            UserId = user.Id,
            SessionId = sessionId,
            user.SecurityVersion,
            Idle = idle,
            Absolute = absolute,
            Device = device[..Math.Min(device.Length, 200)],
            TokenId = Guid.NewGuid(),
            Hash = AuthCrypto.HashRefreshToken(refresh)
        }, tx, ct));
        var me = await LoadMeAsync(connection, tx, user, new SessionRow { Id = sessionId, AuthenticatedAtUtc = now, AbsoluteExpiresAtUtc = absolute, AuthMethod = "email-otp" }, ct);
        var access = tokens.Create(user.Id, OrganizationId, sessionId, user.SecurityVersion, now, absolute);
        await AuditAsync(connection, tx, user.Id, sessionId, null, "OtpVerified", "Accepted", correlationId, ct);
        await tx.CommitAsync(ct);
        return new(AuthFailure.None, me, access, refresh);
    }

    private static DateTime Min(DateTime left, DateTime right) => left < right ? left : right;

    private async Task<MeResponse> LoadMeAsync(SqlConnection connection, DbTransaction? tx, UserRow user, SessionRow session, CancellationToken ct)
    {
        var roles = (await connection.QueryAsync<string>(Command("""
            SELECT r.Code FROM auth.Roles r JOIN auth.UserRoles ur ON ur.RoleId=r.Id AND ur.OrganizationId=r.OrganizationId
            WHERE ur.OrganizationId=@OrganizationId AND ur.UserId=@UserId ORDER BY r.Code;
            """, new { OrganizationId, UserId = user.Id }, tx, ct))).ToArray();
        var permissions = (await connection.QueryAsync<string>(Command("""
            SELECT DISTINCT p.Code FROM auth.UserRoles ur
            JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
            JOIN auth.Permissions p ON p.Id=rp.PermissionId
            WHERE ur.OrganizationId=@OrganizationId AND ur.UserId=@UserId ORDER BY p.Code;
            """, new { OrganizationId, UserId = user.Id }, tx, ct))).ToArray();
        return new(user.Id, user.EmployeeId, user.DisplayName, user.Email, roles, permissions,
            new(session.Id, Utc(session.AuthenticatedAtUtc), Utc(session.AbsoluteExpiresAtUtc), session.AuthMethod));
    }

    private Task<SessionRow?> ReadSessionAsync(SqlConnection connection, DbTransaction? tx, Guid userId, Guid sessionId, CancellationToken ct) =>
        connection.QuerySingleOrDefaultAsync<SessionRow>(Command("""
            SELECT Id,UserId,SecurityVersion,AuthenticatedAtUtc,LastActivityAtUtc,IdleExpiresAtUtc,AbsoluteExpiresAtUtc,CreatedAtUtc,RevokedAtUtc,AuthMethod,DeviceLabel
            FROM auth.UserSessions WITH (UPDLOCK) WHERE OrganizationId=@OrganizationId AND Id=@Id AND UserId=@UserId;
            """, new { OrganizationId, Id = sessionId, UserId = userId }, tx, ct));

    private static bool Active(UserRow? user, SessionRow? session, DateTime now, long? securityVersion = null) =>
        user?.Eligible == true && session is not null && session.RevokedAtUtc is null && session.IdleExpiresAtUtc > now && session.AbsoluteExpiresAtUtc > now &&
        session.SecurityVersion == user.SecurityVersion && (securityVersion is null || securityVersion == user.SecurityVersion);

    public async Task<MeResponse?> GetMeAsync(Guid userId, Guid sessionId, long securityVersion, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var user = await FindUserAsync(connection, null, userId, null, ct);
        var session = await ReadSessionAsync(connection, null, userId, sessionId, ct);
        return Active(user, session, Now, securityVersion) ? await LoadMeAsync(connection, null, user!, session!, ct) : null;
    }

    public async Task<LoginOutcome> RefreshAsync(string refresh, string correlationId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var original = await connection.QuerySingleOrDefaultAsync<RefreshRow>(Command("""
            SELECT t.Id,t.UserSessionId,t.Status,t.ExpiresAtUtc,s.UserId FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.Id=t.UserSessionId AND s.OrganizationId=t.OrganizationId
            WHERE t.OrganizationId=@OrganizationId AND t.TokenHash=@Hash;
            """, new { OrganizationId, Hash = AuthCrypto.HashRefreshToken(refresh) }, null, ct));
        if (original is null) return new(AuthFailure.Invalid);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var user = await FindUserAsync(connection, tx, original.UserId, null, ct);
        var session = await ReadSessionAsync(connection, tx, original.UserId, original.UserSessionId, ct);
        var token = await connection.QuerySingleAsync<RefreshRow>(Command("""
            SELECT Id,UserSessionId,Status,ExpiresAtUtc FROM auth.RefreshTokens WITH (UPDLOCK)
            WHERE OrganizationId=@OrganizationId AND Id=@Id;
            """, new { OrganizationId, original.Id }, tx, ct));
        var now = Now;
        if (token.Status == "Rotated")
        {
            await RevokeAsync(connection, tx, original.UserId, original.UserSessionId, "RefreshReuse", ct);
            await AuditAsync(connection, tx, original.UserId, original.UserSessionId, null, "Refresh", "ReuseDetected", correlationId, ct);
            await tx.CommitAsync(ct);
            return new(AuthFailure.Invalid);
        }
        if (token.Status != "Active" || token.ExpiresAtUtc <= now || !Active(user, session, now))
        {
            await tx.CommitAsync(ct);
            return new(AuthFailure.Invalid);
        }
        var next = AuthCrypto.NewSecret();
        var nextId = Guid.NewGuid();
        await connection.ExecuteAsync(Command("""
            UPDATE auth.RefreshTokens SET Status='Rotated',RotatedAtUtc=@Now WHERE OrganizationId=@OrganizationId AND Id=@Id;
            INSERT auth.RefreshTokens(Id,OrganizationId,UserSessionId,TokenHash,Status,ExpiresAtUtc,CreatedAtUtc)
            VALUES(@NextId,@OrganizationId,@SessionId,@Hash,'Active',@Expires,@Now);
            UPDATE auth.RefreshTokens SET ReplacedByTokenId=@NextId WHERE OrganizationId=@OrganizationId AND Id=@Id;
            """, new { OrganizationId, token.Id, NextId = nextId, SessionId = session!.Id, Hash = AuthCrypto.HashRefreshToken(next), Expires = session.AbsoluteExpiresAtUtc, Now = now }, tx, ct));
        var me = await LoadMeAsync(connection, tx, user!, session!, ct);
        var access = tokens.Create(user!.Id, OrganizationId, session.Id, user.SecurityVersion, Utc(session.AuthenticatedAtUtc), Utc(session.AbsoluteExpiresAtUtc));
        await AuditAsync(connection, tx, user.Id, session.Id, null, "Refresh", "Rotated", correlationId, ct);
        await tx.CommitAsync(ct);
        return new(AuthFailure.None, me, access, next);
    }

    private async Task RevokeAsync(SqlConnection connection, DbTransaction tx, Guid userId, Guid? sessionId, string reason, CancellationToken ct)
    {
        await connection.ExecuteAsync(Command("""
            UPDATE auth.UserSessions SET RevokedAtUtc=COALESCE(RevokedAtUtc,@Now),RevocationReason=COALESCE(RevocationReason,@Reason)
            WHERE OrganizationId=@OrganizationId AND UserId=@UserId AND (@SessionId IS NULL OR Id=@SessionId);
            UPDATE t SET Status='Revoked',RevokedAtUtc=COALESCE(t.RevokedAtUtc,@Now)
            FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId
            WHERE s.OrganizationId=@OrganizationId AND s.UserId=@UserId AND (@SessionId IS NULL OR s.Id=@SessionId) AND t.Status='Active';
            """, new { OrganizationId, UserId = userId, SessionId = sessionId, Now = Now, Reason = reason }, tx, ct));
    }

    public async Task LogoutAsync(string? refresh, string correlationId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(refresh)) return;
        await using var connection = await connections.OpenAsync(ct);
        var token = await connection.QuerySingleOrDefaultAsync<RefreshRow>(Command("""
            SELECT t.Id,t.UserSessionId,s.UserId FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.Id=t.UserSessionId AND s.OrganizationId=t.OrganizationId
            WHERE t.OrganizationId=@OrganizationId AND t.TokenHash=@Hash;
            """, new { OrganizationId, Hash = AuthCrypto.HashRefreshToken(refresh) }, null, ct));
        if (token is null) return;
        await using var tx = await connection.BeginTransactionAsync(ct);
        _ = await FindUserAsync(connection, tx, token.UserId, null, ct);
        await RevokeAsync(connection, tx, token.UserId, token.UserSessionId, "Logout", ct);
        await AuditAsync(connection, tx, token.UserId, token.UserSessionId, null, "Logout", "Revoked", correlationId, ct);
        await tx.CommitAsync(ct);
    }

    public async Task LogoutAllAsync(Guid userId, string correlationId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        _ = await FindUserAsync(connection, tx, userId, null, ct);
        await connection.ExecuteAsync(Command("UPDATE auth.Users SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=@Now WHERE OrganizationId=@OrganizationId AND Id=@UserId;", new { OrganizationId, UserId = userId, Now = Now }, tx, ct));
        await RevokeAsync(connection, tx, userId, null, "LogoutAll", ct);
        await AuditAsync(connection, tx, userId, null, null, "LogoutAll", "Revoked", correlationId, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<SessionItem[]> SessionsAsync(Guid userId, Guid current, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<SessionRow>(Command("""
            SELECT TOP(100) Id,CreatedAtUtc,LastActivityAtUtc,AbsoluteExpiresAtUtc,DeviceLabel FROM auth.UserSessions
            WHERE OrganizationId=@OrganizationId AND UserId=@UserId AND RevokedAtUtc IS NULL AND AbsoluteExpiresAtUtc>@Now AND IdleExpiresAtUtc>@Now
            ORDER BY CreatedAtUtc DESC,Id;
            """, new { OrganizationId, UserId = userId, Now = Now }, null, ct));
        return rows.Select(row => new SessionItem(row.Id, row.Id == current, Utc(row.CreatedAtUtc), Utc(row.LastActivityAtUtc), Utc(row.AbsoluteExpiresAtUtc), row.DeviceLabel)).ToArray();
    }

    public async Task<bool> RevokeSessionAsync(Guid userId, Guid sessionId, string correlationId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        _ = await FindUserAsync(connection, tx, userId, null, ct);
        var session = await ReadSessionAsync(connection, tx, userId, sessionId, ct);
        if (session is null) return false;
        await RevokeAsync(connection, tx, userId, sessionId, "UserRevoked", ct);
        await AuditAsync(connection, tx, userId, sessionId, null, "SessionRevoked", "Revoked", correlationId, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> ActivityAsync(Guid userId, Guid sessionId, long securityVersion, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var user = await FindUserAsync(connection, tx, userId, null, ct);
        var session = await ReadSessionAsync(connection, tx, userId, sessionId, ct);
        var now = Now;
        if (!Active(user, session, now, securityVersion)) return false;
        if (session!.LastActivityAtUtc <= now.AddSeconds(-60))
            await connection.ExecuteAsync(Command("""
                UPDATE auth.UserSessions SET LastActivityAtUtc=@Now,IdleExpiresAtUtc=@Idle WHERE OrganizationId=@OrganizationId AND Id=@Id;
                """, new { OrganizationId, Id = sessionId, Now = now, Idle = Min(now.AddHours(Settings.SessionIdleHours), session.AbsoluteExpiresAtUtc) }, tx, ct));
        await tx.CommitAsync(ct);
        return true;
    }

    private Task<int> AuditAsync(SqlConnection connection, DbTransaction tx, Guid? userId, Guid? sessionId, byte[]? key, string action, string outcome, string correlationId, CancellationToken ct) =>
        connection.ExecuteAsync(Command("""
            INSERT auth.AuthenticationAuditLogs(Id,OrganizationId,UserId,UserSessionId,IdentityKey,Action,Outcome,CorrelationId)
            VALUES(@Id,@OrganizationId,@UserId,@SessionId,@Key,@Action,@Outcome,@CorrelationId);
            """, new { Id = Guid.NewGuid(), OrganizationId, UserId = userId, SessionId = sessionId, Key = key, Action = action, Outcome = outcome, CorrelationId = correlationId[..Math.Min(correlationId.Length, 64)] }, tx, ct));
}
