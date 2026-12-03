using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace OCPP.Core.Database
{
    /// <summary>
    /// Whether this database is a mirror of the legacy production database or the primary.
    ///
    /// Mirror: OCPP.Core.Management's LegacySync keeps the shared tables an exact copy of legacy,
    /// so this database's own writes in those tables are discarded on the next sync. Background
    /// jobs that act on sessions, guns or billing must not run: the sessions belong to chargers
    /// connected to the legacy server.
    ///
    /// Primary: normal operation. This is also the answer when the mode was never set
    /// (no legacysync schema), so deployments that never use LegacySync are unaffected.
    ///
    /// The mode is switched through api/LegacySync/mode; it lives in legacysync.ModeHistory
    /// (latest row wins) so every service sharing the database sees the same value.
    /// </summary>
    public static class DeltaOperatingMode
    {
        public const string Mirror = "Mirror";
        public const string Primary = "Primary";

        /// <summary>Returns the current mode name, or NULL when it was never set.</summary>
        public const string ReadModeSql =
            "IF OBJECT_ID(N'legacysync.ModeHistory', N'U') IS NULL SELECT CAST(NULL AS varchar(16)) " +
            "ELSE SELECT TOP (1) Mode FROM legacysync.ModeHistory ORDER BY Id DESC;";

        public static async Task<bool> IsMirrorAsync(OCPPCoreContext db, CancellationToken ct = default)
        {
            if (!string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
                return false;

            var conn = db.Database.GetDbConnection();
            bool opened = false;
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync(ct);
                opened = true;
            }
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = ReadModeSql;
                var tx = db.Database.CurrentTransaction;
                if (tx != null) cmd.Transaction = tx.GetDbTransaction();
                var value = await cmd.ExecuteScalarAsync(ct);
                return string.Equals(value as string, Mirror, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (opened) await conn.CloseAsync();
            }
        }
    }

    /// <summary>
    /// For background jobs that must not act while the database mirrors legacy: call
    /// IsPausedAsync at the start of every cycle and skip the cycle when it returns true.
    /// Logs only when the job pauses or resumes. If the mode cannot be read, that cycle is skipped.
    /// </summary>
    public sealed class MirrorModeGate
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger _logger;
        private readonly string _job;
        private bool _paused;

        public MirrorModeGate(IServiceScopeFactory scopeFactory, ILogger logger, string job)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _job = job;
        }

        public async Task<bool> IsPausedAsync(CancellationToken ct)
        {
            bool mirror;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OCPPCoreContext>();
                mirror = await DeltaOperatingMode.IsMirrorAsync(db, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Job}: could not read the database's operating mode; skipping this cycle", _job);
                return true;
            }

            if (mirror && !_paused)
                _logger.LogWarning("{Job}: paused — this database is a mirror of the legacy database (api/LegacySync/mode)", _job);
            else if (!mirror && _paused)
                _logger.LogWarning("{Job}: resumed — this database is now the primary", _job);
            _paused = mirror;
            return mirror;
        }
    }
}
