using System.Net;
using HRMS.Infrastructure.AuthDelivery;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MimeKit;

namespace HRMS.Infrastructure.LeaveNotifications;

/// <summary>Uses its own SMTP connection and bounded timeout; it never consumes the authentication dispatcher.</summary>
public sealed class SmtpLeaveEmailSender(IOptions<SmtpOptions> smtp, IOptions<LeaveNotificationOptions> notifications,
    IHostEnvironment environment) : ILeaveEmailSender
{
    public async Task SendAsync(LeaveEmailMessage delivery, CancellationToken cancellationToken)
    {
        if (!notifications.Value.IsValid(environment.IsDevelopment())) throw new InvalidOperationException("Leave notification URL is invalid.");
        var settings = smtp.Value;
        if (!settings.IsValid(environment.IsDevelopment())) throw new InvalidOperationException("Leave email transport is invalid.");
        var loopback = settings.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(settings.Host, out var address) && IPAddress.IsLoopback(address));
        var localCapture = settings.AllowLocalUnencrypted && environment.IsDevelopment() && loopback;
        if (settings.AllowLocalUnencrypted && !localCapture) throw new InvalidOperationException("Unencrypted SMTP is limited to local development capture.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new SmtpClient { Timeout = 10_000 };
        var mode = localCapture ? SecureSocketOptions.None : settings.UseImplicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(settings.Host, settings.Port, mode, timeout.Token);
        if (!string.IsNullOrWhiteSpace(settings.Username)) await client.AuthenticateAsync(settings.Username, settings.Password ?? "", timeout.Token);
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(settings.From));
        message.To.Add(MailboxAddress.Parse(delivery.Recipient));
        message.Subject = LeaveEmailTemplate.Subject;
        message.MessageId = $"leave-{delivery.DeliveryId:N}@hrms.local";
        message.Body = new TextPart("plain") { Text = LeaveEmailTemplate.Body(notifications.Value.PublicAppUrl, delivery.RequestId) };
        await client.SendAsync(message, timeout.Token);
        await client.DisconnectAsync(true, timeout.Token);
    }
}
