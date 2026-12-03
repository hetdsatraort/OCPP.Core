using System;
using System.Collections.Generic;

namespace OCPP.Core.Management.Services.LegacySync
{
    public enum LegacySyncMode
    {
        /// <summary>
        /// Compare a per-row SHA-256 of the shared columns on both sides against the ledger of the
        /// last sync, and copy only inserted / changed / deleted rows. Only keys and hashes cross
        /// the network for rows that did not change.
        /// </summary>
        HashDiff,

        /// <summary>
        /// Copy by increasing integer key (high-water mark). For huge log tables whose rows never
        /// change after they are written. A target row with the same key is replaced, and once
        /// caught up, target rows above the legacy high-water mark (written by the target itself)
        /// are deleted.
        /// </summary>
        AppendOnly
    }

    public sealed class LegacySyncTablePlan
    {
        public LegacySyncTablePlan(string table, LegacySyncMode mode = LegacySyncMode.HashDiff, params string[] fingerprint)
        {
            Table = table;
            Mode = mode;
            Fingerprint = fingerprint ?? Array.Empty<string>();
        }

        public string Table { get; }
        public LegacySyncMode Mode { get; }

        /// <summary>
        /// Reverse sync only. For tables keyed by an identity column: columns that identify "the
        /// same real-world row". If a key exists on both sides with a different fingerprint and was
        /// never synced, the two rows are unrelated (legacy kept creating ids after the cutover) and
        /// the legacy row is never overwritten, whatever the conflict policy. The forward sync does
        /// not need this: in mirror mode the target's own rows are never kept.
        /// </summary>
        public string[] Fingerprint { get; }
    }

    /// <summary>
    /// The 23 tables of the pre-migration (2 Apr 2026, last migration 20260215010000_OTPLogin)
    /// production schema. All of them still exist in the post-migration schema. Columns are
    /// matched at runtime, so extra columns on either side are handled automatically.
    /// Tables that only exist in the post-migration schema (OCPI, invoices, service tickets)
    /// are not listed: they have no legacy counterpart.
    /// Write order is derived from the destination's foreign keys at runtime; this order is
    /// only the tie-breaker.
    /// </summary>
    public static class LegacySyncTablePlans
    {
        public static readonly IReadOnlyList<LegacySyncTablePlan> All = new[]
        {
            new LegacySyncTablePlan("ChargePoint"),
            new LegacySyncTablePlan("ChargeTags"),
            new LegacySyncTablePlan("ChargerTypeMasters"),
            new LegacySyncTablePlan("BatteryCapacityMasters"),
            new LegacySyncTablePlan("BatteryTypeMasters"),
            new LegacySyncTablePlan("CarManufacturerMasters"),
            new LegacySyncTablePlan("EVModelMasters"),
            new LegacySyncTablePlan("Users"),
            new LegacySyncTablePlan("FileMasters"),
            new LegacySyncTablePlan("ChargingHubs"),
            new LegacySyncTablePlan("ChargingStations"),
            new LegacySyncTablePlan("ChargingGuns"),
            new LegacySyncTablePlan("ConnectorStatus"),
            new LegacySyncTablePlan("UserVehicles"),
            new LegacySyncTablePlan("ChargingHubReviews"),
            new LegacySyncTablePlan("Transactions", LegacySyncMode.HashDiff, "ChargePointId", "ConnectorId", "StartTime"),
            new LegacySyncTablePlan("ChargingSessions"),
            new LegacySyncTablePlan("PaymentHistories"),
            new LegacySyncTablePlan("PaymentValidations"),
            new LegacySyncTablePlan("WalletTransactionLogs"),
            new LegacySyncTablePlan("RefreshTokens"),
            new LegacySyncTablePlan("OtpValidations"),
            new LegacySyncTablePlan("MessageLog", LegacySyncMode.AppendOnly),
        };

        /// <summary>Tables never treated as data.</summary>
        public static readonly ISet<string> IgnoredTables =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "__EFMigrationsHistory", "sysdiagrams" };

        /// <summary>A table that only exists after the migration; used to tell the two databases apart.</summary>
        public const string PostMigrationMarkerTable = "OcpiPartnerSession";
    }
}
