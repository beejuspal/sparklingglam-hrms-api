using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using HRMS.Infrastructure.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace HRMS.Api.Features.Authentication;

public static class AuthRegistration
{
    public static IServiceCollection AddPasswordlessAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AuthOptions>().Bind(configuration.GetSection(AuthOptions.SectionName))
            .Validate(settings => settings.IsValid(), "Authentication configuration is missing or invalid. Secret values are withheld.").ValidateOnStart();
        // Configured origins replace the localhost defaults; plain binding would add to them.
        services.PostConfigure<AuthOptions>(settings =>
        {
            var configured = configuration.GetSection($"{AuthOptions.SectionName}:AllowedOrigins").Get<string[]>();
            if (configured is { Length: > 0 }) settings.AllowedOrigins = configured;
        });
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AuthCrypto>();
        services.AddSingleton<JwtTokens>();
        services.AddScoped<AuthService>();
        services.AddScoped<AuthRequestFilter>();
        services.AddCors(cors => cors.AddPolicy("BrowserAuth", policy => policy
            .WithOrigins((configuration.GetSection("Authentication:AllowedOrigins").Get<string[]>() ?? new AuthOptions().AllowedOrigins).Select(value => value.TrimEnd('/')).ToArray())
            .WithMethods("GET", "POST", "DELETE").WithHeaders("Content-Type", AuthHttp.CsrfHeader, "Idempotency-Key").AllowCredentials()));
        var protection = services.AddDataProtection().SetApplicationName("SparklingGlam.HRMS.Authentication");
        var keyPath = configuration[$"{AuthOptions.SectionName}:DataProtectionKeyPath"];
        if (!string.IsNullOrWhiteSpace(keyPath))
        {
            protection.PersistKeysToFileSystem(new DirectoryInfo(keyPath));
            if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
        }
        services.AddAntiforgery(settings =>
        {
            settings.HeaderName = AuthHttp.CsrfHeader;
            settings.Cookie.Name = "__Host-hrms-csrf";
            settings.Cookie.HttpOnly = true;
            settings.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            settings.Cookie.SameSite = SameSiteMode.Lax;
            settings.Cookie.Path = "/";
        });
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<IOptions<AuthOptions>>((jwt, configured) =>
        {
            var settings = configured.Value;
            jwt.MapInboundClaims = false;
            jwt.SaveToken = false;
            jwt.IncludeErrorDetails = false;
            jwt.TokenValidationParameters = new()
            {
                ValidateIssuer = true,
                ValidIssuer = settings.Issuer,
                ValidateAudience = true,
                ValidAudience = settings.Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Convert.FromBase64String(settings.JwtSigningKey)),
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                ClockSkew = TimeSpan.FromSeconds(30),
                RoleClaimType = ClaimTypes.Role,
                NameClaimType = ClaimTypes.NameIdentifier
            };
            jwt.Events = new()
            {
                OnMessageReceived = context =>
                {
                    if (context.Request.Cookies.TryGetValue(AuthHttp.AccessCookie, out var token) && !string.IsNullOrEmpty(token)) context.Token = token;
                    else context.NoResult(); // Browser auth is cookie-only, never Authorization or query token fallback.
                    return Task.CompletedTask;
                },
                OnTokenValidated = async context =>
                {
                    var principal = context.Principal!;
                    if (!Guid.TryParse(principal.FindFirstValue("sub"), out var user) || !Guid.TryParse(principal.FindFirstValue("sid"), out var session) ||
                        !Guid.TryParse(principal.FindFirstValue("org"), out var organization) || organization != settings.OrganizationId ||
                        !long.TryParse(principal.FindFirstValue("sv"), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
                    { context.Fail("Session is invalid."); return; }
                    var service = context.HttpContext.RequestServices.GetRequiredService<AuthService>();
                    var me = await service.GetMeAsync(user, session, version, context.HttpContext.RequestAborted);
                    if (me is null) { context.Fail("Session is unavailable."); return; }
                    context.HttpContext.Items[AuthHttp.MeKey] = me;
                    var identity = (ClaimsIdentity)principal.Identity!;
                    identity.AddClaim(new(ClaimTypes.NameIdentifier, me.Id.ToString()));
                    foreach (var role in me.Roles) identity.AddClaim(new(ClaimTypes.Role, role));
                    foreach (var permission in me.Permissions) identity.AddClaim(new("permission", permission));
                },
                OnChallenge = async context =>
                {
                    context.HandleResponse();
                    await AuthHttp.Problem("unauthenticated", 401, "Your session has expired or is unavailable.").ExecuteAsync(context.HttpContext);
                },
                OnForbidden = context => AuthHttp.Problem("forbidden", 403, "You do not have permission for this action.").ExecuteAsync(context.HttpContext)
            };
        });
        services.AddAuthorization(options =>
        {
            foreach (var permission in PermissionCodes)
                options.AddPolicy($"permission:{permission}", policy => policy.RequireAuthenticatedUser().RequireClaim("permission", permission));
            foreach (var role in new[] { "SuperAdmin", "AdminHR", "Manager", "Finance", "Employee" })
                options.AddPolicy($"role:{role}", policy => policy.RequireAuthenticatedUser().RequireRole(role));
            // Email OTP can never satisfy stronger authentication. Future approved verifiers must issue their own trusted method.
            options.AddPolicy("StrongAuthentication", policy => policy.RequireAuthenticatedUser().RequireClaim("amr", "passkey"));
        });
        services.AddRateLimiter(rate =>
        {
            rate.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            rate.OnRejected = async (context, _) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await AuthHttp.Problem("auth_rate_limited", 429, "Please wait before trying again.").ExecuteAsync(context.HttpContext);
            };
            AddLimit(rate, "otp-request", Settings => Settings.MaxIpRequests, 900);
            AddLimit(rate, "otp-verify", Settings => Settings.MaxIpVerifyAttempts, 900);
            AddLimit(rate, "auth-session", _ => 120, 60);
        });
        return services;
    }

    private static void AddLimit(RateLimiterOptions rate, string name, Func<AuthOptions, int> permit, int window)
    {
        rate.AddPolicy(name, context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permit(context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value),
            Window = TimeSpan.FromSeconds(window),
            QueueLimit = 0
        }));
    }

    public static readonly string[] PermissionCodes =
    ["employees.read", "employees.read.own", "employees.read.team", "employees.create", "employees.update", "attendance.read.own", "attendance.read.all", "attendance.read.team", "attendance.write.own", "attendance.correction.manage",
        "attendance.correction.create", "attendance.correction.approve", "leave.request.create", "leave.request.approve", "holiday.manage", "holiday.select.own", "scheduling.manage",
        "leave.read.own", "leave.read.team", "leave.read.all", "leave.request.manage",
        "salary.read.own", "salary.manage", "payroll.generate", "payroll.approve", "payroll.finalize", "reports.view", "auditlogs.view",
        "auth.sessions.manage", "auth.permissions.manage"];
}
