using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using OCPP.Core.Management.Models.LegacySync;
using static OCPP.Core.Management.Services.LegacySync.LegacySyncSql;
using DeltaOperatingMode = global::OCPP.Core.Database.DeltaOperatingMode;

namespace OCPP.Core.Management.Services.LegacySync
{
    internal sealed class RowState
    {
        public object[] Key;
        public object[] Fingerprint;
        public byte[] Hash;
    }

    internal sealed class LedgerEntry
    {
        public byte[] LegacyHash;
        public byte[] TargetHash;
    }

    internal sealed class LedgerWrite
    {
        public string KeyText;
        public byte[] LegacyHash;
        public byte[] TargetHash;
        public bool Remove;
    }

    internal sealed class TableContext
    {
        public LegacySyncTablePlan Plan;
        public TableSchema Legacy;
        public TableSchema Target;
        public List<SharedColumn> Columns = new List<SharedColumn>();
        public List<SharedColumn> KeyColumns = new List<SharedColumn>();
        public List<SharedColumn> FingerprintColumns = new List<SharedColumn>();
        public List<string> LegacyOnly = new List<string>();
        public List<string> TargetOnly = new List<string>();
        public List<string> TargetRequiredMissing = new List<string>();
        public List<string> LegacyRequiredMissing = new List<string>();
        public List<string> TypeMismatches = new List<string>();
        public string Problem;

        public bool Enabled = true;
        public LegacySyncConflictPolicy Policy;
        public bool PropagateDeletes;

        public List<string> PendingDeletes = new List<string>();
        public long DeleteBlocked;
        public Dictionary<string, RowState> DeleteRows = new Dictionary<string, RowState>(StringComparer.OrdinalIgnoreCase);
        public LegacySyncTableReport Report;

        public string Table => Plan.Table;
        public SharedColumn IdentityOn(SyncSide side) => Columns.FirstOrDefault(c => c.On(side).IsIdentity);
        public TableSchema SchemaOn(SyncSide side) => side == SyncSide.Legacy ? Legacy : Target;
    }

    /// <summary>
    /// Copies rows between the pre-migration (legacy) database and this app's post-migration
    /// (target) database, in either direction.
    ///
    /// Forward runs only happen while the target is in Mirror mode, and make the shared tables an
    /// exact copy of legacy: a row whose SHA-256 (over the shared columns) differs is overwritten,
    /// a row legacy lacks is deleted, and identity tables get legacy's next id. The target never
    /// keeps an id of its own, so no id floor is needed and ids simply continue after the cutover.
    ///
    /// Reverse runs (Primary mode, fallback) use a three-way compare per row: the hash on both
    /// sides and the pair of hashes recorded in legacysync.RowLedger when the row was last synced.
    /// That tells "changed in the target", "changed in legacy", "changed on both" and "deleted"
    /// apart without trusting UpdatedOn columns. Forward runs keep the ledger current for that.
    /// Only keys and hashes cross the network for unchanged rows.
    ///
    /// The legacy database is only read during a forward sync. All bookkeeping lives in the
    /// target database, in the legacysync schema.
    /// </summary>
    public sealed class LegacySyncEngine
    {
        private const int MaxKeyTextLength = 380;
        private const int LedgerSegment = 20_000;

        private readonly LegacySyncOptions _o;
        private readonly string _legacyCs;
        private readonly string _targetCs;
        private readonly ILogger _log;

        public LegacySyncEngine(LegacySyncOptions options, string legacyConnectionString, string targetConnectionString, ILogger logger)
        {
            _o = options;
            _legacyCs = legacyConnectionString;
            _targetCs = targetConnectionString;
            _log = logger;
        }

        private int Timeout => Math.Max(30, _o.CommandTimeoutSeconds);

        // ───────────────────────────── Preflight ─────────────────────────────

        public async Task<LegacySyncPreflightReport> PreflightAsync(CancellationToken ct)
        {
            var rep = new LegacySyncPreflightReport { GeneratedUtc = DateTime.UtcNow };

            await using var legacy = await OpenAsync(_legacyCs, ct);
            await using var target = await OpenAsync(_targetCs, ct);

            var li = await ReadDbInfoAsync(legacy, Timeout, ct);
            var ti = await ReadDbInfoAsync(target, Timeout, ct);
            rep.LegacyServer = li.Server;
            rep.LegacyDatabase = li.Database;
            rep.LegacyCompatibilityLevel = li.CompatibilityLevel;
            rep.LegacyReadCommittedSnapshot = li.ReadCommittedSnapshot;
            rep.LegacyLooksPostMigration = li.LooksPostMigration;
            rep.TargetServer = ti.Server;
            rep.TargetDatabase = ti.Database;
            rep.TargetCompatibilityLevel = ti.CompatibilityLevel;
            rep.TargetLooksPostMigration = ti.LooksPostMigration;
            ValidatePair(li, ti, reverseApply: false, rep.Blockers, rep.Warnings);

            if (!li.ReadCommittedSnapshot)
            {
                rep.Warnings.Add("READ_COMMITTED_SNAPSHOT is off in the legacy database: the sync's hash scans take shared locks " +
                                 "and can briefly block prod writes on big tables. Prefer an off-peak schedule.");
            }

            var legacyTables = await ReadUserTablesAsync(legacy, Timeout, ct);
            var targetTables = await ReadUserTablesAsync(target, Timeout, ct);
            rep.LedgerExists = await BookkeepingExistsAsync(target, Timeout, ct);
            rep.Mode = await ReadModeAsync(target, Timeout, ct);
            if (rep.Mode == DeltaOperatingMode.Primary)
            {
                rep.Warnings.Add("The target is Primary: forward sync is refused. Switch it to Mirror with POST api/LegacySync/mode/mirror " +
                                 "(this pauses its session jobs). In mirror mode every sync makes the shared tables an exact copy of legacy: " +
                                 "the target's own rows and edits there are overwritten or deleted. A forward dry run shows how many.");
            }
            var ledgerCounts = rep.LedgerExists
                ? await ReadLedgerCountsAsync(target, ct)
                : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            var planned = new HashSet<string>(LegacySyncTablePlans.All.Select(p => p.Table), StringComparer.OrdinalIgnoreCase);
            rep.UnplannedLegacyTables = legacyTables.Keys
                .Where(t => !planned.Contains(t) && !LegacySyncTablePlans.IgnoredTables.Contains(t))
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var kv in targetTables.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!legacyTables.ContainsKey(kv.Key) && !planned.Contains(kv.Key) && !LegacySyncTablePlans.IgnoredTables.Contains(kv.Key))
                    rep.TargetOnlyTables[kv.Key] = kv.Value;
            }
            if (rep.UnplannedLegacyTables.Count > 0)
            {
                rep.Warnings.Add("Legacy has tables the sync does not copy: " + string.Join(", ", rep.UnplannedLegacyTables) + ".");
            }

            foreach (var plan in LegacySyncTablePlans.All)
            {
                ct.ThrowIfCancellationRequested();
                var ctx = await BuildContextAsync(plan, legacy, target, ct);
                ApplyTableOptions(ctx, reverse: false);

                var pt = new LegacySyncPreflightTable
                {
                    Table = plan.Table,
                    Mode = plan.Mode.ToString(),
                    Enabled = ctx.Enabled,
                    ExistsInLegacy = ctx.Legacy.Exists,
                    ExistsInTarget = ctx.Target.Exists,
                    LegacyRows = ctx.Legacy.RowCount,
                    TargetRows = ctx.Target.RowCount,
                    KeyColumns = ctx.KeyColumns.Select(k => k.Canonical).ToList(),
                    ColumnsCompared = ctx.Columns.Count,
                    LegacyOnlyColumns = ctx.LegacyOnly,
                    TargetOnlyColumns = ctx.TargetOnly,
                    TargetRequiredMissing = ctx.TargetRequiredMissing,
                    LegacyRequiredMissing = ctx.LegacyRequiredMissing,
                    TypeMismatches = ctx.TypeMismatches,
                    LedgerRows = ledgerCounts.TryGetValue(plan.Table, out var lc) ? lc : 0,
                    Problem = ctx.Problem
                };

                var idCol = ctx.Problem == null ? ctx.IdentityOn(SyncSide.Target) : null;
                if (idCol != null)
                {
                    pt.IdentityColumn = idCol.Canonical;
                    pt.LegacyMaxId = await ScalarInt64Async(legacy,
                        $"SELECT CAST(MAX({Q(idCol.LegacyName)}) AS bigint) FROM {T(plan.Table)};", Timeout, ct);
                    pt.LegacyIdentCurrent = await ScalarInt64Async(legacy,
                        $"SELECT CAST(IDENT_CURRENT({Lit("dbo." + plan.Table)}) AS bigint);", Timeout, ct);
                    pt.TargetMaxId = await ScalarInt64Async(target,
                        $"SELECT CAST(MAX({Q(idCol.TargetName)}) AS bigint) FROM {T(plan.Table)};", Timeout, ct);
                    pt.TargetIdentCurrent = await ScalarInt64Async(target,
                        $"SELECT CAST(IDENT_CURRENT({Lit("dbo." + plan.Table)}) AS bigint);", Timeout, ct);
                    var legacyMax = pt.LegacyMaxId ?? 0;
                    pt.TargetRowsAboveLegacyMax = await ScalarInt64Async(target,
                        $"SELECT COUNT_BIG(*) FROM {T(plan.Table)} WHERE {Q(idCol.TargetName)} > {legacyMax.ToString(CultureInfo.InvariantCulture)};",
                        Timeout, ct);

                    if ((pt.TargetRowsAboveLegacyMax ?? 0) > 0)
                    {
                        rep.Warnings.Add($"{plan.Table}: {pt.TargetRowsAboveLegacyMax} target row(s) have ids above legacy's highest id ({legacyMax}). " +
                                         "The target wrote them itself; a mirror sync deletes them" +
                                         (plan.Mode == LegacySyncMode.AppendOnly ? " once the backfill has caught up" : "") +
                                         ", then sets the target's next id to legacy's next id.");
                    }
                }

                if (pt.TargetRequiredMissing.Count > 0)
                    rep.Warnings.Add($"{plan.Table}: target column(s) {string.Join(", ", pt.TargetRequiredMissing)} are NOT NULL without default and missing in legacy — forward inserts will fail.");
                if (pt.TypeMismatches.Count > 0)
                    rep.Warnings.Add($"{plan.Table}: " + string.Join("; ", pt.TypeMismatches));

                rep.Tables.Add(pt);
            }

            return rep;
        }

        // ───────────────────────────── Run ─────────────────────────────

        public async Task RunAsync(LegacySyncRunRequest req, LegacySyncRunReport report, CancellationToken ct)
        {
            bool reverse = string.Equals(req.Direction, LegacySyncDirections.Reverse, StringComparison.OrdinalIgnoreCase);
            bool dry = req.DryRun;

            await using var legacy = await OpenAsync(_legacyCs, ct);
            await using var target = await OpenAsync(_targetCs, ct);
            await using var ledgerConn = await OpenAsync(_targetCs, ct);
            await using var lockConn = await OpenAsync(_targetCs, ct);

            if (!await TryAppLockAsync(lockConn, ct))
                throw new InvalidOperationException("Another LegacySync run holds the database lock (another app instance?).");

            var li = await ReadDbInfoAsync(legacy, Timeout, ct);
            var ti = await ReadDbInfoAsync(target, Timeout, ct);
            var blockers = new List<string>();
            var warnings = new List<string>();
            ValidatePair(li, ti, reverseApply: reverse && !dry, blockers, warnings);
            lock (report) report.Warnings.AddRange(warnings);
            if (blockers.Count > 0) throw new InvalidOperationException(string.Join(" ", blockers));

            // Checked under the lock: mode switches take the same lock.
            var mode = await ReadModeAsync(target, Timeout, ct);
            report.Mode = mode;
            if (!dry && !reverse && mode != DeltaOperatingMode.Mirror)
            {
                throw new InvalidOperationException(
                    "The target is Primary: a forward sync would overwrite its data with legacy's. " +
                    "Switch it back with POST api/LegacySync/mode/mirror first, or use a dry run to see what that would discard.");
            }
            if (!dry && reverse && mode != DeltaOperatingMode.Primary)
            {
                throw new InvalidOperationException(
                    "The target is still a mirror of legacy: there is nothing of its own to send back. Reverse apply needs Primary mode.");
            }
            if (req.Cutover && (reverse || dry || (req.Tables?.Count ?? 0) > 0))
            {
                throw new InvalidOperationException("A cutover run is a full, real forward run.");
            }

            bool bookkeeping;
            if (dry)
            {
                bookkeeping = await BookkeepingExistsAsync(target, Timeout, ct);
            }
            else
            {
                await EnsureBookkeepingAsync(target, Timeout, ct);
                bookkeeping = true;
            }

            var src = reverse ? target : legacy;
            var dst = reverse ? legacy : target;
            var srcSide = reverse ? SyncSide.Target : SyncSide.Legacy;
            var dstSide = reverse ? SyncSide.Legacy : SyncSide.Target;

            var wanted = new HashSet<string>(req.Tables ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var plans = LegacySyncTablePlans.All.Where(p => wanted.Count == 0 || wanted.Contains(p.Table)).ToList();
            var unknown = wanted
                .Where(name => LegacySyncTablePlans.All.All(p => !string.Equals(p.Table, name, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (var name in unknown)
            {
                lock (report) report.Warnings.Add($"Unknown table '{name}' ignored.");
            }

            var contexts = new List<TableContext>();
            foreach (var plan in plans)
            {
                var ctx = await BuildContextAsync(plan, legacy, target, ct);
                ApplyTableOptions(ctx, reverse);
                contexts.Add(ctx);
            }
            var ordered = OrderByForeignKeys(contexts, await ReadForeignKeysAsync(dst, Timeout, ct));

            // Pass 1: inserts and updates, parents before children.
            foreach (var ctx in ordered)
            {
                ct.ThrowIfCancellationRequested();
                report.CurrentTable = ctx.Table;
                var tr = new LegacySyncTableReport
                {
                    Table = ctx.Table,
                    Mode = ctx.Plan.Mode.ToString(),
                    ColumnsCompared = ctx.Columns.Count,
                    SourceRows = ctx.SchemaOn(srcSide).RowCount,
                    DestinationRows = ctx.SchemaOn(dstSide).RowCount
                };
                ctx.Report = tr;
                var sw = Stopwatch.StartNew();
                try
                {
                    if (!ctx.Enabled)
                    {
                        tr.Status = "Skipped";
                        tr.Message = "Disabled in LegacySync:Tables.";
                    }
                    else if (ctx.Problem != null)
                    {
                        tr.Status = "Skipped";
                        tr.Message = ctx.Problem;
                    }
                    else if (ctx.Plan.Mode == LegacySyncMode.AppendOnly)
                    {
                        if (reverse)
                        {
                            tr.Status = "Skipped";
                            tr.Message = "Append-only log table — not reverse-synced.";
                        }
                        else
                        {
                            await SyncAppendOnlyAsync(ctx, legacy, target, ledgerConn, bookkeeping, dry, unbounded: req.Cutover, ct);
                        }
                    }
                    else
                    {
                        await SyncHashDiffAsync(ctx, src, dst, srcSide, dstSide, ledgerConn, bookkeeping, dry, reverse, report.RunId, ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    tr.Status = "Error";
                    tr.Message = ex.Message;
                    ctx.PendingDeletes.Clear();
                    _log.LogError(ex, "LegacySync {Direction}: table {Table} failed", req.Direction, ctx.Table);
                }
                tr.DurationMs = sw.ElapsedMilliseconds;
                lock (report) report.Tables.Add(tr);
            }

            // Pass 2: deletes, children before parents.
            if (!dry)
            {
                foreach (var ctx in Enumerable.Reverse(ordered))
                {
                    if (ctx.PendingDeletes.Count == 0) continue;
                    ct.ThrowIfCancellationRequested();
                    report.CurrentTable = ctx.Table + " (deletes)";
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        await ApplyDeletesAsync(ctx, dst, dstSide, ledgerConn, reverse, report.RunId, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        ctx.Report.Status = "Error";
                        ctx.Report.Message = "Deletes failed: " + ex.Message;
                        _log.LogError(ex, "LegacySync {Direction}: deletes for {Table} failed", req.Direction, ctx.Table);
                    }
                    ctx.Report.DurationMs += sw.ElapsedMilliseconds;
                }
            }

            // Pass 3 (forward): give each identity table the same next id as legacy, now that the
            // target's own rows are gone. No floor, no gap: after a cutover, ids simply continue.
            if (!reverse)
            {
                foreach (var ctx in ordered)
                {
                    if (!ctx.Enabled || ctx.Problem != null || ctx.Report == null || ctx.IdentityOn(SyncSide.Target) == null) continue;
                    ct.ThrowIfCancellationRequested();
                    report.CurrentTable = ctx.Table + " (identity)";
                    try
                    {
                        ctx.Report.Identity = await AlignIdentityAsync(ctx, legacy, target, apply: !dry, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        ctx.Report.Status = "Error";
                        ctx.Report.Identity = "Failed: " + ex.Message;
                        _log.LogError(ex, "LegacySync: identity alignment for {Table} failed", ctx.Table);
                    }
                }
            }

            report.CurrentTable = null;

            if (req.Cutover)
            {
                report.CurrentTable = "(cutover)";
                await CompleteCutoverAsync(report, ordered, target, req.TriggeredBy, ct);
                report.CurrentTable = null;
            }
        }

        /// <summary>
        /// Switches the target to Primary if the final sync left it an exact copy of legacy.
        /// Runs while the run's lock is held, so no other run or mode switch can interleave.
        /// </summary>
        private async Task CompleteCutoverAsync(LegacySyncRunReport report, List<TableContext> tables, SqlConnection target,
            string triggeredBy, CancellationToken ct)
        {
            var problems = new List<string>();
            foreach (var ctx in tables)
            {
                var tr = ctx.Report;
                if (tr == null) problems.Add($"{ctx.Table}: not processed");
                else if (tr.Status != "Ok") problems.Add($"{ctx.Table}: {tr.Status}{(tr.Message == null ? "" : " — " + tr.Message)}");
                else if (tr.WriteFailures > 0) problems.Add($"{ctx.Table}: {tr.WriteFailures} row(s) could not be written");
                else if (tr.AppendPending > 0) problems.Add($"{ctx.Table}: {tr.AppendPending} row(s) arrived in legacy during the run — legacy is still taking traffic");
            }
            var planned = new HashSet<string>(tables.Select(t => t.Table), StringComparer.OrdinalIgnoreCase);
            foreach (var p in LegacySyncTablePlans.All.Where(p => !planned.Contains(p.Table)))
                problems.Add($"{p.Table}: not in the run");

            if (problems.Count > 0)
            {
                report.CutoverResult = "Not switched — the target stays a Mirror. " + string.Join("; ", problems);
                _log.LogWarning("LegacySync: cutover run {RunId} did not switch to Primary: {Problems}", report.RunId, string.Join("; ", problems));
                return;
            }

            await WriteModeAsync(target, DeltaOperatingMode.Primary, triggeredBy,
                $"Cutover after final sync {report.RunId}", Timeout, ct);
            report.SwitchedToPrimary = true;
            report.CutoverResult = "Switched to Primary. Forward sync is now refused and the session jobs resume.";
            _log.LogWarning("LegacySync: cutover run {RunId} switched the target to Primary", report.RunId);

            var blocked = tables.Sum(t => t.DeleteBlocked);
            if (blocked > 0)
            {
                lock (report)
                    report.Warnings.Add($"{blocked} target-only row(s) could not be deleted (DeleteBlocked, referenced by target-only tables). " +
                                        "They stay; ids continue above them, so nothing collides.");
            }
        }

        /// <summary>Current mode and the last 20 switches.</summary>
        public async Task<LegacySyncModeDto> ReadModeInfoAsync(CancellationToken ct)
        {
            await using var target = await OpenAsync(_targetCs, ct);
            var dto = new LegacySyncModeDto { Mode = await ReadModeAsync(target, Timeout, ct) };
            if (!await ModeTableExistsAsync(target, ct)) return dto;

            using var cmd = Cmd(target, "SELECT TOP (20) Mode, ChangedUtc, ChangedBy, Reason FROM legacysync.ModeHistory ORDER BY Id DESC;", Timeout);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                dto.History.Add(new LegacySyncModeChangeDto
                {
                    Mode = r.GetString(0),
                    ChangedUtc = r.GetDateTime(1),
                    ChangedBy = r.IsDBNull(2) ? null : r.GetString(2),
                    Reason = r.IsDBNull(3) ? null : r.GetString(3)
                });
            }
            dto.IsSet = dto.History.Count > 0;
            return dto;
        }

        /// <summary>
        /// Switches the target's mode, under the same lock as the runs, so it cannot change in the
        /// middle of one (on any app instance). Switching to Mirror needs the legacy database to be
        /// reachable and look right, because the next sync will overwrite the target with it.
        /// </summary>
        public async Task<LegacySyncModeDto> SetModeAsync(string mode, string changedBy, string reason, CancellationToken ct)
        {
            if (mode != DeltaOperatingMode.Mirror && mode != DeltaOperatingMode.Primary)
                throw new ArgumentException("Mode must be Mirror or Primary.", nameof(mode));

            await using (var lockConn = await OpenAsync(_targetCs, ct))
            {
                if (!await TryAppLockAsync(lockConn, ct))
                    throw new InvalidOperationException("A LegacySync run is in progress (possibly on another app instance). Try again when it has finished.");

                await using var target = await OpenAsync(_targetCs, ct);
                if (mode == DeltaOperatingMode.Mirror)
                {
                    await using var legacy = await OpenAsync(_legacyCs, ct);
                    var blockers = new List<string>();
                    ValidatePair(await ReadDbInfoAsync(legacy, Timeout, ct), await ReadDbInfoAsync(target, Timeout, ct),
                        reverseApply: false, blockers, new List<string>());
                    if (blockers.Count > 0) throw new InvalidOperationException(string.Join(" ", blockers));
                }

                await EnsureBookkeepingAsync(target, Timeout, ct);
                var current = await ReadModeAsync(target, Timeout, ct);
                bool neverSet = !await ScalarExistsAsync(target, "SELECT TOP (1) 1 FROM legacysync.ModeHistory;", ct);
                if (current != mode || neverSet)
                {
                    await WriteModeAsync(target, mode, changedBy, reason, Timeout, ct);
                    _log.LogWarning("LegacySync: target switched from {From} to {To} by {By}", current, mode, changedBy);
                }
            }
            return await ReadModeInfoAsync(ct);
        }

        private async Task<bool> ModeTableExistsAsync(SqlConnection conn, CancellationToken ct) =>
            await ScalarExistsAsync(conn, "SELECT 1 WHERE OBJECT_ID(N'legacysync.ModeHistory', N'U') IS NOT NULL;", ct);

        private async Task<bool> ScalarExistsAsync(SqlConnection conn, string sql, CancellationToken ct) =>
            (await ScalarInt64Async(conn, sql, Timeout, ct)) != null;

        /// <summary>Writes the finished report to legacysync.RunLog (real runs only).</summary>
        public async Task WriteRunLogAsync(LegacySyncRunReport report, CancellationToken ct)
        {
            if (report.DryRun) return;
            await using var target = await OpenAsync(_targetCs, ct);
            if (!await BookkeepingExistsAsync(target, Timeout, ct)) return;

            string json;
            lock (report) json = JsonSerializer.Serialize(report);
            using var cmd = Cmd(target, @"
INSERT INTO legacysync.RunLog (RunId, Direction, DryRun, TriggeredBy, StartedUtc, FinishedUtc, Status, ReportJson)
VALUES (@id, @dir, @dry, @by, @start, @end, @status, @json);", Timeout);
            cmd.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = report.RunId;
            cmd.Parameters.Add("@dir", SqlDbType.VarChar, 10).Value = report.Direction ?? "";
            cmd.Parameters.Add("@dry", SqlDbType.Bit).Value = report.DryRun;
            cmd.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = (object)Truncate(report.TriggeredBy, 200) ?? DBNull.Value;
            cmd.Parameters.Add("@start", SqlDbType.DateTime2).Value = report.StartedUtc;
            cmd.Parameters.Add("@end", SqlDbType.DateTime2).Value = (object)report.FinishedUtc ?? DBNull.Value;
            cmd.Parameters.Add("@status", SqlDbType.VarChar, 32).Value = report.Status ?? "";
            cmd.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = json;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // ───────────────────────────── HashDiff ─────────────────────────────

        private async Task SyncHashDiffAsync(TableContext ctx, SqlConnection src, SqlConnection dst, SyncSide srcSide, SyncSide dstSide,
            SqlConnection ledgerConn, bool bookkeeping, bool dry, bool reverse, Guid runId, CancellationToken ct)
        {
            var tr = ctx.Report;
            var srcMap = await LoadRowStatesAsync(src, ctx, srcSide, ct);
            var dstMap = await LoadRowStatesAsync(dst, ctx, dstSide, ct);
            var ledger = bookkeeping
                ? await LoadLedgerAsync(ledgerConn, ctx.Table, ct)
                : new Dictionary<string, LedgerEntry>(StringComparer.OrdinalIgnoreCase);
            tr.SourceRows = srcMap.Count;
            tr.DestinationRows = dstMap.Count;

            var inserts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var updates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ledgerWrites = new List<LedgerWrite>();
            var conflicts = new List<LegacySyncConflictDto>();

            void Conflict(string key, string kind, bool applied)
            {
                tr.Conflicts++;
                if (applied) tr.ConflictsApplied++; else tr.ConflictsSkipped++;
                var c = new LegacySyncConflictDto { Key = key, Kind = kind, Resolution = applied ? "Applied" : "Skipped" };
                if (conflicts.Count < _o.MaxConflictsLogged) conflicts.Add(c);
                if (tr.SampleConflicts.Count < _o.MaxConflictsInReport) tr.SampleConflicts.Add(c);
            }

            void Discarded(string key, string kind)
            {
                if (tr.SampleDiscarded.Count < _o.MaxConflictsInReport)
                    tr.SampleDiscarded.Add(new LegacySyncConflictDto { Key = key, Kind = kind, Resolution = "Applied" });
            }

            var allKeys = new HashSet<string>(srcMap.Keys, StringComparer.OrdinalIgnoreCase);
            allKeys.UnionWith(dstMap.Keys);
            allKeys.UnionWith(ledger.Keys);

            foreach (var k in allKeys)
            {
                srcMap.TryGetValue(k, out var s);
                dstMap.TryGetValue(k, out var d);
                ledger.TryGetValue(k, out var e);
                var sh = s?.Hash;
                var dh = d?.Hash;
                byte[] es = null, ed = null;
                if (e != null)
                {
                    es = reverse ? e.TargetHash : e.LegacyHash;
                    ed = reverse ? e.LegacyHash : e.TargetHash;
                }

                if (k.Length > MaxKeyTextLength)
                {
                    Conflict(Truncate(k, MaxKeyTextLength), "KeyTooLong", false);
                    continue;
                }

                if (sh == null && dh == null)
                {
                    if (e != null) ledgerWrites.Add(new LedgerWrite { KeyText = k, Remove = true });
                    continue;
                }

                if (sh != null && dh != null && HashEq(sh, dh))
                {
                    tr.InSync++;
                    if (e == null) tr.Adopted++;
                    if (e == null || !HashEq(es, sh) || !HashEq(ed, dh)) ledgerWrites.Add(Ledger(k, sh, dh, reverse));
                    continue;
                }

                if (!reverse)
                {
                    // Mirror: the target becomes an exact copy of legacy. Whatever the target did to
                    // this row (or the row itself, if legacy never had it) is discarded, so the target
                    // never holds an id of its own that legacy could hand out later.
                    if (e != null && sh != null && dh != null && HashEq(sh, es) && HashEq(dh, ed))
                    {
                        // Written by an earlier run and untouched on both sides since; the hashes only
                        // differ because a column type differs between the databases.
                        tr.InSync++;
                        continue;
                    }
                    bool targetEdited = e == null ? dh != null : !HashEq(dh, ed);
                    if (sh != null)
                    {
                        if (dh != null) updates.Add(k); else inserts.Add(k);
                        if (targetEdited)
                        {
                            tr.DestinationChangesOverwritten++;
                            Discarded(k, "DestinationChangeOverwritten");
                        }
                    }
                    else
                    {
                        ctx.PendingDeletes.Add(k);
                        ctx.DeleteRows[k] = d;
                        if (e == null)
                        {
                            tr.DestinationOnlyRemoved++;
                            Discarded(k, "DestinationOnlyRemoved");
                        }
                        else if (targetEdited)
                        {
                            tr.DestinationChangesOverwritten++;
                            Discarded(k, "DestinationChangeOverwritten");
                        }
                    }
                    continue;
                }

                // Reverse (target → legacy), from here on.
                if (e == null)
                {
                    if (dh == null) { inserts.Add(k); continue; }
                    if (sh == null) { tr.DestinationOnly++; continue; }

                    // Present on both sides, different, never synced.
                    if (ctx.FingerprintColumns.Count > 0 && !FingerprintEq(s, d))
                    {
                        Conflict(k, "IdentityCollision", false);
                        continue;
                    }
                    bool apply = ctx.Policy == LegacySyncConflictPolicy.SourceWins;
                    if (apply) updates.Add(k);
                    Conflict(k, "DivergedBeforeFirstSync", apply);
                    continue;
                }

                bool srcChanged = !HashEq(sh, es);
                bool dstChanged = !HashEq(dh, ed);
                if (!srcChanged && !dstChanged)
                {
                    tr.InSync++; // differs only in representation (e.g. column types differ); nothing moved since the last sync
                    continue;
                }
                if (!srcChanged)
                {
                    tr.ChangedAtDestinationOnly++;
                    continue;
                }

                string kind = null;
                if (dstChanged)
                {
                    kind = sh == null ? "DeletedAtSourceChangedAtDestination"
                         : dh == null ? "ChangedAtSourceDeletedAtDestination"
                         : "ChangedOnBothSides";
                    if (ctx.Policy == LegacySyncConflictPolicy.Skip)
                    {
                        Conflict(k, kind, false);
                        continue;
                    }
                }

                if (sh != null)
                {
                    if (dh != null) updates.Add(k); else inserts.Add(k);
                    if (kind != null) Conflict(k, kind, true);
                }
                else if (ctx.PropagateDeletes)
                {
                    ctx.PendingDeletes.Add(k);
                    ctx.DeleteRows[k] = d;
                    if (kind != null) Conflict(k, kind, true);
                }
                else
                {
                    tr.DeletesNotPropagated++;
                    ledgerWrites.Add(Ledger(k, null, dh, reverse));
                    if (kind != null) Conflict(k, kind, false);
                }
            }

            if (dry)
            {
                tr.Inserted = inserts.Count;
                tr.Updated = updates.Count;
                tr.Deleted = ctx.PendingDeletes.Count;
                ctx.PendingDeletes.Clear();
                tr.Message = "Dry run — nothing written.";
                return;
            }

            var toCopy = new HashSet<string>(inserts, StringComparer.OrdinalIgnoreCase);
            toCopy.UnionWith(updates);
            if (toCopy.Count > 0)
            {
                await CopyRowsAsync(ctx, src, dst, srcSide, dstSide, toCopy, inserts, srcMap, ledgerConn, reverse, Conflict, ct);
            }

            if (ledgerWrites.Count > 0) await WriteLedgerAsync(ledgerConn, ctx.Table, ledgerWrites, ct);
            if (conflicts.Count > 0) await WriteConflictsAsync(ledgerConn, runId, reverse, ctx.Table, conflicts, ct);
        }

        private async Task CopyRowsAsync(TableContext ctx, SqlConnection src, SqlConnection dst, SyncSide srcSide, SyncSide dstSide,
            HashSet<string> keys, HashSet<string> inserts, Dictionary<string, RowState> srcMap, SqlConnection ledgerConn, bool reverse,
            Action<string, string, bool> conflict, CancellationToken ct)
        {
            var tr = ctx.Report;
            var cols = ctx.Columns;
            int batch = cols.Any(c => c.Legacy.IsMaxBinary || c.Target.IsMaxBinary)
                ? Math.Max(1, _o.LargeRowBatchSize)
                : Math.Max(100, _o.BatchSize);
            int[] keyIdx = ctx.KeyColumns.Select(kc => cols.IndexOf(kc)).ToArray();
            string select = $"SELECT {SelectList("x", cols, srcSide)}, {HashExpr("x", cols, srcSide)} AS [__h] FROM {T(ctx.Table)} AS x";

            DataTable buffer = null;
            var pendingInChunk = 0;

            async Task FlushAsync()
            {
                if (buffer == null || buffer.Rows.Count == 0) return;
                var written = await WriteRowsWithFallbackAsync(ctx, dst, dstSide, buffer, reverse, conflict, ct);
                if (written.Count > 0) await WriteLedgerAsync(ledgerConn, ctx.Table, written, ct);
                foreach (var w in written)
                {
                    if (inserts.Contains(w.KeyText)) tr.Inserted++; else tr.Updated++;
                }
                buffer.Clear();
                pendingInChunk = 0;
            }

            async Task ReadIntoBufferAsync(SqlCommand cmd, bool filter)
            {
                using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    if (buffer == null) buffer = NewRowBuffer(r, cols);
                    var vals = new object[cols.Count + 2];
                    r.GetValues(vals);
                    var key = new object[keyIdx.Length];
                    for (int i = 0; i < keyIdx.Length; i++) key[i] = vals[keyIdx[i]];
                    var kt = KeyText(key);
                    if (filter && !keys.Contains(kt)) continue;
                    vals[cols.Count + 1] = kt;
                    buffer.Rows.Add(vals);
                    if (++pendingInChunk >= batch)
                    {
                        // The reader is on the source connection; writes go to other connections, so this is safe.
                        await FlushAsync();
                    }
                }
            }

            bool fullScan = keys.Count >= _o.FullFetchThreshold * Math.Max(1, srcMap.Count);
            if (fullScan)
            {
                using var cmd = Cmd(src, select, Timeout);
                await ReadIntoBufferAsync(cmd, filter: true);
            }
            else
            {
                int per = Math.Max(1, Math.Min(1000, 2000 / Math.Max(1, ctx.KeyColumns.Count)));
                var keyList = keys.ToList();
                for (int i = 0; i < keyList.Count; i += per)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = keyList.Skip(i).Take(per).Select(k => srcMap[k].Key).ToList();
                    using var cmd = Cmd(src, "", Timeout);
                    cmd.CommandText = select + " WHERE " + KeyFilter(cmd, "x", ctx.KeyColumns, srcSide, chunk);
                    await ReadIntoBufferAsync(cmd, filter: false);
                }
            }
            await FlushAsync();
        }

        /// <summary>Writes a batch; if the batch fails (FK, constraint), retries row by row and reports the failing rows.</summary>
        private async Task<List<LedgerWrite>> WriteRowsWithFallbackAsync(TableContext ctx, SqlConnection dst, SyncSide dstSide, DataTable rows,
            bool reverse, Action<string, string, bool> conflict, CancellationToken ct)
        {
            try
            {
                return await WriteRowsAsync(ctx, dst, dstSide, rows, reverse, ct);
            }
            catch (SqlException ex) when (rows.Rows.Count > 1)
            {
                _log.LogWarning("LegacySync: batch write to {Table} failed ({Error}); retrying row by row", ctx.Table, ex.Message);
            }

            var result = new List<LedgerWrite>();
            foreach (DataRow row in rows.Rows)
            {
                ct.ThrowIfCancellationRequested();
                var single = rows.Clone();
                single.ImportRow(row);
                try
                {
                    result.AddRange(await WriteRowsAsync(ctx, dst, dstSide, single, reverse, ct));
                }
                catch (SqlException ex)
                {
                    var key = Convert.ToString(row["__k"], CultureInfo.InvariantCulture);
                    ctx.Report.WriteFailures++;
                    conflict(key, "WriteFailed: " + Truncate(ex.Message, 30), false);
                    _log.LogWarning("LegacySync: {Table} row {Key} could not be written: {Error}", ctx.Table, key, ex.Message);
                }
            }
            return result;
        }

        private async Task<List<LedgerWrite>> WriteRowsAsync(TableContext ctx, SqlConnection dst, SyncSide dstSide, DataTable rows,
            bool reverse, CancellationToken ct)
        {
            var cols = ctx.Columns;
            string on = string.Join(" AND ", ctx.KeyColumns.Select(k => $"t.{Q(k.NameOn(dstSide))} = s.{Q(k.Canonical)}"));
            var identity = ctx.IdentityOn(dstSide);
            var updatable = cols.Where(c => !ctx.KeyColumns.Contains(c) && !c.On(dstSide).IsIdentity).ToList();

            var sql = new StringBuilder("SET NOCOUNT ON;\n");
            if (updatable.Count > 0)
            {
                sql.Append("UPDATE t SET ")
                   .Append(string.Join(", ", updatable.Select(c => $"t.{Q(c.NameOn(dstSide))} = s.{Q(c.Canonical)}")))
                   .Append($" FROM {T(ctx.Table)} AS t INNER JOIN #ls_stage AS s ON {on};\n");
            }
            if (identity != null) sql.Append($"SET IDENTITY_INSERT {T(ctx.Table)} ON;\n");
            sql.Append($"INSERT INTO {T(ctx.Table)} ({string.Join(", ", cols.Select(c => Q(c.NameOn(dstSide))))}) ")
               .Append($"SELECT {string.Join(", ", cols.Select(c => "s." + Q(c.Canonical)))} FROM #ls_stage AS s ")
               .Append($"WHERE NOT EXISTS (SELECT 1 FROM {T(ctx.Table)} AS t WHERE {on});\n");
            if (identity != null) sql.Append($"SET IDENTITY_INSERT {T(ctx.Table)} OFF;\n");
            sql.Append($"SELECT s.[__k], s.[__h], {HashExpr("t", cols, dstSide)} AS [__dh] FROM #ls_stage AS s INNER JOIN {T(ctx.Table)} AS t ON {on};\n");
            sql.Append("DROP TABLE #ls_stage;");

            var written = new List<LedgerWrite>();
            using var tx = dst.BeginTransaction();
            try
            {
                await CreateStageAsync(dst, tx, ctx, dstSide, withSyncColumns: true, ct);
                await BulkCopyAsync(dst, tx, "#ls_stage", rows, ct);
                using (var cmd = Cmd(dst, sql.ToString(), Timeout, tx))
                using (var r = await cmd.ExecuteReaderAsync(ct))
                {
                    while (await r.ReadAsync(ct))
                    {
                        var k = r.GetString(0);
                        var sh = r.IsDBNull(1) ? null : (byte[])r.GetValue(1);
                        var dh = r.IsDBNull(2) ? null : (byte[])r.GetValue(2);
                        written.Add(Ledger(k, sh, dh, reverse));
                    }
                }
                tx.Commit();
            }
            catch
            {
                TryRollback(tx);
                throw;
            }
            return written;
        }

        private async Task ApplyDeletesAsync(TableContext ctx, SqlConnection dst, SyncSide dstSide, SqlConnection ledgerConn,
            bool reverse, Guid runId, CancellationToken ct)
        {
            var tr = ctx.Report;
            var removed = new List<LedgerWrite>();
            var conflicts = new List<LegacySyncConflictDto>();
            int per = Math.Max(1, Math.Min(1000, 2000 / Math.Max(1, ctx.KeyColumns.Count)));

            async Task<bool> DeleteAsync(List<string> keys)
            {
                using var tx = dst.BeginTransaction();
                try
                {
                    using var cmd = Cmd(dst, "", Timeout, tx);
                    cmd.CommandText = $"DELETE x FROM {T(ctx.Table)} AS x WHERE " +
                                      KeyFilter(cmd, "x", ctx.KeyColumns, dstSide, keys.Select(k => ctx.DeleteRows[k].Key).ToList());
                    await cmd.ExecuteNonQueryAsync(ct);
                    tx.Commit();
                    return true;
                }
                catch (SqlException ex)
                {
                    TryRollback(tx);
                    if (keys.Count > 1) return false;
                    conflicts.Add(new LegacySyncConflictDto { Key = keys[0], Kind = "DeleteBlocked", Resolution = "Skipped" });
                    ctx.DeleteBlocked++;
                    tr.Conflicts++;
                    tr.ConflictsSkipped++;
                    if (tr.SampleConflicts.Count < _o.MaxConflictsInReport)
                        tr.SampleConflicts.Add(conflicts[conflicts.Count - 1]);
                    _log.LogWarning("LegacySync: delete of {Table} row {Key} blocked: {Error}", ctx.Table, keys[0], ex.Message);
                    return true; // handled
                }
            }

            for (int i = 0; i < ctx.PendingDeletes.Count; i += per)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = ctx.PendingDeletes.Skip(i).Take(per).ToList();
                if (await DeleteAsync(chunk))
                {
                    var blocked = new HashSet<string>(conflicts.Select(c => c.Key), StringComparer.OrdinalIgnoreCase);
                    foreach (var k in chunk.Where(k => !blocked.Contains(k)))
                    {
                        removed.Add(new LedgerWrite { KeyText = k, Remove = true });
                        tr.Deleted++;
                    }
                    continue;
                }
                foreach (var k in chunk)
                {
                    int before = conflicts.Count;
                    await DeleteAsync(new List<string> { k });
                    if (conflicts.Count == before)
                    {
                        removed.Add(new LedgerWrite { KeyText = k, Remove = true });
                        tr.Deleted++;
                    }
                }
            }

            if (removed.Count > 0) await WriteLedgerAsync(ledgerConn, ctx.Table, removed, ct);
            if (conflicts.Count > 0) await WriteConflictsAsync(ledgerConn, runId, reverse, ctx.Table, conflicts, ct);
        }

        // ───────────────────────────── AppendOnly ─────────────────────────────

        private async Task SyncAppendOnlyAsync(TableContext ctx, SqlConnection legacy, SqlConnection target, SqlConnection ledgerConn,
            bool bookkeeping, bool dry, bool unbounded, CancellationToken ct)
        {
            var tr = ctx.Report;
            var key = ctx.KeyColumns[0];
            var cols = ctx.Columns;
            long cap = unbounded ? long.MaxValue : Math.Max(1, _o.AppendOnlyMaxRowsPerRun);
            long last = bookkeeping
                ? await ScalarInt64Async(ledgerConn,
                      $"SELECT LastAppendKey FROM legacysync.TableState WHERE TableName = {Lit(ctx.Table)};", Timeout, ct) ?? 0
                : 0;
            string pendingSql(long from) =>
                $"SELECT COUNT_BIG(*) FROM {T(ctx.Table)} WHERE {Q(key.LegacyName)} > {from.ToString(CultureInfo.InvariantCulture)};";
            string aboveSql(long from) =>
                $"SELECT COUNT_BIG(*) FROM {T(ctx.Table)} WHERE {Q(key.TargetName)} > {from.ToString(CultureInfo.InvariantCulture)};";

            if (dry)
            {
                tr.AppendPending = await ScalarInt64Async(legacy, pendingSql(last), Timeout, ct) ?? 0;
                tr.Inserted = Math.Min(tr.AppendPending, cap);
                if (tr.AppendPending <= cap)
                {
                    var legacyMax = await ScalarInt64Async(legacy,
                        $"SELECT CAST(MAX({Q(key.LegacyName)}) AS bigint) FROM {T(ctx.Table)};", Timeout, ct) ?? 0;
                    tr.DestinationOnlyRemoved = await ScalarInt64Async(target, aboveSql(Math.Max(last, legacyMax)), Timeout, ct) ?? 0;
                    tr.Deleted = tr.DestinationOnlyRemoved;
                }
                tr.Message = $"Dry run — high-water mark {last}. Target rows that share a key with a copied legacy row are replaced.";
                return;
            }

            int batch = Math.Max(100, _o.BatchSize);
            long copied = 0;
            var identity = ctx.IdentityOn(SyncSide.Target);
            // Mirror: a target row with the same key is the target's own (legacy rows are copied
            // once, in key order) — replace it with legacy's.
            string insertSql =
                "SET NOCOUNT ON; DECLARE @n int, @d int;\n" +
                $"DELETE t FROM {T(ctx.Table)} AS t INNER JOIN #ls_stage AS s ON t.{Q(key.TargetName)} = s.{Q(key.Canonical)};\n" +
                "SET @d = @@ROWCOUNT;\n" +
                (identity != null ? $"SET IDENTITY_INSERT {T(ctx.Table)} ON;\n" : "") +
                $"INSERT INTO {T(ctx.Table)} ({string.Join(", ", cols.Select(c => Q(c.TargetName)))}) " +
                $"SELECT {string.Join(", ", cols.Select(c => "s." + Q(c.Canonical)))} FROM #ls_stage AS s;\n" +
                "SET @n = @@ROWCOUNT;\n" +
                (identity != null ? $"SET IDENTITY_INSERT {T(ctx.Table)} OFF;\n" : "") +
                "DROP TABLE #ls_stage; SELECT CAST(@n AS bigint), CAST(@d AS bigint);";

            while (copied < cap)
            {
                ct.ThrowIfCancellationRequested();
                int take = (int)Math.Min(batch, cap - copied);

                DataTable rows;
                using (var cmd = Cmd(legacy,
                           $"SELECT TOP (@n) {SelectList("x", cols, SyncSide.Legacy)} FROM {T(ctx.Table)} AS x " +
                           $"WHERE x.{Q(key.LegacyName)} > @last ORDER BY x.{Q(key.LegacyName)};", Timeout))
                {
                    cmd.Parameters.Add("@n", SqlDbType.Int).Value = take;
                    cmd.Parameters.Add("@last", SqlDbType.BigInt).Value = last;
                    using var r = await cmd.ExecuteReaderAsync(ct);
                    rows = new DataTable();
                    rows.Load(r);
                }
                if (rows.Rows.Count == 0) break;

                long maxKey = rows.Rows.Cast<DataRow>().Max(row => Convert.ToInt64(row[key.Canonical], CultureInfo.InvariantCulture));
                long inserted = 0, replaced = 0;
                using (var tx = target.BeginTransaction())
                {
                    try
                    {
                        await CreateStageAsync(target, tx, ctx, SyncSide.Target, withSyncColumns: false, ct);
                        await BulkCopyAsync(target, tx, "#ls_stage", rows, ct);
                        using (var cmd = Cmd(target, insertSql, Timeout, tx))
                        using (var r = await cmd.ExecuteReaderAsync(ct))
                        {
                            if (await r.ReadAsync(ct))
                            {
                                inserted = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                                replaced = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                            }
                        }
                        tx.Commit();
                    }
                    catch
                    {
                        TryRollback(tx);
                        throw;
                    }
                }

                using (var cmd = Cmd(ledgerConn, @"
UPDATE legacysync.TableState SET LastAppendKey = @k, LastRunUtc = SYSUTCDATETIME() WHERE TableName = @t;
IF @@ROWCOUNT = 0 INSERT INTO legacysync.TableState (TableName, LastAppendKey, LastRunUtc) VALUES (@t, @k, SYSUTCDATETIME());", Timeout))
                {
                    cmd.Parameters.Add("@t", SqlDbType.VarChar, 64).Value = ctx.Table;
                    cmd.Parameters.Add("@k", SqlDbType.BigInt).Value = maxKey;
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                tr.Inserted += inserted - replaced;
                tr.Updated += replaced;
                tr.DestinationChangesOverwritten += replaced;
                copied += rows.Rows.Count;
                last = maxKey;
                if (rows.Rows.Count < take) break;
            }

            tr.AppendPending = await ScalarInt64Async(legacy, pendingSql(last), Timeout, ct) ?? 0;

            // Caught up: every legacy row up to `last` is in the target, so a target row above it
            // was written by the target itself. Delete it, so the identity can follow legacy's.
            if (tr.AppendPending == 0)
            {
                const int deleteBatch = 50_000;
                string deleteSql =
                    $"DELETE TOP (@n) FROM {T(ctx.Table)} WHERE {Q(key.TargetName)} > @last; SELECT CAST(@@ROWCOUNT AS bigint);";
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    long removed;
                    using (var cmd = Cmd(target, deleteSql, Timeout))
                    {
                        cmd.Parameters.Add("@n", SqlDbType.Int).Value = deleteBatch;
                        cmd.Parameters.Add("@last", SqlDbType.BigInt).Value = last;
                        var v = await cmd.ExecuteScalarAsync(ct);
                        removed = v == null || v == DBNull.Value ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
                    }
                    tr.DestinationOnlyRemoved += removed;
                    tr.Deleted += removed;
                    if (removed < deleteBatch) break;
                }
            }

            tr.Message = $"High-water mark {last}.";
        }

        // ───────────────────────────── Context / schema ─────────────────────────────

        private async Task<TableContext> BuildContextAsync(LegacySyncTablePlan plan, SqlConnection legacy, SqlConnection target, CancellationToken ct)
        {
            var ctx = new TableContext
            {
                Plan = plan,
                Legacy = await ReadTableSchemaAsync(legacy, plan.Table, Timeout, ct),
                Target = await ReadTableSchemaAsync(target, plan.Table, Timeout, ct)
            };
            if (!ctx.Legacy.Exists || !ctx.Target.Exists)
            {
                ctx.Problem = !ctx.Legacy.Exists && !ctx.Target.Exists ? "Table missing on both sides."
                    : !ctx.Legacy.Exists ? "Table missing in legacy." : "Table missing in target.";
                return ctx;
            }

            static bool Syncable(ColumnInfo c) => c != null && !c.IsComputed && c.TypeName != "timestamp";

            var shared = new List<SharedColumn>();
            foreach (var tc in ctx.Target.Columns.Where(Syncable))
            {
                var lc = ctx.Legacy.Find(tc.Name);
                if (!Syncable(lc))
                {
                    ctx.TargetOnly.Add(tc.Name);
                    if (!tc.IsNullable && !tc.HasDefault && !tc.IsIdentity) ctx.TargetRequiredMissing.Add(tc.Name);
                    continue;
                }
                shared.Add(new SharedColumn { LegacyName = lc.Name, TargetName = tc.Name, Legacy = lc, Target = tc });
                if (!string.Equals(lc.TypeDisplay, tc.TypeDisplay, StringComparison.OrdinalIgnoreCase) || lc.IsNullable != tc.IsNullable)
                {
                    ctx.TypeMismatches.Add($"{tc.Name}: legacy {lc.TypeDisplay}{(lc.IsNullable ? " NULL" : " NOT NULL")} vs target {tc.TypeDisplay}{(tc.IsNullable ? " NULL" : " NOT NULL")}");
                }
            }
            foreach (var lc in ctx.Legacy.Columns.Where(Syncable))
            {
                if (Syncable(ctx.Target.Find(lc.Name))) continue;
                ctx.LegacyOnly.Add(lc.Name);
                if (!lc.IsNullable && !lc.HasDefault && !lc.IsIdentity) ctx.LegacyRequiredMissing.Add(lc.Name);
            }
            ctx.Columns = shared.OrderBy(c => c.Canonical, StringComparer.Ordinal).ToList();

            if (ctx.Target.PrimaryKey.Count == 0)
            {
                ctx.Problem = "Target table has no primary key.";
                return ctx;
            }
            foreach (var pk in ctx.Target.PrimaryKey)
            {
                var c = ctx.Columns.FirstOrDefault(x => string.Equals(x.TargetName, pk, StringComparison.OrdinalIgnoreCase));
                if (c == null)
                {
                    ctx.Problem = $"Primary key column {pk} does not exist in legacy.";
                    return ctx;
                }
                ctx.KeyColumns.Add(c);
            }
            if (!ctx.Legacy.PrimaryKey.Select(x => x.ToUpperInvariant()).OrderBy(x => x)
                    .SequenceEqual(ctx.Target.PrimaryKey.Select(x => x.ToUpperInvariant()).OrderBy(x => x)))
            {
                ctx.TypeMismatches.Add($"Primary key differs: legacy ({string.Join(", ", ctx.Legacy.PrimaryKey)}) vs target ({string.Join(", ", ctx.Target.PrimaryKey)}); target key is used.");
            }

            foreach (var fp in plan.Fingerprint)
            {
                var c = ctx.Columns.FirstOrDefault(x => string.Equals(x.TargetName, fp, StringComparison.OrdinalIgnoreCase));
                if (c != null) ctx.FingerprintColumns.Add(c);
            }

            if (plan.Mode == LegacySyncMode.AppendOnly)
            {
                var intTypes = new[] { "int", "bigint", "smallint", "tinyint" };
                if (ctx.KeyColumns.Count != 1 || !intTypes.Contains(ctx.KeyColumns[0].Legacy.TypeName))
                    ctx.Problem = "AppendOnly needs a single integer primary key.";
            }
            return ctx;
        }

        private void ApplyTableOptions(TableContext ctx, bool reverse)
        {
            var ov = _o.OverrideFor(ctx.Table);
            ctx.Enabled = ov?.Enabled ?? true;
            // Policy and PropagateDeletes only drive the reverse three-way compare. Forward is a
            // mirror: legacy always wins and every row legacy lacks is deleted.
            ctx.Policy = reverse ? _o.ReverseConflictPolicy : LegacySyncConflictPolicy.SourceWins;
            ctx.PropagateDeletes = !reverse || _o.ReversePropagateDeletes;
        }

        private static List<TableContext> OrderByForeignKeys(List<TableContext> contexts, List<(string Child, string Parent)> fks)
        {
            var names = new HashSet<string>(contexts.Select(c => c.Table), StringComparer.OrdinalIgnoreCase);
            var parents = contexts.ToDictionary(c => c.Table, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
            foreach (var (child, parent) in fks)
            {
                if (names.Contains(child) && names.Contains(parent) && !string.Equals(child, parent, StringComparison.OrdinalIgnoreCase))
                    parents[child].Add(parent);
            }

            var result = new List<TableContext>();
            var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var remaining = new List<TableContext>(contexts);
            while (remaining.Count > 0)
            {
                var next = remaining.FirstOrDefault(c => parents[c.Table].All(placed.Contains)) ?? remaining[0]; // cycle: fall back to plan order
                result.Add(next);
                placed.Add(next.Table);
                remaining.Remove(next);
            }
            return result;
        }

        private static void ValidatePair(DbInfo legacy, DbInfo target, bool reverseApply, List<string> blockers, List<string> warnings)
        {
            if (string.Equals(legacy.Server, target.Server, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(legacy.Database, target.Database, StringComparison.OrdinalIgnoreCase))
            {
                blockers.Add($"ConnectionStrings:LegacySqlServer and ConnectionStrings:SqlServer both point to {target.Server}/{target.Database}.");
            }
            if (!target.LooksPostMigration)
            {
                blockers.Add($"Target {target.Server}/{target.Database} has no {LegacySyncTablePlans.PostMigrationMarkerTable} table — it is not a post-migration database.");
            }
            if (legacy.LooksPostMigration)
            {
                var msg = $"Legacy {legacy.Server}/{legacy.Database} already has post-migration tables — check that LegacySqlServer points at the pre-migration prod database.";
                if (reverseApply) blockers.Add(msg + " Refusing to write to it.");
                else warnings.Add(msg);
            }
        }

        // ───────────────────────────── Reads ─────────────────────────────

        private async Task<Dictionary<string, RowState>> LoadRowStatesAsync(SqlConnection conn, TableContext ctx, SyncSide side, CancellationToken ct)
        {
            int kc = ctx.KeyColumns.Count, fc = ctx.FingerprintColumns.Count;
            var sql = new StringBuilder("SELECT ").Append(SelectList("x", ctx.KeyColumns, side));
            if (fc > 0) sql.Append(", ").Append(string.Join(", ", ctx.FingerprintColumns.Select((c, i) => $"x.{Q(c.NameOn(side))} AS [__fp{i}]")));
            sql.Append(", ").Append(HashExpr("x", ctx.Columns, side)).Append(" AS [__h] FROM ").Append(T(ctx.Table)).Append(" AS x;");

            var map = new Dictionary<string, RowState>(StringComparer.OrdinalIgnoreCase);
            using var cmd = Cmd(conn, sql.ToString(), Timeout);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var key = new object[kc];
                for (int i = 0; i < kc; i++) key[i] = r.GetValue(i);
                var fp = new object[fc];
                for (int i = 0; i < fc; i++) fp[i] = r.GetValue(kc + i);
                map[KeyText(key)] = new RowState
                {
                    Key = key,
                    Fingerprint = fp,
                    Hash = r.IsDBNull(kc + fc) ? null : (byte[])r.GetValue(kc + fc)
                };
            }
            return map;
        }

        private async Task<Dictionary<string, LedgerEntry>> LoadLedgerAsync(SqlConnection conn, string table, CancellationToken ct)
        {
            var map = new Dictionary<string, LedgerEntry>(StringComparer.OrdinalIgnoreCase);
            using var cmd = Cmd(conn, "SELECT KeyText, LegacyHash, TargetHash FROM legacysync.RowLedger WHERE TableName = @t;", Timeout);
            cmd.Parameters.Add("@t", SqlDbType.VarChar, 64).Value = table;
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                map[r.GetString(0)] = new LedgerEntry
                {
                    LegacyHash = r.IsDBNull(1) ? null : (byte[])r.GetValue(1),
                    TargetHash = r.IsDBNull(2) ? null : (byte[])r.GetValue(2)
                };
            }
            return map;
        }

        private async Task<Dictionary<string, long>> ReadLedgerCountsAsync(SqlConnection conn, CancellationToken ct)
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            using var cmd = Cmd(conn, "SELECT TableName, COUNT_BIG(*) FROM legacysync.RowLedger GROUP BY TableName;", Timeout);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) map[r.GetString(0)] = r.GetInt64(1);
            return map;
        }

        // ───────────────────────────── Writes ─────────────────────────────

        private async Task CreateStageAsync(SqlConnection conn, SqlTransaction tx, TableContext ctx, SyncSide side, bool withSyncColumns, CancellationToken ct)
        {
            var sql = new StringBuilder("IF OBJECT_ID(N'tempdb..#ls_stage') IS NOT NULL DROP TABLE #ls_stage;\n")
                .Append($"SELECT TOP (0) {SelectList("t", ctx.Columns, side)} INTO #ls_stage FROM {T(ctx.Table)} AS t;\n");
            if (withSyncColumns) sql.Append("ALTER TABLE #ls_stage ADD [__h] varbinary(32) NULL, [__k] nvarchar(450) NULL;");
            await ExecAsync(conn, sql.ToString(), Timeout, ct, tx);
        }

        private async Task BulkCopyAsync(SqlConnection conn, SqlTransaction tx, string destination, DataTable rows, CancellationToken ct)
        {
            using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls, tx)
            {
                DestinationTableName = destination,
                BulkCopyTimeout = Timeout
            };
            foreach (DataColumn c in rows.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            await bulk.WriteToServerAsync(rows, ct);
        }

        private async Task WriteLedgerAsync(SqlConnection conn, string table, List<LedgerWrite> writes, CancellationToken ct)
        {
            for (int i = 0; i < writes.Count; i += LedgerSegment)
            {
                ct.ThrowIfCancellationRequested();
                var dt = new DataTable();
                dt.Columns.Add("KeyText", typeof(string));
                dt.Columns.Add("LegacyHash", typeof(byte[]));
                dt.Columns.Add("TargetHash", typeof(byte[]));
                dt.Columns.Add("Op", typeof(byte));
                foreach (var w in writes.Skip(i).Take(LedgerSegment))
                {
                    dt.Rows.Add(w.KeyText, (object)w.LegacyHash ?? DBNull.Value, (object)w.TargetHash ?? DBNull.Value, w.Remove ? (byte)2 : (byte)1);
                }

                using var tx = conn.BeginTransaction();
                try
                {
                    await ExecAsync(conn, @"
IF OBJECT_ID(N'tempdb..#ls_ledger') IS NOT NULL DROP TABLE #ls_ledger;
CREATE TABLE #ls_ledger (KeyText nvarchar(380) NOT NULL, LegacyHash varbinary(32) NULL, TargetHash varbinary(32) NULL, Op tinyint NOT NULL);",
                        Timeout, ct, tx);
                    await BulkCopyAsync(conn, tx, "#ls_ledger", dt, ct);
                    using (var cmd = Cmd(conn, @"
SET NOCOUNT ON;
DELETE l FROM legacysync.RowLedger AS l INNER JOIN #ls_ledger AS x ON l.TableName = @t AND l.KeyText = x.KeyText WHERE x.Op = 2;
UPDATE l SET l.LegacyHash = x.LegacyHash, l.TargetHash = x.TargetHash, l.SyncedAtUtc = SYSUTCDATETIME()
FROM legacysync.RowLedger AS l INNER JOIN #ls_ledger AS x ON l.TableName = @t AND l.KeyText = x.KeyText WHERE x.Op = 1;
INSERT INTO legacysync.RowLedger (TableName, KeyText, LegacyHash, TargetHash, SyncedAtUtc)
SELECT @t, x.KeyText, x.LegacyHash, x.TargetHash, SYSUTCDATETIME() FROM #ls_ledger AS x
WHERE x.Op = 1 AND NOT EXISTS (SELECT 1 FROM legacysync.RowLedger AS l WHERE l.TableName = @t AND l.KeyText = x.KeyText);
DROP TABLE #ls_ledger;", Timeout, tx))
                    {
                        cmd.Parameters.Add("@t", SqlDbType.VarChar, 64).Value = table;
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    tx.Commit();
                }
                catch
                {
                    TryRollback(tx);
                    throw;
                }
            }
        }

        private async Task WriteConflictsAsync(SqlConnection conn, Guid runId, bool reverse, string table, List<LegacySyncConflictDto> conflicts, CancellationToken ct)
        {
            var dt = new DataTable();
            dt.Columns.Add("RunId", typeof(Guid));
            dt.Columns.Add("Direction", typeof(string));
            dt.Columns.Add("TableName", typeof(string));
            dt.Columns.Add("KeyText", typeof(string));
            dt.Columns.Add("Kind", typeof(string));
            dt.Columns.Add("Resolution", typeof(string));
            dt.Columns.Add("DetectedUtc", typeof(DateTime));
            var now = DateTime.UtcNow;
            var dir = reverse ? LegacySyncDirections.Reverse : LegacySyncDirections.Forward;
            foreach (var c in conflicts)
            {
                dt.Rows.Add(runId, dir, table, Truncate(c.Key, MaxKeyTextLength), Truncate(c.Kind, 48), Truncate(c.Resolution, 16), now);
            }
            try
            {
                using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "legacysync.Conflicts", BulkCopyTimeout = Timeout };
                foreach (DataColumn c in dt.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
                await bulk.WriteToServerAsync(dt, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "LegacySync: could not record conflicts for {Table}", table);
            }
        }

        /// <summary>
        /// Sets the target's identity to the last id legacy handed out (never below the target's own
        /// highest id), so the next id the target generates is exactly the one legacy would have
        /// generated. Copying with IDENTITY_INSERT only ever raises the target's identity, and the
        /// target's own deleted rows would otherwise leave it too high.
        /// </summary>
        private async Task<string> AlignIdentityAsync(TableContext ctx, SqlConnection legacy, SqlConnection target, bool apply, CancellationToken ct)
        {
            var col = ctx.IdentityOn(SyncSide.Target);
            string name = Lit("dbo." + ctx.Table);
            long? legacyLast = ctx.IdentityOn(SyncSide.Legacy) != null
                ? await ScalarInt64Async(legacy, $"SELECT CAST(IDENT_CURRENT({name}) AS bigint);", Timeout, ct)
                : await ScalarInt64Async(legacy, $"SELECT CAST(MAX({Q(col.LegacyName)}) AS bigint) FROM {T(ctx.Table)};", Timeout, ct);
            long? targetMax = await ScalarInt64Async(target, $"SELECT CAST(MAX({Q(col.TargetName)}) AS bigint) FROM {T(ctx.Table)};", Timeout, ct);
            long? targetCurrent = await ScalarInt64Async(target, $"SELECT CAST(IDENT_CURRENT({name}) AS bigint);", Timeout, ct);

            if (!apply)
            {
                // The target's own rows are still there on a dry run; a real run deletes them first.
                return legacyLast == null
                    ? $"Legacy is empty; target identity stays at {targetCurrent}."
                    : targetCurrent == legacyLast
                        ? $"Aligned — next id {legacyLast + 1}."
                        : $"Would set the target's last id from {targetCurrent} to {legacyLast} (next id {legacyLast + 1}), " +
                          "or to the target's highest remaining id if that is higher.";
            }

            if (targetMax == null && legacyLast == null) return $"Both tables are empty; identity left at {targetCurrent}.";
            long want = Math.Max(legacyLast ?? 0, targetMax ?? 0);
            if (want <= 0) return $"Identity left at {targetCurrent}.";
            string suffix = targetMax > (legacyLast ?? 0)
                ? $" The target still has rows up to {targetMax} that are not in legacy (see DeleteBlocked)."
                : "";
            if (targetCurrent == want) return $"Aligned — next id {want + 1}.{suffix}";

            await ExecAsync(target,
                $"DBCC CHECKIDENT ({name}, RESEED, {want.ToString(CultureInfo.InvariantCulture)}) WITH NO_INFOMSGS;", Timeout, ct);
            _log.LogInformation("LegacySync: {Table} identity set from {From} to {To}", ctx.Table, targetCurrent, want);
            return $"Set from {targetCurrent} to {want} — next id {want + 1}.{suffix}";
        }

        private async Task<bool> TryAppLockAsync(SqlConnection conn, CancellationToken ct)
        {
            var r = await ScalarInt64Async(conn, @"
DECLARE @r int;
EXEC @r = sp_getapplock @Resource = N'HyCharge.LegacySync', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0;
SELECT CAST(@r AS bigint);", Timeout, ct);
            return r >= 0;
        }

        // ───────────────────────────── Helpers ─────────────────────────────

        private static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken ct)
        {
            var csb = new SqlConnectionStringBuilder(connectionString) { ApplicationName = "HyCharge.LegacySync" };
            var conn = new SqlConnection(csb.ConnectionString);
            await conn.OpenAsync(ct);
            return conn;
        }

        private static DataTable NewRowBuffer(SqlDataReader r, List<SharedColumn> cols)
        {
            var dt = new DataTable();
            for (int i = 0; i < cols.Count; i++) dt.Columns.Add(cols[i].Canonical, r.GetFieldType(i));
            dt.Columns.Add("__h", typeof(byte[]));
            dt.Columns.Add("__k", typeof(string));
            return dt;
        }

        /// <summary>Builds "x.[k] IN (@k0, ...)" or "(x.[a] = @k0_0 AND x.[b] = @k0_1) OR ..." and adds the parameters.</summary>
        private static string KeyFilter(SqlCommand cmd, string alias, List<SharedColumn> keyCols, SyncSide side, List<object[]> keys)
        {
            var sb = new StringBuilder();
            if (keyCols.Count == 1)
            {
                sb.Append(alias).Append('.').Append(Q(keyCols[0].NameOn(side))).Append(" IN (");
                for (int i = 0; i < keys.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    var p = "@k" + i.ToString(CultureInfo.InvariantCulture);
                    sb.Append(p);
                    cmd.Parameters.AddWithValue(p, keys[i][0] ?? DBNull.Value);
                }
                return sb.Append(')').ToString();
            }

            for (int i = 0; i < keys.Count; i++)
            {
                if (i > 0) sb.Append(" OR ");
                sb.Append('(');
                for (int j = 0; j < keyCols.Count; j++)
                {
                    if (j > 0) sb.Append(" AND ");
                    var p = "@k" + i.ToString(CultureInfo.InvariantCulture) + "_" + j.ToString(CultureInfo.InvariantCulture);
                    sb.Append(alias).Append('.').Append(Q(keyCols[j].NameOn(side))).Append(" = ").Append(p);
                    cmd.Parameters.AddWithValue(p, keys[i][j] ?? DBNull.Value);
                }
                sb.Append(')');
            }
            return sb.ToString();
        }

        private static LedgerWrite Ledger(string key, byte[] srcHash, byte[] dstHash, bool reverse) => new LedgerWrite
        {
            KeyText = key,
            LegacyHash = reverse ? dstHash : srcHash,
            TargetHash = reverse ? srcHash : dstHash
        };

        internal static string KeyText(object[] values)
        {
            if (values.Length == 1) return KeyPart(values[0]);
            return string.Join("\u001F", values.Select(KeyPart));
        }

        private static string KeyPart(object v) =>
            v == null || v == DBNull.Value ? ""
            : v is string s ? s
            : v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture)
            : v.ToString();

        private static bool HashEq(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == null && b == null;
            return a.AsSpan().SequenceEqual(b);
        }

        private static bool FingerprintEq(RowState a, RowState b)
        {
            for (int i = 0; i < a.Fingerprint.Length; i++)
            {
                var x = a.Fingerprint[i];
                var y = b.Fingerprint[i];
                bool xn = x == null || x == DBNull.Value, yn = y == null || y == DBNull.Value;
                if (xn || yn)
                {
                    if (xn != yn) return false;
                    continue;
                }
                if (x is string xs && y is string ys)
                {
                    if (!string.Equals(xs, ys, StringComparison.OrdinalIgnoreCase)) return false;
                    continue;
                }
                if (x is DateTime || y is DateTime)
                {
                    if (!Equals(x, y)) return false;
                    continue;
                }
                if (x is IConvertible && y is IConvertible)
                {
                    try
                    {
                        if (Convert.ToDecimal(x, CultureInfo.InvariantCulture) != Convert.ToDecimal(y, CultureInfo.InvariantCulture)) return false;
                        continue;
                    }
                    catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
                    {
                        // not numeric — fall through to Equals
                    }
                }
                if (!Equals(x, y)) return false;
            }
            return true;
        }

        private static void TryRollback(SqlTransaction tx)
        {
            try { tx.Rollback(); } catch { /* connection may already be broken */ }
        }

        private static string Truncate(string value, int max) =>
            value == null || value.Length <= max ? value : value.Substring(0, max);
    }
}
