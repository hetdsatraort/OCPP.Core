using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MailKit.Net.Smtp;
using MimeKit;
using OCPP.Core.Database;
using OCPP.Core.Management.Models;
using OCPP.Core.Management.Services.Notifications;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Services
{
    public enum BulkNotificationType
    {
        Email,
        Sms
    }

    public enum BulkNotificationState
    {
        Queued,
        Running,
        Completed,
        Cancelled,
        Failed
    }

    /// <summary>
    /// One bulk send to all active customers. Progress counters are updated by the background
    /// worker and read by the API, so all access goes through <see cref="_sync"/>.
    /// </summary>
    public class BulkNotificationJob
    {
        private readonly object _sync = new object();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        public BulkNotificationJob(BulkNotificationType type, BulkNotificationHyChargeRequest request, string requestedBy)
        {
            Type = type;
            Request = request;
            RequestedBy = requestedBy;
            QueuedAtUtc = DateTime.UtcNow;
        }

        public Guid Id { get; } = Guid.NewGuid();
        public BulkNotificationType Type { get; }
        public BulkNotificationHyChargeRequest Request { get; }
        public string RequestedBy { get; }
        public DateTime QueuedAtUtc { get; }
        public CancellationToken CancellationToken => _cts.Token;

        private BulkNotificationState _state = BulkNotificationState.Queued;
        private DateTime? _startedAtUtc;
        private DateTime? _finishedAtUtc;
        private int _total;
        private int _sent;
        private int _failed;
        private int _skipped;
        private int _excluded;
        private int _optedOut;
        private string _message = "Waiting to start.";

        public BulkNotificationState State { get { lock (_sync) { return _state; } } }

        public bool IsActive
        {
            get { lock (_sync) { return _state == BulkNotificationState.Queued || _state == BulkNotificationState.Running; } }
        }

        /// <summary>Returns false if the job was cancelled before it could start.</summary>
        public bool TryMarkRunning()
        {
            lock (_sync)
            {
                if (_state != BulkNotificationState.Queued)
                {
                    return false;
                }

                _state = BulkNotificationState.Running;
                _startedAtUtc = DateTime.UtcNow;
                _message = "Loading recipients.";
                return true;
            }
        }

        public void SetRecipients(int total, int skipped, int excluded = 0, int optedOut = 0)
        {
            lock (_sync)
            {
                _total = total;
                _skipped += skipped;
                _excluded = excluded;
                _optedOut = optedOut;
                var notes = new List<string>();
                if (excluded > 0) notes.Add($"{excluded} excluded as already attempted");
                if (optedOut > 0) notes.Add($"{optedOut} opted out of service emails");
                _message = notes.Count > 0
                    ? $"Sending to {total} recipients ({string.Join(", ", notes)})."
                    : $"Sending to {total} recipients.";
            }
        }

        public void RecordSent(int count = 1) { lock (_sync) { _sent += count; } }
        public void RecordFailed(int count = 1) { lock (_sync) { _failed += count; } }

        public void Finish(BulkNotificationState state, string message)
        {
            lock (_sync)
            {
                _state = state;
                _finishedAtUtc = DateTime.UtcNow;
                _message = message;
            }
        }

        /// <summary>Returns false if the job has already finished.</summary>
        public bool RequestCancel()
        {
            lock (_sync)
            {
                if (_state == BulkNotificationState.Queued)
                {
                    _state = BulkNotificationState.Cancelled;
                    _finishedAtUtc = DateTime.UtcNow;
                    _message = "Cancelled before it started. Nothing was sent.";
                    _cts.Cancel();
                    return true;
                }

                if (_state == BulkNotificationState.Running)
                {
                    _message = "Cancelling...";
                    _cts.Cancel();
                    return true;
                }

                return false;
            }
        }

        public BulkNotificationJobStatus ToStatus()
        {
            lock (_sync)
            {
                return new BulkNotificationJobStatus
                {
                    JobId = Id,
                    Type = Type.ToString(),
                    State = _state.ToString(),
                    RequestedBy = RequestedBy,
                    QueuedAtUtc = QueuedAtUtc,
                    StartedAtUtc = _startedAtUtc,
                    FinishedAtUtc = _finishedAtUtc,
                    Total = _total,
                    Processed = _sent + _failed,
                    Sent = _sent,
                    Failed = _failed,
                    Skipped = _skipped,
                    Excluded = _excluded,
                    OptedOut = _optedOut,
                    Message = _message
                };
            }
        }
    }

    public class BulkNotificationJobStatus
    {
        public Guid JobId { get; set; }
        public string Type { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public string RequestedBy { get; set; } = string.Empty;
        public DateTime QueuedAtUtc { get; set; }
        public DateTime? StartedAtUtc { get; set; }
        public DateTime? FinishedAtUtc { get; set; }
        /// <summary>Recipients the job will attempt (after removing duplicates and invalid addresses/numbers).</summary>
        public int Total { get; set; }
        public int Processed { get; set; }
        public int Sent { get; set; }
        public int Failed { get; set; }
        /// <summary>Active customers not attempted because their email/phone number is invalid.</summary>
        public int Skipped { get; set; }
        /// <summary>TEMP: numbers left out because they were passed in ExcludePhoneNumbers (already attempted).</summary>
        public int Excluded { get; set; }
        /// <summary>Email addresses left out because the customer turned service announcements off.</summary>
        public int OptedOut { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public class BulkNotificationResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public BulkNotificationJobStatus Job { get; set; }
    }

    /// <summary>
    /// In-memory queue of bulk notification jobs. Only one job per type (email / SMS) can be queued or
    /// running at a time, so a double click or a retried request cannot send the same message twice.
    /// Jobs are not persisted: if the API restarts mid-run the job stops and is not resumed.
    /// </summary>
    public class BulkNotificationQueue
    {
        private const int MaxFinishedJobsKept = 50;

        private readonly Channel<BulkNotificationJob> _channel =
            Channel.CreateUnbounded<BulkNotificationJob>(new UnboundedChannelOptions { SingleReader = true });
        private readonly ConcurrentDictionary<Guid, BulkNotificationJob> _jobs = new ConcurrentDictionary<Guid, BulkNotificationJob>();
        private readonly object _enqueueLock = new object();

        public ChannelReader<BulkNotificationJob> Reader => _channel.Reader;

        /// <summary>
        /// Queues a new job. Returns false (and the job already in progress) if one of the same type is
        /// already queued or running.
        /// </summary>
        public bool TryEnqueue(BulkNotificationType type, BulkNotificationHyChargeRequest request, string requestedBy, out BulkNotificationJob job)
        {
            lock (_enqueueLock)
            {
                var active = _jobs.Values.FirstOrDefault(j => j.Type == type && j.IsActive);
                if (active != null)
                {
                    job = active;
                    return false;
                }

                job = new BulkNotificationJob(type, request, requestedBy);
                _jobs[job.Id] = job;
                PruneFinishedJobs();
                _channel.Writer.TryWrite(job);
                return true;
            }
        }

        public BulkNotificationJob Get(Guid id) => _jobs.TryGetValue(id, out var job) ? job : null;

        public IReadOnlyList<BulkNotificationJob> Recent() =>
            _jobs.Values.OrderByDescending(j => j.QueuedAtUtc).ToList();

        private void PruneFinishedJobs()
        {
            var finished = _jobs.Values
                .Where(j => !j.IsActive)
                .OrderByDescending(j => j.QueuedAtUtc)
                .Skip(MaxFinishedJobsKept)
                .ToList();

            foreach (var old in finished)
            {
                _jobs.TryRemove(old.Id, out _);
            }
        }
    }

    /// <summary>
    /// Runs queued bulk notification jobs one at a time, outside the HTTP request, so a client
    /// timeout or retry has no effect on the send.
    /// Settings (all optional, section "BulkNotification"):
    ///   EmailBccBatchSize (default 10, max 50: customers per message as blind copies, with a
    ///                 "Dear Customer" greeting. 1 = one personal "Dear {Name}" email each.)
    ///   EmailDelayMs (default 2100: one SMTP message every 2.1 s, ~28/minute, just under Office 365's
    ///                 30 messages/minute per mailbox. Lowering it risks the mailbox being blocked from sending.)
    ///   SmsDelayMs (default 100)
    ///   MaxConsecutiveFailures (default 25: stops the job, e.g. on bad SMTP/SMS credentials)
    /// </summary>
    public class BulkNotificationBackgroundService : BackgroundService
    {
        private readonly BulkNotificationQueue _queue;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<BulkNotificationBackgroundService> _logger;

        public BulkNotificationBackgroundService(
            BulkNotificationQueue queue,
            IServiceScopeFactory scopeFactory,
            IConfiguration configuration,
            ILogger<BulkNotificationBackgroundService> logger)
        {
            _queue = queue;
            _scopeFactory = scopeFactory;
            _configuration = configuration;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
                {
                    if (!job.TryMarkRunning())
                    {
                        continue; // cancelled while waiting
                    }

                    await RunJobAsync(job, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // application shutting down
            }
        }

        private async Task RunJobAsync(BulkNotificationJob job, CancellationToken stoppingToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.CancellationToken);
            var ct = linked.Token;

            _logger.LogInformation("Bulk {Type} notification job {JobId} started by {User}", job.Type, job.Id, job.RequestedBy);

            try
            {
                using var scope = _scopeFactory.CreateScope();
                string result = job.Type == BulkNotificationType.Email
                    ? await RunEmailAsync(scope.ServiceProvider, job, ct)
                    : await RunSmsAsync(scope.ServiceProvider, job, ct);

                var status = job.ToStatus();
                var state = result == null ? BulkNotificationState.Completed : BulkNotificationState.Failed;
                var summary = job.Type == BulkNotificationType.Sms && job.Request.DryRun
                    ? $"DRY RUN, nothing sent. Would send: {status.Total}, Excluded (already attempted): {status.Excluded}, Skipped (invalid number): {status.Skipped}."
                    : $"Finished. Sent: {status.Sent}, Failed: {status.Failed}, Skipped: {status.Skipped}, Excluded: {status.Excluded}, Opted out: {status.OptedOut}.";
                job.Finish(state, result ?? summary);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                var status = job.ToStatus();
                var why = stoppingToken.IsCancellationRequested ? "API shut down" : "Cancelled";
                job.Finish(BulkNotificationState.Cancelled,
                    $"{why} after {status.Processed} of {status.Total}. Sent: {status.Sent}, Failed: {status.Failed}. The rest were not sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Bulk {Type} notification job {JobId} failed", job.Type, job.Id);
                job.Finish(BulkNotificationState.Failed, $"Stopped with an error: {ex.Message}");
            }

            var final = job.ToStatus();
            _logger.LogInformation(
                "Bulk {Type} notification job {JobId} {State}. Total: {Total}, Sent: {Sent}, Failed: {Failed}, Skipped: {Skipped}",
                job.Type, job.Id, final.State, final.Total, final.Sent, final.Failed, final.Skipped);
        }

        /// <returns>null on normal completion, otherwise the reason the job was stopped early.</returns>
        private async Task<string> RunEmailAsync(IServiceProvider services, BulkNotificationJob job, CancellationToken ct)
        {
            var db = services.GetRequiredService<OCPPCoreContext>();
            var emailService = services.GetRequiredService<IEmailNotificationServices>();

            // Customers who switched service announcements off are flagged in the same query
            // (a primary-key seek on UserEmailPreference per customer, which only holds changed settings)
            var users = await db.Users.AsNoTracking()
                .Where(u => u.Active == 1 && u.EMailID != null && u.EMailID.Trim() != "")
                .Select(u => new
                {
                    u.EMailID,
                    u.FirstName,
                    OptedOut = db.UserEmailPreferences.Any(p =>
                        p.UserId == u.RecId && p.Category == EmailPreferenceCategories.ServiceUpdates && !p.Enabled)
                })
                .ToListAsync(ct);

            // An address shared by several accounts is left out if any of them opted out
            var optedOutEmails = new HashSet<string>(
                users.Where(u => u.OptedOut).Select(u => u.EMailID.Trim()),
                StringComparer.OrdinalIgnoreCase);

            // One email per address, even if several accounts share it
            var recipients = new List<(string Email, string Name)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var invalid = 0;
            foreach (var u in users)
            {
                var email = u.EMailID.Trim();
                if (!MailboxAddress.TryParse(email, out _))
                {
                    invalid++;
                    continue;
                }
                if (optedOutEmails.Contains(email))
                {
                    continue;
                }
                if (seen.Add(email))
                {
                    recipients.Add((email, u.FirstName));
                }
            }

            job.SetRecipients(recipients.Count, invalid, optedOut: optedOutEmails.Count);

            // Customers per SMTP message, as blind copies. 1 = one personal email each ("Dear {Name}").
            var batchSize = Math.Clamp(_configuration.GetValue("BulkNotification:EmailBccBatchSize", 10), 1, 50);
            var interval = TimeSpan.FromMilliseconds(_configuration.GetValue("BulkNotification:EmailDelayMs", 2100));
            var maxConsecutiveFailures = _configuration.GetValue("BulkNotification:MaxConsecutiveFailures", 25);
            var consecutiveFailures = 0;

            // Everyone in a batch gets the same message, so the greeting can't use their name
            string sharedSubject = null;
            string sharedHtml = null;
            if (batchSize > 1)
            {
                (sharedSubject, sharedHtml) = await emailService.BuildNotificationHyChargeAsync(new NotificationHyChargeRequest
                {
                    CustomerName = "Customer",
                    StartDate = job.Request.StartDate,
                    EndDate = job.Request.EndDate
                });
            }

            var batches = recipients.Chunk(batchSize).ToList();
            _logger.LogInformation(
                "Bulk job {JobId}: {Count} emails to send as {Messages} messages of up to {BatchSize} recipients (BCC), one message every {IntervalMs} ms",
                job.Id, recipients.Count, batches.Count, batchSize, (int)interval.TotalMilliseconds);

            await using var sender = new SmtpBulkSender(_configuration, _logger);
            long? lastSendStarted = null;

            for (var b = 0; b < batches.Count; b++)
            {
                var pending = batches[b].ToList();

                while (pending.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    // Pace from the START of each message (one SMTP message every EmailDelayMs), so the
                    // round-trip counts toward the gap. Office 365 limits messages per minute, not recipients.
                    if (lastSendStarted.HasValue)
                    {
                        var wait = interval - Stopwatch.GetElapsedTime(lastSendStarted.Value);
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, ct);
                        }
                    }
                    lastSendStarted = Stopwatch.GetTimestamp();

                    var emails = pending.Select(p => p.Email).ToList();
                    _logger.LogInformation("Bulk job {JobId}: sending notification email to {Emails}", job.Id, string.Join(", ", emails));

                    try
                    {
                        if (batchSize == 1)
                        {
                            var (subject, html) = await emailService.BuildNotificationHyChargeAsync(new NotificationHyChargeRequest
                            {
                                ToEmail = pending[0].Email,
                                CustomerName = pending[0].Name,
                                StartDate = job.Request.StartDate,
                                EndDate = job.Request.EndDate
                            });
                            await sender.SendAsync(pending[0].Email, subject, html, ct);
                        }
                        else
                        {
                            await sender.SendBccBatchAsync(emails, sharedSubject, sharedHtml, ct);
                        }

                        job.RecordSent(pending.Count);
                        consecutiveFailures = 0;
                        pending.Clear();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (SmtpCommandException ex) when (
                        ex.ErrorCode == SmtpErrorCode.RecipientNotAccepted
                        && pending.Count > 1
                        && ex.Mailbox != null
                        && pending.Any(p => string.Equals(p.Email, ex.Mailbox.Address, StringComparison.OrdinalIgnoreCase)))
                    {
                        // The server refused one address at RCPT TO, before the message itself was sent,
                        // so nobody in this batch got it. Drop that address and send the rest again.
                        var refused = pending.First(p => string.Equals(p.Email, ex.Mailbox.Address, StringComparison.OrdinalIgnoreCase));
                        pending.Remove(refused);
                        job.RecordFailed(1);
                        _logger.LogWarning("Bulk job {JobId}: mail server refused {Email} ({Error}); re-sending the other {Count} in its batch without it",
                            job.Id, refused.Email, ex.Message, pending.Count);
                    }
                    catch (Exception ex)
                    {
                        // The message may or may not have gone out, so it is not retried (no duplicates)
                        job.RecordFailed(pending.Count);
                        consecutiveFailures++;
                        _logger.LogError(ex, "Bulk job {JobId}: failed to send notification email to {Emails}", job.Id, string.Join(", ", emails));
                        pending.Clear();

                        if (consecutiveFailures >= maxConsecutiveFailures)
                        {
                            var notAttempted = batches.Skip(b + 1).Sum(x => x.Length);
                            return $"Stopped after {consecutiveFailures} failed messages in a row (last error: {ex.Message}). " +
                                   $"{notAttempted} recipients were not attempted. Check SMTP settings before re-running.";
                        }
                    }
                }
            }

            return null;
        }

        /// <returns>null on normal completion, otherwise the reason the job was stopped early.</returns>
        private async Task<string> RunSmsAsync(IServiceProvider services, BulkNotificationJob job, CancellationToken ct)
        {
            var db = services.GetRequiredService<OCPPCoreContext>();
            var smsService = services.GetRequiredService<IMaintenanceSmsService>();

            var users = await db.Users.AsNoTracking()
                .Where(u => u.Active == 1 && u.PhoneNumber != null && u.PhoneNumber.Trim() != "")
                .Select(u => new { u.PhoneNumber, u.FirstName })
                .ToListAsync(ct);

            // TEMP: numbers already attempted in an earlier (stopped) run, normalised the same way as the recipients
            var alreadyAttempted = new HashSet<string>();
            foreach (var number in job.Request.ExcludePhoneNumbers ?? new List<string>())
            {
                if (PhoneNumberHelper.TryNormalizeIndianMobile(number, out var excludedMobile))
                {
                    alreadyAttempted.Add(excludedMobile);
                }
            }

            // One SMS per mobile number (after normalising "+91 98765 43210" and "9876543210" to the same number)
            var recipients = new List<(string Mobile, string Name)>();
            var seen = new HashSet<string>();
            var invalid = 0;
            var excluded = 0;
            foreach (var u in users)
            {
                if (!PhoneNumberHelper.TryNormalizeIndianMobile(u.PhoneNumber, out var mobile))
                {
                    invalid++;
                    continue;
                }
                if (!seen.Add(mobile))
                {
                    continue;
                }
                if (alreadyAttempted.Contains(mobile))
                {
                    excluded++;
                    continue;
                }
                recipients.Add((mobile, u.FirstName));
            }

            job.SetRecipients(recipients.Count, invalid, excluded);

            var parallelism = Math.Clamp(job.Request.Parallelism, 1, 10);
            var delay = TimeSpan.FromMilliseconds(_configuration.GetValue("BulkNotification:SmsDelayMs", 100));
            var maxConsecutiveFailures = _configuration.GetValue("BulkNotification:MaxConsecutiveFailures", 25);

            _logger.LogInformation(
                "Bulk job {JobId}: {Count} SMS to send, {Excluded} excluded as already attempted ({ExcludeListSize} numbers in exclude list), {Invalid} invalid numbers, parallelism {Parallelism}",
                job.Id, recipients.Count, excluded, alreadyAttempted.Count, invalid, parallelism);

            if (job.Request.DryRun)
            {
                return null; // RunJobAsync reports it as a dry run; nothing is sent
            }

            var failureLock = new object();
            var consecutiveFailures = 0;
            var tooManyFailures = false;

            // Lets the job stop itself (too many failures) without being mistaken for a user cancel
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);

            try
            {
                await Parallel.ForEachAsync(
                    recipients,
                    new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = abort.Token },
                    async (recipient, token) =>
                    {
                        var result = await smsService.SendAsync(new NotificationHyChargeSMSRequest
                        {
                            PhoneNumber = recipient.Mobile,
                            CustomerName = recipient.Name,
                            Reason = job.Request.Reason,
                            SupportNumber = job.Request.SupportNumber,
                            StartDate = job.Request.StartDate,
                            EndDate = job.Request.EndDate
                        }, token);

                        if (result == SmsSendResult.Sent)
                        {
                            job.RecordSent();
                            lock (failureLock) { consecutiveFailures = 0; }
                        }
                        else
                        {
                            job.RecordFailed();
                            lock (failureLock)
                            {
                                consecutiveFailures++;
                                if (consecutiveFailures >= maxConsecutiveFailures && !tooManyFailures)
                                {
                                    tooManyFailures = true;
                                    abort.Cancel();
                                }
                            }
                        }

                        if (delay > TimeSpan.Zero)
                        {
                            await Task.Delay(delay, token);
                        }
                    });
            }
            catch (OperationCanceledException) when (tooManyFailures && !ct.IsCancellationRequested)
            {
                var status = job.ToStatus();
                return $"Stopped after {maxConsecutiveFailures} failures in a row. " +
                       $"{status.Total - status.Processed} recipients were not attempted. Check the SMS gateway settings and logs before re-running.";
            }

            return null;
        }
    }
}
