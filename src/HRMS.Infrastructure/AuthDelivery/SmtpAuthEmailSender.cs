using System.Net;
using HRMS.Infrastructure.Authentication;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MimeKit;

namespace HRMS.Infrastructure.AuthDelivery;

public sealed class SmtpOptions
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1025;
    public string From { get; set; } = "no-reply@localhost";
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool AllowLocalUnencrypted { get; set; }
    public bool UseImplicitTls { get; set; }

    public bool IsValid(bool development)
    {
        if (Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(Host) || !MailboxAddress.TryParse(From, out _)) return false;
        var loopback = Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(Host, out var address) && IPAddress.IsLoopback(address));
        if (AllowLocalUnencrypted) return development && loopback;
        return !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);
    }
}

public interface IAuthEmailSender
{
    Task SendAsync(AuthEmailPayload payload, CancellationToken cancellationToken);
}

public sealed class SmtpAuthEmailSender(IOptions<SmtpOptions> options, IHostEnvironment environment) : IAuthEmailSender
{
    // The organization runs on Nepal time (UTC+05:45, no daylight saving).
    private static readonly TimeSpan NepalOffset = new(5, 45, 0);

    public async Task SendAsync(AuthEmailPayload payload, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var loopback = settings.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(settings.Host, out var address) && IPAddress.IsLoopback(address));
        var localCapture = settings.AllowLocalUnencrypted && loopback && environment.IsDevelopment();
        if (settings.AllowLocalUnencrypted && !localCapture)
            throw new InvalidOperationException("Unencrypted SMTP is limited to local development capture.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new SmtpClient();
        client.Timeout = 10_000;
        var mode = localCapture ? SecureSocketOptions.None :
            settings.UseImplicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(settings.Host, settings.Port, mode, timeout.Token);
        if (!string.IsNullOrWhiteSpace(settings.Username))
            await client.AuthenticateAsync(settings.Username, settings.Password ?? "", timeout.Token);
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(settings.From));
        message.To.Add(MailboxAddress.Parse(payload.Recipient));
        message.Subject = "Your SparklingGlam sign-in code";
        message.MessageId = $"{payload.ChallengeId:N}@hrms.local";
        message.Body = new TextPart("plain")
        {
            Text = $"Your sign-in code is {payload.Code}. It expires at {payload.ExpiresAtUtc + NepalOffset:HH:mm:ss} Nepal time and can be used once. If you did not request this code, ignore this message."
        };
        await client.SendAsync(message, timeout.Token);
        await client.DisconnectAsync(true, timeout.Token);
    }
}
