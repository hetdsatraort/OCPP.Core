using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using OCPP.Core.Management.Models;
using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Services.Notifications
{
    /// <summary>
    /// Sends the emails queued on UserNotification rows (EmailStatus = Pending), outside the request
    /// that created them, so a slow or failing SMTP server never delays billing, top-ups or tickets.
    ///
    /// - Woken immediately by <see cref="NotificationSignal"/>, and polls every PollSeconds as a fallback.
    /// - Each row is claimed with a conditional update (Pending → Sending), so several API instances
    ///   never send the same email twice.
    /// - Checked again at send time: a recipient who deleted their account (Active = 0) or has no valid
    ///   address is skipped, and the current address on the account is used (and recorded in EmailTo).
    /// - A customer who has switched that kind of email off since it was queued is skipped
    ///   (UserEmailPreference; see EmailPreferenceCategories).
    /// - Paced (EmailDelayMs, default 2.1 s ≈ 28/min) to stay under Office 365's 30 messages/minute, and
    ///   paused while a bulk email job is running, which uses the same mailbox.
    /// - A failed send is retried (MaxAttempts, default 3) a few minutes later. A row left in Sending
    ///   (API stopped mid-send) is marked Failed, not resent, so nobody can get the same email twice.
    ///
    /// Settings (section "Notifications", all optional): EmailEnabled, PollSeconds (30), EmailDelayMs (2100),
    /// MaxAttempts (3), RetryDelayMinutes (2), EmailMaxAgeHours (24), BatchSize (25).
    /// </summary>
    public class NotificationEmailDispatcher : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<NotificationEmailDispatcher> _logger;
        private readonly NotificationSignal _signal;
        private readonly BulkNotificationQueue _bulkQueue;
        private long? _lastSendStarted;

        public NotificationEmailDispatcher(
            IServiceScopeFactory scopeFactory,
            IConfiguration configuration,
            ILogger<NotificationEmailDispatcher> logger,
            NotificationSignal signal,
            BulkNotificationQueue bulkQueue)
        {
            _scopeFactory = scopeFactory;
            _configuration = configuration;
            _logger = logger;
            _signal = signal;
            _bulkQueue = bulkQueue;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                // Let the API finish starting
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);

                while (!stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        await ProcessAsync(stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Notification email dispatcher cycle failed");
                    }

                    var poll = TimeSpan.FromSeconds(Math.Max(5, _configuration.GetValue("Notifications:PollSeconds", 30)));
                    await _signal.WaitAsync(poll, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // shutting down
            }
        }

        private async Task ProcessAsync(CancellationToken ct)
        {
            if (!_configuration.GetValue("Notifications:EmailEnabled", true))
            {
                return;
            }

            // The bulk customer email uses the same mailbox and its rate limit: wait for it to finish
            if (_bulkQueue.Recent().Any(j => j.Type == BulkNotificationType.Email && j.IsActive))
            {
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OCPPCoreContext>();
            var emailService = scope.ServiceProvider.GetRequiredService<IEmailNotificationServices>();

            var now = DateTime.UtcNow;
            var maxAttempts = Math.Max(1, _configuration.GetValue("Notifications:MaxAttempts", 3));
            var retryCutoff = now.AddMinutes(-Math.Max(0, _configuration.GetValue("Notifications:RetryDelayMinutes", 2)));
            var tooOld = now.AddHours(-Math.Max(1, _configuration.GetValue("Notifications:EmailMaxAgeHours", 24)));
            var batchSize = Math.Clamp(_configuration.GetValue("Notifications:BatchSize", 25), 1, 200);
            var interval = TimeSpan.FromMilliseconds(Math.Max(0, _configuration.GetValue("Notifications:EmailDelayMs", 2100)));

            // Interrupted mid-send (API stopped): it may have gone out, so don't send it again
            await db.UserNotifications
                .Where(n => n.EmailStatus == NotificationEmailStatus.Sending && n.UpdatedOn < now.AddMinutes(-15))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(n => n.EmailStatus, NotificationEmailStatus.Failed)
                    .SetProperty(n => n.EmailLastError, "Interrupted while sending; not retried to avoid a duplicate email.")
                    .SetProperty(n => n.EmailPayloadJson, (string)null)
                    .SetProperty(n => n.UpdatedOn, now), ct);

            // Old news (e.g. queued while email was down for a day): don't send a stale receipt
            await db.UserNotifications
                .Where(n => n.EmailStatus == NotificationEmailStatus.Pending && n.CreatedOn < tooOld)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(n => n.EmailStatus, NotificationEmailStatus.Skipped)
                    .SetProperty(n => n.EmailLastError, "Not sent: older than Notifications:EmailMaxAgeHours.")
                    .SetProperty(n => n.EmailPayloadJson, (string)null)
                    .SetProperty(n => n.UpdatedOn, now), ct);

            var dueIds = await db.UserNotifications.AsNoTracking()
                .Where(n => n.EmailStatus == NotificationEmailStatus.Pending
                            && (n.EmailAttempts == 0 || n.UpdatedOn <= retryCutoff))
                .OrderBy(n => n.CreatedOn)
                .Select(n => n.RecId)
                .Take(batchSize)
                .ToListAsync(ct);

            foreach (var id in dueIds)
            {
                ct.ThrowIfCancellationRequested();

                // Claim it; another instance may have taken it first
                var claimedAt = DateTime.UtcNow;
                var claimed = await db.UserNotifications
                    .Where(n => n.RecId == id && n.EmailStatus == NotificationEmailStatus.Pending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(n => n.EmailStatus, NotificationEmailStatus.Sending)
                        .SetProperty(n => n.EmailAttempts, n => n.EmailAttempts + 1)
                        .SetProperty(n => n.UpdatedOn, claimedAt), ct);
                if (claimed == 0)
                {
                    continue;
                }

                var notification = await db.UserNotifications.AsNoTracking().FirstOrDefaultAsync(n => n.RecId == id, ct);
                if (notification == null)
                {
                    continue;
                }

                // Don't trouble people who deleted their account since the event; use their current address
                var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.RecId == notification.UserId, ct);
                if (user == null || user.Active != 1)
                {
                    await SetResultAsync(db, id, NotificationEmailStatus.Skipped, "Not sent: the account is deleted or inactive.", ct);
                    continue;
                }
                if (!NotificationService.HasValidEmail(user))
                {
                    await SetResultAsync(db, id, NotificationEmailStatus.Skipped, "Not sent: no valid email address on the account.", ct);
                    continue;
                }

                // Switched off since it was queued (a backlog can be hours old): respect the latest choice
                var preference = EmailPreferenceCategories.ForTemplate(notification.EmailTemplate);
                if (preference != null && await db.UserEmailPreferences.AsNoTracking()
                        .AnyAsync(p => p.UserId == notification.UserId && p.Category == preference && !p.Enabled, ct))
                {
                    await SetResultAsync(db, id, NotificationEmailStatus.Skipped, EmailPreferenceCategories.OptedOutReason, ct);
                    continue;
                }

                var toEmail = user.EMailID.Trim();
                await PaceAsync(interval, ct);

                try
                {
                    await SendAsync(emailService, notification, toEmail);
                    await SetResultAsync(db, id, NotificationEmailStatus.Sent, null, ct, sent: true, to: toEmail);
                    _logger.LogInformation("Notification email {Template} sent for notification {Id} (user {UserId})",
                        notification.EmailTemplate, id, notification.UserId);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (NotSupportedException ex)
                {
                    await SetResultAsync(db, id, NotificationEmailStatus.Failed, ex.Message, ct, to: toEmail);
                }
                catch (Exception ex)
                {
                    var attempts = notification.EmailAttempts; // already includes this attempt
                    var giveUp = attempts >= maxAttempts;
                    _logger.LogWarning(ex, "Notification email {Template} for notification {Id} failed (attempt {Attempt}/{Max})",
                        notification.EmailTemplate, id, attempts, maxAttempts);
                    await SetResultAsync(db, id,
                        giveUp ? NotificationEmailStatus.Failed : NotificationEmailStatus.Pending,
                        ex.Message, ct, to: toEmail);
                }
            }
        }

        private async Task PaceAsync(TimeSpan interval, CancellationToken ct)
        {
            if (_lastSendStarted.HasValue)
            {
                var wait = interval - Stopwatch.GetElapsedTime(_lastSendStarted.Value);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, ct);
                }
            }
            _lastSendStarted = Stopwatch.GetTimestamp();
        }

        private static Task SendAsync(IEmailNotificationServices emailService, UserNotification notification, string toEmail)
        {
            var json = notification.EmailPayloadJson ?? "{}";
            var options = NotificationService.Json;

            switch (notification.EmailTemplate)
            {
                case NotificationEmailTemplates.SignUp:
                    var signUp = JsonSerializer.Deserialize<SignUpEmailNotificationRequest>(json, options);
                    signUp.ToEmail = toEmail;
                    return emailService.SendSignUpConfirmationAsync(signUp);

                case NotificationEmailTemplates.WalletRecharge:
                    var wallet = JsonSerializer.Deserialize<WalletRechargeEmailNotificationRequest>(json, options);
                    wallet.ToEmail = toEmail;
                    return emailService.SendWalletRechargeConfirmationAsync(wallet);

                case NotificationEmailTemplates.ChargingSessionSummary:
                    var summary = JsonSerializer.Deserialize<ChargingSessionSummaryEmailNotificationRequest>(json, options);
                    summary.ToEmail = toEmail;
                    return emailService.SendChargingSessionSummaryAsync(summary);

                case NotificationEmailTemplates.IssueTicketCreated:
                    var created = JsonSerializer.Deserialize<IssueTicketCreatedEmailNotificationRequest>(json, options);
                    created.ToEmail = toEmail;
                    return emailService.SendIssueTicketCreatedAsync(created);

                case NotificationEmailTemplates.IssueResolved:
                    var resolved = JsonSerializer.Deserialize<IssueResolvedEmailNotificationRequest>(json, options);
                    resolved.ToEmail = toEmail;
                    return emailService.SendIssueResolvedAsync(resolved);

                default:
                    throw new NotSupportedException($"Unknown email template '{notification.EmailTemplate}'.");
            }
        }

        /// <summary>
        /// Records the outcome. Back to Pending (a retry) keeps the payload; any final status
        /// (Sent / Skipped / Failed) drops it, since nothing reads it again.
        /// <paramref name="to"/> is the address used, kept for the admin email log (left as is when null).
        /// </summary>
        private static Task SetResultAsync(OCPPCoreContext db, string id, string status, string error, CancellationToken ct,
            bool sent = false, string to = null)
        {
            var now = DateTime.UtcNow;
            var trimmedError = error == null ? null : (error.Length > 500 ? error.Substring(0, 500) : error);
            var emailTo = to == null ? null : (to.Length > 256 ? to.Substring(0, 256) : to);
            var row = db.UserNotifications.Where(n => n.RecId == id);

            if (status == NotificationEmailStatus.Pending)
            {
                return row.ExecuteUpdateAsync(s => s
                    .SetProperty(n => n.EmailStatus, status)
                    .SetProperty(n => n.EmailLastError, trimmedError)
                    .SetProperty(n => n.EmailTo, n => emailTo ?? n.EmailTo)
                    .SetProperty(n => n.UpdatedOn, now), ct);
            }

            DateTime? sentOn = sent ? now : null;
            return row.ExecuteUpdateAsync(s => s
                .SetProperty(n => n.EmailStatus, status)
                .SetProperty(n => n.EmailLastError, trimmedError)
                .SetProperty(n => n.EmailSentOn, sentOn)
                .SetProperty(n => n.EmailTo, n => emailTo ?? n.EmailTo)
                .SetProperty(n => n.EmailPayloadJson, (string)null)
                .SetProperty(n => n.UpdatedOn, now), ct);
        }
    }
}
