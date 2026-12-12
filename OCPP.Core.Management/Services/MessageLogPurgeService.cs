using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OCPP.Core.Database;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Services
{
    /// <summary>Settings for <see cref="MessageLogPurgeService"/> (appsettings section "MessageLogPurge").</summary>
    public class MessageLogPurgeOptions
    {
        public const string SectionName = "MessageLogPurge";

        public bool Enabled { get; set; } = true;

        /// <summary>
        /// MessageLog rows older than this many days are deleted. Minimum 1. Session peak power, the fault monitor
        /// and the protocol-issue view read MessageLog, so they only reach back this far.
        /// </summary>
        public int RetentionDays { get; set; } = 90;

        /// <summary>Hours between purge runs (first run a few minutes after start-up).</summary>
        public double IntervalHours { get; set; } = 24;

        /// <summary>Delay after start-up before the first run.</summary>
        public int StartupDelayMinutes { get; set; } = 5;

        /// <summary>Rows deleted per statement. Small batches keep locks short on a table the OCPP server writes to constantly.</summary>
        public int BatchSize { get; set; } = 5000;

        /// <summary>Pause between batches, so a large first purge doesn't starve normal traffic.</summary>
        public int BatchDelayMilliseconds { get; set; } = 250;

        /// <summary>Upper bound on rows removed per run; the rest goes in the next run. 0 = no limit.</summary>
        public int MaxRowsPerRun { get; set; } = 2_000_000;
    }

    /// <summary>
    /// Deletes MessageLog rows older than MessageLogPurge:RetentionDays (default 90).
    ///
    /// Works through the table by primary key: it finds the newest LogId that is past retention (one seek on the
    /// LogTime index), then deletes LogId ranges of BatchSize up to it, each also checked against the cutoff time.
    /// Runs in Mirror mode as well: LegacySync copies MessageLog append-only above its watermark, so removed old
    /// rows are not copied back. Safe to run on several instances at once (deletes are idempotent).
    /// </summary>
    public class MessageLogPurgeService : BackgroundService
    {
        private readonly ILogger<MessageLogPurgeService> _logger;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly MessageLogPurgeOptions _options;

        public MessageLogPurgeService(
            ILogger<MessageLogPurgeService> logger,
            IServiceScopeFactory scopeFactory,
            IOptions<MessageLogPurgeOptions> options)
        {
            _logger = logger;
            _scopeFactory = scopeFactory;
            _options = options.Value;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_options.Enabled)
            {
                _logger.LogInformation("MessageLogPurge: disabled (MessageLogPurge:Enabled = false)");
                return;
            }

            int retentionDays = Math.Max(1, _options.RetentionDays);
            var interval = TimeSpan.FromHours(Math.Max(0.1, _options.IntervalHours));
            _logger.LogInformation("MessageLogPurge: keeping {Days} day(s) of MessageLog, purging every {Hours:0.#} h",
                retentionDays, interval.TotalHours);

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(0, _options.StartupDelayMinutes)), stoppingToken);

                using var timer = new PeriodicTimer(interval);
                do
                {
                    try
                    {
                        await PurgeAsync(retentionDays, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "MessageLogPurge: run failed, will retry at the next interval");
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
        }

        private async Task PurgeAsync(int retentionDays, CancellationToken ct)
        {
            var cutoff = DateTime.UtcNow.AddDays(-retentionDays);   // LogTime is written as UTC
            int batchSize = Math.Max(100, _options.BatchSize);
            long maxRows = _options.MaxRowsPerRun > 0 ? _options.MaxRowsPerRun : long.MaxValue;
            var delay = TimeSpan.FromMilliseconds(Math.Max(0, _options.BatchDelayMilliseconds));

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OCPPCoreContext>();

            // Newest expired row: everything to delete has LogId <= this (ids grow with time)
            int? boundaryId = await db.MessageLogs.AsNoTracking()
                .Where(m => m.LogTime < cutoff)
                .MaxAsync(m => (int?)m.LogId, ct);
            if (!boundaryId.HasValue)
            {
                _logger.LogDebug("MessageLogPurge: nothing older than {Cutoff:yyyy-MM-dd HH:mm}Z", cutoff);
                return;
            }

            var sw = Stopwatch.StartNew();
            long deleted = 0;
            int batches = 0;

            int? from = await db.MessageLogs.AsNoTracking().MinAsync(m => (int?)m.LogId, ct);
            while (from.HasValue && from.Value <= boundaryId.Value && deleted < maxRows)
            {
                ct.ThrowIfCancellationRequested();

                int lower = from.Value;
                int upper = (int)Math.Min((long)lower + batchSize - 1, boundaryId.Value);

                // LogTime is re-checked: a row with an id in range but a newer time (clock skew) is kept
                deleted += await db.MessageLogs
                    .Where(m => m.LogId >= lower && m.LogId <= upper && m.LogTime < cutoff)
                    .ExecuteDeleteAsync(ct);
                batches++;

                // Next existing id (skips gaps, e.g. id ranges copied from legacy)
                from = await db.MessageLogs.AsNoTracking()
                    .Where(m => m.LogId > upper)
                    .MinAsync(m => (int?)m.LogId, ct);

                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            }

            if (deleted > 0 || batches > 0)
            {
                _logger.LogInformation(
                    "MessageLogPurge: deleted {Deleted} row(s) older than {Cutoff:yyyy-MM-dd HH:mm}Z in {Batches} batch(es), {Seconds:0.0}s{More}",
                    deleted, cutoff, batches, sw.Elapsed.TotalSeconds,
                    deleted >= maxRows ? " (MaxRowsPerRun reached, rest in the next run)" : string.Empty);
            }
        }
    }
}
