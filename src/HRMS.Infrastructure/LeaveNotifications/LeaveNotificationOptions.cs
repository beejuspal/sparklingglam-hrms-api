using System.Net;

namespace HRMS.Infrastructure.LeaveNotifications;

public sealed class LeaveNotificationOptions
{
    public string PublicAppUrl { get; set; } = "";
    public bool AllowLocalHttp { get; set; }

    public bool IsValid(bool development)
    {
        if (!Uri.TryCreate(PublicAppUrl, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        var loopback = uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address));
        return development && AllowLocalHttp && loopback && uri.Scheme == Uri.UriSchemeHttp;
    }
}

public sealed record LeaveEmailMessage(Guid DeliveryId, Guid RequestId, string Recipient);

public interface ILeaveEmailSender
{
    Task SendAsync(LeaveEmailMessage message, CancellationToken cancellationToken);
}

public static class LeaveEmailTemplate
{
    public const string Subject = "Your SparklingGlam leave request update";
    public static string Body(string publicAppUrl, Guid requestId) =>
        "A leave request needs your attention. Sign in to SparklingGlam HRMS to review its current status.\n\n" +
        publicAppUrl.TrimEnd('/') + "/app/leave/requests/" + requestId.ToString("D") +
        "\n\nThis email does not contain the request reason or supporting documents. Access is checked when you sign in.";
}
