using HRMS.Infrastructure.AuthDelivery;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.CorrectionNotifications;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.LeaveNotifications;
using HRMS.Infrastructure.PayslipNotifications;
using HRMS.Infrastructure.Telemetry;
using HRMS.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Configuration.AddLocalSettings(args);
builder.Services.AddSerilog(configuration => configuration.WriteTo.Console());
builder.Services.AddHrmsTelemetry(builder.Configuration, "hrms-worker");
builder.Services.AddOptions<AuthOptions>().BindConfiguration(AuthOptions.SectionName)
    .Validate(value => value.IsValid(), "Authentication settings are missing or invalid.").ValidateOnStart();
builder.Services.AddOptions<SmtpOptions>().BindConfiguration("Smtp")
    .Validate(settings => settings.IsValid(builder.Environment.IsDevelopment()), "SMTP configuration or credentials are missing or invalid. Configure development User Secrets.")
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AuthCrypto>();
builder.Services.AddSingleton<SqlConnectionFactory>();
builder.Services.AddSingleton<IAuthEmailSender, SmtpAuthEmailSender>();
builder.Services.AddSingleton<AuthEmailDispatcher>();

builder.Services.AddOptions<LeaveNotificationOptions>().BindConfiguration("LeaveNotifications")
    .Validate(value => value.IsValid(builder.Environment.IsDevelopment()), "Leave notification configuration is missing or invalid.").ValidateOnStart();
builder.Services.AddSingleton<ILeaveEmailSender, SmtpLeaveEmailSender>();
builder.Services.AddSingleton<LeaveEmailDispatcher>();
builder.Services.AddSingleton<ICorrectionEmailSender, SmtpCorrectionEmailSender>();
builder.Services.AddSingleton<CorrectionEmailDispatcher>();
builder.Services.AddSingleton<IPayslipEmailSender, SmtpPayslipEmailSender>();
builder.Services.AddSingleton<PayslipEmailDispatcher>();
builder.Services.AddHostedService<EmailDeliveryWorker>();
using var host = builder.Build();
await host.RunAsync();
