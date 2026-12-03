using System;
using System.Collections.Generic;

namespace OCPP.Core.Management.Models.LegacySync
{
    public static class LegacySyncDirections
    {
        /// <summary>Legacy (pre-migration prod) → target (this app's post-migration database).</summary>
        public const string Forward = "Forward";

        /// <summary>Target → legacy. Fallback path if the new build has to be abandoned.</summary>
        public const string Reverse = "Reverse";
    }

    /// <summary>One switch of the target's operating mode (legacysync.ModeHistory).</summary>
    public class LegacySyncModeChangeDto
    {
        /// <summary>Mirror or Primary (see OCPP.Core.Database.DeltaOperatingMode).</summary>
        public string Mode { get; set; }

        public DateTime ChangedUtc { get; set; }
        public string ChangedBy { get; set; }
        public string Reason { get; set; }
    }

    public class LegacySyncModeDto
    {
        /// <summary>Mirror or Primary. Primary when the mode was never set.</summary>
        public string Mode { get; set; }

        /// <summary>False when the mode was never set and Primary is the default.</summary>
        public bool IsSet { get; set; }

        /// <summary>Most recent first.</summary>
        public List<LegacySyncModeChangeDto> History { get; set; } = new List<LegacySyncModeChangeDto>();
    }

    public static class LegacySyncRunStatuses
    {
        public const string Running = "Running";
        public const string Succeeded = "Succeeded";
        public const string CompletedWithErrors = "CompletedWithErrors";
        public const string Failed = "Failed";
        public const string Cancelled = "Cancelled";
    }

    public class LegacySyncRunRequest
    {
        public string Direction { get; set; } = LegacySyncDirections.Forward;
        public bool DryRun { get; set; }

        /// <summary>Limit the run to these tables (empty = all enabled tables).</summary>
        public List<string> Tables { get; set; } = new List<string>();

        /// <summary>
        /// Forward only: this is the final sync of a cutover. MessageLog is copied without the
        /// per-run cap, and if every table comes out clean the target is switched to Primary
        /// at the end of the run, while the sync's lock is still held.
        /// </summary>
        public bool Cutover { get; set; }

        public string TriggeredBy { get; set; }
    }

    public class LegacySyncStartResult
    {
        public bool Started { get; set; }

        /// <summary>True when the start was refused because a run is already in progress.</summary>
        public bool Busy { get; set; }

        public Guid? RunId { get; set; }
        public string Message { get; set; }
    }

    public class LegacySyncConflictDto
    {
        public string Key { get; set; }

        /// <summary>
        /// Both directions: WriteFailed, DeleteBlocked, KeyTooLong.
        /// Reverse only: DivergedBeforeFirstSync, ChangedOnBothSides, DeletedAtSourceChangedAtDestination,
        /// ChangedAtSourceDeletedAtDestination, IdentityCollision.
        /// Forward samples of discarded target data (not conflicts): DestinationChangeOverwritten, DestinationOnlyRemoved.
        /// </summary>
        public string Kind { get; set; }

        /// <summary>Applied (source overwrote destination) or Skipped.</summary>
        public string Resolution { get; set; }
    }

    public class LegacySyncTableReport
    {
        public string Table { get; set; }
        public string Mode { get; set; }

        /// <summary>Ok, Skipped or Error.</summary>
        public string Status { get; set; } = "Ok";

        public string Message { get; set; }

        public long SourceRows { get; set; }
        public long DestinationRows { get; set; }
        public int ColumnsCompared { get; set; }

        /// <summary>Rows inserted into the destination (or that would be, on a dry run).</summary>
        public long Inserted { get; set; }

        public long Updated { get; set; }
        public long Deleted { get; set; }

        /// <summary>Identical on both sides.</summary>
        public long InSync { get; set; }

        /// <summary>Identical on both sides but not yet in the ledger (first run, or a pre-seeded copy) — recorded now.</summary>
        public long Adopted { get; set; }

        /// <summary>
        /// Forward (mirror): target rows that differed from the last synced state or from legacy,
        /// overwritten (or restored) with the legacy row. Included in Updated / Inserted / Deleted.
        /// Should be 0 once mirroring is running, unless something writes to the target.
        /// </summary>
        public long DestinationChangesOverwritten { get; set; }

        /// <summary>
        /// Forward (mirror): target rows that never came from legacy, deleted. Included in Deleted.
        /// For MessageLog: rows above the legacy high-water mark.
        /// </summary>
        public long DestinationOnlyRemoved { get; set; }

        /// <summary>Reverse: changed only in legacy since the last sync, left alone.</summary>
        public long ChangedAtDestinationOnly { get; set; }

        /// <summary>Reverse: exists only in legacy and was never synced, left alone.</summary>
        public long DestinationOnly { get; set; }

        /// <summary>Reverse: deleted in the target; not propagated because ReversePropagateDeletes is off.</summary>
        public long DeletesNotPropagated { get; set; }

        /// <summary>Rows that could not be written (see SampleConflicts, Kind WriteFailed). A cutover refuses to switch while any table has them.</summary>
        public long WriteFailures { get; set; }

        public long Conflicts { get; set; }
        public long ConflictsApplied { get; set; }
        public long ConflictsSkipped { get; set; }

        /// <summary>AppendOnly: rows still waiting to be copied after this run.</summary>
        public long AppendPending { get; set; }

        /// <summary>Identity tables: whether the target's next id was aligned with legacy's.</summary>
        public string Identity { get; set; }

        public long DurationMs { get; set; }
        public List<LegacySyncConflictDto> SampleConflicts { get; set; } = new List<LegacySyncConflictDto>();

        /// <summary>Forward: sample keys of target data that was overwritten or removed.</summary>
        public List<LegacySyncConflictDto> SampleDiscarded { get; set; } = new List<LegacySyncConflictDto>();
    }

    public class LegacySyncRunReport
    {
        public Guid RunId { get; set; }
        public string Direction { get; set; }
        public bool DryRun { get; set; }
        public string TriggeredBy { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
        public string Status { get; set; } = LegacySyncRunStatuses.Running;
        public string CurrentTable { get; set; }
        public string Error { get; set; }

        /// <summary>The target's mode when the run started.</summary>
        public string Mode { get; set; }

        /// <summary>True for the final sync of a cutover.</summary>
        public bool Cutover { get; set; }

        /// <summary>Cutover runs: whether the target was switched to Primary, and if not, why.</summary>
        public string CutoverResult { get; set; }

        public bool SwitchedToPrimary { get; set; }

        public List<string> Warnings { get; set; } = new List<string>();
        public List<LegacySyncTableReport> Tables { get; set; } = new List<LegacySyncTableReport>();
    }

    public class LegacySyncStatusDto
    {
        public bool Enabled { get; set; }
        public bool Configured { get; set; }
        public string ConfigurationProblem { get; set; }

        /// <summary>Mirror or Primary (or "Unknown: ..." if it could not be read).</summary>
        public string Mode { get; set; }

        public bool AllowReverseApply { get; set; }
        public LegacySyncRunReport Current { get; set; }
        public List<LegacySyncRunReport> History { get; set; } = new List<LegacySyncRunReport>();
    }

    public class LegacySyncPreflightTable
    {
        public string Table { get; set; }
        public string Mode { get; set; }
        public bool Enabled { get; set; }
        public bool ExistsInLegacy { get; set; }
        public bool ExistsInTarget { get; set; }
        public long LegacyRows { get; set; }
        public long TargetRows { get; set; }
        public List<string> KeyColumns { get; set; } = new List<string>();
        public int ColumnsCompared { get; set; }

        /// <summary>Legacy columns with no target counterpart — their data is not copied forward.</summary>
        public List<string> LegacyOnlyColumns { get; set; } = new List<string>();

        /// <summary>Target columns with no legacy counterpart — left untouched on update, default/NULL on insert, dropped on reverse.</summary>
        public List<string> TargetOnlyColumns { get; set; } = new List<string>();

        /// <summary>Target-only columns that are NOT NULL without a default — forward inserts would fail.</summary>
        public List<string> TargetRequiredMissing { get; set; } = new List<string>();

        /// <summary>Legacy-only NOT NULL columns without a default — reverse inserts would fail.</summary>
        public List<string> LegacyRequiredMissing { get; set; } = new List<string>();

        public List<string> TypeMismatches { get; set; } = new List<string>();
        public string IdentityColumn { get; set; }
        public long? LegacyMaxId { get; set; }

        /// <summary>The last id legacy handed out; the target's identity is aligned to this, so its next id is legacy's next id.</summary>
        public long? LegacyIdentCurrent { get; set; }

        public long? TargetMaxId { get; set; }
        public long? TargetIdentCurrent { get; set; }

        /// <summary>Target rows whose id is above the legacy max: the target wrote them itself. A mirror sync deletes them.</summary>
        public long? TargetRowsAboveLegacyMax { get; set; }

        public long LedgerRows { get; set; }
        public string Problem { get; set; }
    }

    public class LegacySyncPreflightReport
    {
        public DateTime GeneratedUtc { get; set; }
        public string LegacyServer { get; set; }
        public string LegacyDatabase { get; set; }
        public int LegacyCompatibilityLevel { get; set; }
        public bool LegacyReadCommittedSnapshot { get; set; }
        public bool LegacyLooksPostMigration { get; set; }
        public string TargetServer { get; set; }
        public string TargetDatabase { get; set; }
        public int TargetCompatibilityLevel { get; set; }
        public bool TargetLooksPostMigration { get; set; }

        /// <summary>The target's current mode: Mirror or Primary.</summary>
        public string Mode { get; set; }

        public bool LedgerExists { get; set; }
        public List<string> Blockers { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();

        /// <summary>Tables in legacy that the sync does not know about.</summary>
        public List<string> UnplannedLegacyTables { get; set; } = new List<string>();

        /// <summary>Tables that only exist in the target (with row counts) — this data cannot be reverse-synced.</summary>
        public Dictionary<string, long> TargetOnlyTables { get; set; } = new Dictionary<string, long>();

        public List<LegacySyncPreflightTable> Tables { get; set; } = new List<LegacySyncPreflightTable>();
    }
}
