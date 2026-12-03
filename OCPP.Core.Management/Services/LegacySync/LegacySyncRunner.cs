using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OCPP.Core.Management.Models.LegacySync;
using DeltaOperatingMode = global::OCPP.Core.Database.DeltaOperatingMode;

namespace OCPP.Core.Management.Services.LegacySync
{
    /// <summary>
    /// Singleton behind api/LegacySync (runs are only ever started from there): at most one run at a time per process
    /// (and per database, via an app lock taken by the engine), live status, history, cancel.
    /// </summary>
    public sealed class LegacySyncRunner
    {
        private const int HistorySize = 10;

        private readonly IOptionsMonitor<LegacySyncOptions> _options;
        private readonly IConfiguration _config;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<LegacySyncRunner> _log;
        private readonly IHostApplicationLifetime _lifetime;

        private readonly object _gate = new object();
        private readonly LinkedList<LegacySyncRunReport> _history = new LinkedList<LegacySyncRunReport>();
        private LegacySyncRunReport _current;
        private CancellationTokenSource _cts;

        public LegacySyncRunner(
            IOptionsMonitor<LegacySyncOptions> options,
            IConfiguration config,
            ILoggerFactory loggerFactory,
            IHostApplicationLifetime lifetime)
        {
            _options = options;
            _config = config;
            _loggerFactory = loggerFactory;
            _log = loggerFactory.CreateLogger<LegacySyncRunner>();
            _lifetime = lifetime;
        }

        public LegacySyncOptions Options => _options.CurrentValue;

        private string LegacyConnectionString => _config.GetConnectionString(LegacySyncOptions.LegacyConnectionStringName);
        private string TargetConnectionString => _config.GetConnectionString(LegacySyncOptions.TargetConnectionStringName);

        public bool IsConfigured(out string problem)
        {
            if (!Options.Enabled)
            {
                problem = "LegacySync:Enabled is false.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(LegacyConnectionString))
            {
                problem = $"ConnectionStrings:{LegacySyncOptions.LegacyConnectionStringName} is empty.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(TargetConnectionString))
            {
                problem = $"ConnectionStrings:{LegacySyncOptions.TargetConnectionStringName} is empty — the sync needs SQL Server on both sides.";
                return false;
            }
            try
            {
                var a = new SqlConnectionStringBuilder(LegacyConnectionString);
                var b = new SqlConnectionStringBuilder(TargetConnectionString);
                if (string.Equals(a.DataSource?.Trim(), b.DataSource?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.InitialCatalog?.Trim(), b.InitialCatalog?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    problem = "LegacySqlServer and SqlServer point to the same database.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                problem = "Invalid connection string: " + ex.Message;
                return false;
            }
            problem = null;
            return true;
        }

        private LegacySyncEngine CreateEngine() =>
            new LegacySyncEngine(Options, LegacyConnectionString, TargetConnectionString, _loggerFactory.CreateLogger<LegacySyncEngine>());

        public async Task<LegacySyncPreflightReport> PreflightAsync(CancellationToken ct)
        {
            if (!IsConfigured(out var problem)) throw new InvalidOperationException(problem);
            return await CreateEngine().PreflightAsync(ct);
        }

        /// <summary>The target's mode (Mirror / Primary) and its recent switches. Works whenever the target is SQL Server.</summary>
        public async Task<LegacySyncModeDto> GetModeAsync(CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(TargetConnectionString))
                return new LegacySyncModeDto { Mode = DeltaOperatingMode.Primary };
            return await CreateEngine().ReadModeInfoAsync(ct);
        }

        /// <summary>
        /// Switches the mode immediately. Refused while a run is in progress. For the normal
        /// cutover use StartCutover, which only switches after a clean final sync.
        /// </summary>
        public async Task<LegacySyncModeDto> SetModeAsync(string mode, string changedBy, string reason, CancellationToken ct)
        {
            if (!IsConfigured(out var problem)) throw new InvalidOperationException(problem);
            lock (_gate)
            {
                if (_current != null)
                    throw new InvalidOperationException($"A {_current.Direction} run started at {_current.StartedUtc:u} is in progress. Try again when it has finished, or cancel it.");
            }
            return await CreateEngine().SetModeAsync(mode, changedBy, reason, ct);
        }

        /// <summary>Starts a run in the background and returns immediately.</summary>
        public LegacySyncStartResult TryStart(LegacySyncRunRequest request)
        {
            if (!IsConfigured(out var problem))
                return new LegacySyncStartResult { Started = false, Message = problem };

            lock (_gate)
            {
                if (_current != null)
                {
                    return new LegacySyncStartResult
                    {
                        Started = false,
                        Busy = true,
                        RunId = _current.RunId,
                        Message = $"A {_current.Direction}{(_current.DryRun ? " dry" : "")} run started by {_current.TriggeredBy} at {_current.StartedUtc:u} is still in progress."
                    };
                }

                var report = new LegacySyncRunReport
                {
                    RunId = Guid.NewGuid(),
                    Direction = request.Direction,
                    DryRun = request.DryRun,
                    Cutover = request.Cutover,
                    TriggeredBy = request.TriggeredBy,
                    StartedUtc = DateTime.UtcNow
                };
                _current = report;
                _cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
                var token = _cts.Token;
                _ = Task.Run(() => ExecuteAsync(request, report, token)); // ExecuteAsync never throws; it records the outcome in the report

                return new LegacySyncStartResult
                {
                    Started = true,
                    RunId = report.RunId,
                    Message = request.Cutover
                        ? "Final sync started; the target switches to Primary at the end if every table comes out clean. Poll GET api/LegacySync/status and read CutoverResult."
                        : $"{request.Direction}{(request.DryRun ? " dry" : "")} run started. Poll GET api/LegacySync/status."
                };
            }
        }

        public bool Cancel()
        {
            CancellationTokenSource cts;
            lock (_gate) cts = _cts;
            if (cts == null) return false;
            try
            {
                cts.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false; // finished in the meantime
            }
        }

        public async Task<LegacySyncStatusDto> GetStatusAsync(CancellationToken ct)
        {
            var o = Options;
            var status = new LegacySyncStatusDto
            {
                Enabled = o.Enabled,
                Configured = IsConfigured(out var problem),
                ConfigurationProblem = problem,
                AllowReverseApply = o.AllowReverseApply
            };
            try
            {
                status.Mode = (await GetModeAsync(ct)).Mode;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                status.Mode = "Unknown: " + ex.Message;
            }
            lock (_gate)
            {
                status.Current = _current == null ? null : Snapshot(_current);
                status.History = _history.Select(Snapshot).ToList();
            }
            return status;
        }

        private async Task ExecuteAsync(LegacySyncRunRequest request, LegacySyncRunReport report, CancellationToken ct)
        {
            var engine = CreateEngine();
            try
            {
                _log.LogInformation("LegacySync: {Direction}{Dry} run {RunId} started by {Trigger}",
                    request.Direction, request.DryRun ? " (dry)" : "", report.RunId, request.TriggeredBy);
                await engine.RunAsync(request, report, ct);
                lock (report)
                {
                    report.Status = report.Tables.Any(t => t.Status == "Error") || (report.Cutover && !report.SwitchedToPrimary)
                        ? LegacySyncRunStatuses.CompletedWithErrors
                        : LegacySyncRunStatuses.Succeeded;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                report.Status = LegacySyncRunStatuses.Cancelled;
            }
            catch (Exception ex)
            {
                report.Status = LegacySyncRunStatuses.Failed;
                report.Error = ex.Message;
                _log.LogError(ex, "LegacySync: run {RunId} failed", report.RunId);
            }
            finally
            {
                report.FinishedUtc = DateTime.UtcNow;
                report.CurrentTable = null;

                try
                {
                    await engine.WriteRunLogAsync(report, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "LegacySync: could not write run log for {RunId}", report.RunId);
                }

                LegacySyncTableReport[] tables;
                lock (report) tables = report.Tables.ToArray();
                _log.LogInformation(
                    "LegacySync: {Direction}{Dry} run {RunId} {Status} in {Seconds:F0}s — inserted {Ins}, updated {Upd}, deleted {Del}, " +
                    "target data discarded {Discarded}, conflicts {Conf}, table errors {Err}{Cutover}",
                    report.Direction, report.DryRun ? " (dry)" : "", report.RunId, report.Status,
                    (report.FinishedUtc.Value - report.StartedUtc).TotalSeconds,
                    tables.Sum(t => t.Inserted), tables.Sum(t => t.Updated), tables.Sum(t => t.Deleted),
                    tables.Sum(t => t.DestinationChangesOverwritten + t.DestinationOnlyRemoved),
                    tables.Sum(t => t.Conflicts), tables.Count(t => t.Status == "Error"),
                    report.Cutover ? " — cutover: " + (report.CutoverResult ?? "not reached") : "");

                lock (_gate)
                {
                    _history.AddFirst(report);
                    while (_history.Count > HistorySize) _history.RemoveLast();
                    _current = null;
                    _cts?.Dispose();
                    _cts = null;
                }
            }
        }

        private static LegacySyncRunReport Snapshot(LegacySyncRunReport report)
        {
            lock (report)
            {
                return JsonSerializer.Deserialize<LegacySyncRunReport>(JsonSerializer.Serialize(report));
            }
        }
    }
}
