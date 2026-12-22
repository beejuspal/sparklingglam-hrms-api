using HRMS.Infrastructure.AuthDelivery;
using HRMS.Infrastructure.CorrectionNotifications;
using HRMS.Infrastructure.LeaveNotifications;
using HRMS.Infrastructure.PayslipNotifications;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HRMS.Worker;

/// <summary>
/// One loop for all outgoing email. Sign-in codes always go first; leave, correction and payslip emails are sent only when no code is waiting,
/// so business mail can never delay a login. A leave-side failure backs off without stopping code delivery.
/// </summary>
public sealed class EmailDeliveryWorker(AuthEmailDispatcher otp, LeaveEmailDispatcher leave, CorrectionEmailDispatcher corrections, PayslipEmailDispatcher payslips, TimeProvider clock, ILogger<EmailDeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var leavePausedUntil = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await otp.DispatchOneAsync(stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogWarning("Authentication delivery unavailable ({Category}); retrying.", exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                continue;
            }
            var sentLeave = false;
            if (clock.GetUtcNow() >= leavePausedUntil)
            {
                try { sentLeave = await leave.DispatchOneAsync(stoppingToken) || await corrections.DispatchOneAsync(stoppingToken) || await payslips.DispatchOneAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    // Never log a provider/SQL exception message, recipient, request reason or credentials.
                    logger.LogWarning("Notification delivery unavailable; retrying later.");
                    leavePausedUntil = clock.GetUtcNow().AddSeconds(10);
                }
            }
            if (!sentLeave) await Task.Delay(500, stoppingToken);
        }
    }
}
