using System;
using System.Collections.Generic;

namespace OCPP.Core.Management.Services.LegacySync
{
    /// <summary>
    /// Reverse sync only: what to do when a row changed on both sides since the last sync, or
    /// differs on both sides before it was ever synced. The forward sync has no policy: in mirror
    /// mode legacy always wins.
    /// </summary>
    public enum LegacySyncConflictPolicy
    {
        /// <summary>The side being copied from overwrites the side being copied to.</summary>
        SourceWins,

        /// <summary>Leave the destination row alone and report the conflict on every run until resolved.</summary>
        Skip
    }

    public class LegacySyncTableOverride
    {
        /// <summary>
        /// Leave a table out of the sync. A disabled table is not mirrored, and a cutover with
        /// a final sync refuses to switch while any table is skipped.
        /// </summary>
        public bool? Enabled { get; set; }
    }

    /// <summary>
    /// Bound from the "LegacySync" section of appsettings. The legacy database itself comes
    /// from ConnectionStrings:LegacySqlServer; the target is this app's own ConnectionStrings:SqlServer.
    ///
    /// Whether the target is a mirror of legacy or the primary is not a setting: it is stored in
    /// the target database (legacysync.ModeHistory) and switched through api/LegacySync/mode, so
    /// every service sharing the database sees it. See OCPP.Core.Database.DeltaOperatingMode.
    /// </summary>
    public class LegacySyncOptions
    {
        public const string SectionName = "LegacySync";
        public const string LegacyConnectionStringName = "LegacySqlServer";
        public const string TargetConnectionStringName = "SqlServer";

        /// <summary>
        /// Master switch for api/LegacySync. There is deliberately no schedule: every run is started
        /// by an operator through the API.
        /// </summary>
        public bool Enabled { get; set; } = false;

        /// <summary>Reverse (target → legacy) conflict policy. Default: never overwrite a legacy change.</summary>
        public LegacySyncConflictPolicy ReverseConflictPolicy { get; set; } = LegacySyncConflictPolicy.Skip;

        /// <summary>Reverse: rows deleted in the target are deleted in legacy.</summary>
        public bool ReversePropagateDeletes { get; set; } = false;

        /// <summary>Reverse sync can always be planned (dry run). Writing to legacy additionally needs this switch.</summary>
        public bool AllowReverseApply { get; set; } = false;

        /// <summary>Rows per write transaction in the destination.</summary>
        public int BatchSize { get; set; } = 5000;

        /// <summary>Rows per write transaction for tables with varbinary(max) content (FileMasters).</summary>
        public int LargeRowBatchSize { get; set; } = 200;

        /// <summary>
        /// Cap per run for append-only tables (MessageLog), so the initial backfill spreads over
        /// several runs. The cutover's final sync ignores it and copies everything that is left.
        /// </summary>
        public int AppendOnlyMaxRowsPerRun { get; set; } = 500_000;

        public int CommandTimeoutSeconds { get; set; } = 600;

        /// <summary>If at least this share of a table needs copying, stream the whole table instead of fetching by key.</summary>
        public double FullFetchThreshold { get; set; } = 0.3;

        /// <summary>Conflicts per table listed in the run report (all of them are written to legacysync.Conflicts).</summary>
        public int MaxConflictsInReport { get; set; } = 50;

        /// <summary>Conflicts per table per run written to legacysync.Conflicts.</summary>
        public int MaxConflictsLogged { get; set; } = 10_000;

        /// <summary>Per-table overrides, keyed by table name.</summary>
        public Dictionary<string, LegacySyncTableOverride> Tables { get; set; } =
            new Dictionary<string, LegacySyncTableOverride>(StringComparer.OrdinalIgnoreCase);

        internal LegacySyncTableOverride OverrideFor(string table)
        {
            if (Tables == null) return null;
            foreach (var kv in Tables)
            {
                if (string.Equals(kv.Key, table, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            }
            return null;
        }
    }
}
