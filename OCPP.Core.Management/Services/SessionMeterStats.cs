using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;

namespace OCPP.Core.Management.Services
{
    /// <summary>Running energy and cost of a session that hasn't been closed (and billed) yet.</summary>
    public sealed class LiveSessionValues
    {
        public double EnergyKwh { get; init; }
        /// <summary>Incl. 18% GST: the same formula EndChargingSession bills with.</summary>
        public double FeeInr { get; init; }
        public double TariffPerKwh { get; init; }
        public double StartMeterKwh { get; init; }
        public double MeterKwh { get; init; }
        public DateTime? MeterTimeUtc { get; init; }
        /// <summary>Energy ÷ time since start.</summary>
        public double AverageKw { get; init; }
    }

    /// <summary>
    /// A ChargingSession only gets EnergyTransmitted / ChargingTotalFee when it is closed; until then both are "0".
    /// This works out the running values from the connector's last meter reading (or the transaction's
    /// MeterStop if the charger already stopped but the session wasn't closed yet), so listings and reports
    /// can show what an active session has used and will cost so far.
    /// </summary>
    public static class ActiveSessionLiveValues
    {
        public const double GstMultiplier = 1.18;

        /// <summary>Live values per session RecId, for the active sessions among <paramref name="sessions"/> (bulk queries, no N+1).</summary>
        public static async Task<Dictionary<string, LiveSessionValues>> LoadAsync(OCPPCoreContext db, IEnumerable<ChargingSession> sessions)
        {
            var result = new Dictionary<string, LiveSessionValues>(StringComparer.OrdinalIgnoreCase);
            var active = sessions.Where(s => s.EndTime == DateTime.MinValue).ToList();
            if (active.Count == 0) return result;

            var stationIds = active.Select(s => s.ChargingStationID).Where(id => id != null).Distinct().ToList();
            var stations = (await db.ChargingStations.AsNoTracking()
                    .Where(cs => stationIds.Contains(cs.RecId))
                    .Select(cs => new { cs.RecId, cs.ChargingPointId })
                    .ToListAsync())
                .GroupBy(cs => cs.RecId)
                .ToDictionary(g => g.Key, g => g.First().ChargingPointId);

            var gunIds = active.Select(s => s.ChargingGunId).Where(id => id != null).Distinct().ToList();
            var guns = (await db.ChargingGuns.AsNoTracking()
                    .Where(g => gunIds.Contains(g.RecId))
                    .Select(g => new { g.RecId, g.ConnectorId, g.ChargerTariff })
                    .ToListAsync())
                .GroupBy(g => g.RecId)
                .ToDictionary(g => g.Key, g => g.First());

            var chargePointIds = stations.Values.Where(id => id != null).Distinct().ToList();
            var connectors = (await db.ConnectorStatuses.AsNoTracking()
                    .Where(c => chargePointIds.Contains(c.ChargePointId) && c.Active == 1)
                    .Select(c => new { c.ChargePointId, c.ConnectorId, c.LastMeter, c.LastMeterTime })
                    .ToListAsync())
                .GroupBy(c => $"{c.ChargePointId}_{c.ConnectorId}")
                .ToDictionary(g => g.Key, g => g.First());

            var txIds = active.Where(s => s.TransactionId.HasValue).Select(s => s.TransactionId.Value).Distinct().ToList();
            var transactions = txIds.Count == 0
                ? new Dictionary<int, (double MeterStart, DateTime StartTime, double? MeterStop, DateTime? StopTime)>()
                : (await db.Transactions.AsNoTracking()
                        .Where(t => txIds.Contains(t.TransactionId))
                        .Select(t => new { t.TransactionId, t.MeterStart, t.StartTime, t.MeterStop, t.StopTime })
                        .ToListAsync())
                    .ToDictionary(t => t.TransactionId, t => (t.MeterStart, t.StartTime, t.MeterStop, t.StopTime));

            var now = DateTime.UtcNow;
            foreach (var s in active)
            {
                guns.TryGetValue(s.ChargingGunId ?? "", out var gun);
                stations.TryGetValue(s.ChargingStationID ?? "", out var chargePointId);

                // Start: the transaction's MeterStart (full precision) over the session copy (stored with 2 decimals)
                double.TryParse(s.StartMeterReading, NumberStyles.Float, CultureInfo.InvariantCulture, out double startMeter);
                DateTime startTime = s.StartTime;
                double? meter = null;
                DateTime? meterTime = null;

                if (s.TransactionId.HasValue && transactions.TryGetValue(s.TransactionId.Value, out var tx))
                {
                    startMeter = tx.MeterStart;
                    startTime = tx.StartTime;
                    if (tx.StopTime.HasValue && tx.MeterStop.HasValue)
                    {
                        // The charger stopped; the session is only waiting to be closed and billed
                        meter = tx.MeterStop.Value;
                        meterTime = tx.StopTime.Value;
                    }
                }

                if (!meter.HasValue && chargePointId != null && gun != null &&
                    connectors.TryGetValue($"{chargePointId}_{gun.ConnectorId}", out var connector) &&
                    connector.LastMeter.HasValue)
                {
                    meter = connector.LastMeter.Value;
                    meterTime = connector.LastMeterTime;
                }

                double energy = meter.HasValue ? Math.Max(0, meter.Value - startMeter) : 0;

                // Billed at the tariff locked in at start; the gun's current tariff is only a fallback
                double tariff = 0;
                if (!(double.TryParse(s.ChargingTariff, NumberStyles.Float, CultureInfo.InvariantCulture, out tariff) && tariff > 0) &&
                    gun != null && double.TryParse(gun.ChargerTariff, NumberStyles.Float, CultureInfo.InvariantCulture, out double gunTariff))
                {
                    tariff = gunTariff;
                }

                double hours = (now - startTime).TotalHours;

                result[s.RecId] = new LiveSessionValues
                {
                    EnergyKwh = Math.Round(energy, 3),
                    FeeInr = Math.Round(energy * tariff * GstMultiplier, 2),
                    TariffPerKwh = tariff,
                    StartMeterKwh = startMeter,
                    MeterKwh = meter ?? startMeter,
                    MeterTimeUtc = meterTime,
                    AverageKw = hours > 0 ? Math.Round(energy / hours, 2) : 0
                };
            }

            return result;
        }
    }

    /// <summary>Measured power figures for one session.</summary>
    public sealed class SessionPowerStats
    {
        /// <summary>Highest charger-reported power (Power.Active.Import), kW; null when the charger reported none.</summary>
        public double? PeakReportedKw { get; init; }
        /// <summary>Highest rate between successive energy readings at least a minute apart, kW.</summary>
        public double? PeakFromMeterKw { get; init; }
        public int SampleCount { get; init; }

        public double? PeakKw => PeakReportedKw.HasValue || PeakFromMeterKw.HasValue
            ? Math.Max(PeakReportedKw ?? 0, PeakFromMeterKw ?? 0)
            : (double?)null;
    }

    /// <summary>
    /// Peak power of a session, read back from the MeterValues / TransactionEvent rows the OCPP server writes to
    /// MessageLog ("Meter (kWh): … | Charge (kW): …", needs DbMessageLog ≥ 1). Live power is otherwise only held
    /// in the OCPP server's memory, so this is the only persisted record of it.
    /// </summary>
    public static class SessionPowerProfile
    {
        private const string Number = @"(?<v>-?[0-9]+(?:[.,][0-9]+)?(?:[eE][-+]?[0-9]+)?)";
        private static readonly Regex PowerRegex = new Regex(@"Charge \(kW\):\s*" + Number, RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex MeterRegex = new Regex(@"Meter \(kWh\):\s*" + Number, RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex TransactionRegex = new Regex(@"TransactionId:\s*(?<v>\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>Rows read per call at most (a 60 s interval gives ~1 440 a day); the next call carries on from there.</summary>
        private const int MaxRows = 20000;
        /// <summary>Energy readings closer together than this give inflated rates (meter resolution), so they are merged.</summary>
        private static readonly TimeSpan MinRateInterval = TimeSpan.FromSeconds(60);
        private const double MaxPlausibleKw = 1000;
        private static readonly TimeSpan Retention = TimeSpan.FromHours(6);
        private static readonly TimeSpan PruneEvery = TimeSpan.FromMinutes(15);
        private static DateTime _lastPruneUtc = DateTime.MinValue;

        /// <summary>
        /// Running result per session. The charge screens poll the details every 10 s, so each call only reads the
        /// MessageLog rows added since the previous one (LogId &gt; LastLogId) instead of the whole session again.
        /// States are immutable and swapped whole, so concurrent calls can't double-count a row.
        /// </summary>
        private sealed record ProfileState(
            long LastLogId, double? PeakReported, double? PeakFromMeter, int Samples,
            double? AnchorKwh, DateTime AnchorTime, bool Complete, DateTime LastUsedUtc);

        private static readonly ConcurrentDictionary<string, ProfileState> _states = new ConcurrentDictionary<string, ProfileState>();

        public static async Task<SessionPowerStats> LoadAsync(
            OCPPCoreContext db, string chargePointId, int connectorId, DateTime startUtc, DateTime endUtc, int? transactionId)
        {
            if (string.IsNullOrEmpty(chargePointId) || endUtc <= startUtc)
                return new SessionPowerStats();

            var now = DateTime.UtcNow;
            PruneIfDue(now);

            string key = $"{chargePointId}|{connectorId}|{startUtc.Ticks}|{transactionId}";
            var state = _states.TryGetValue(key, out var cached)
                ? cached
                : new ProfileState(0, null, null, 0, null, default, false, now);

            if (!state.Complete)
            {
                long lastLogId = state.LastLogId;
                var rows = await db.MessageLogs.AsNoTracking()
                    .Where(m => m.LogTime >= startUtc && m.LogTime <= endUtc
                                && m.LogId > lastLogId
                                && m.ChargePointId == chargePointId
                                && m.ConnectorId == connectorId
                                && (m.Message == "MeterValues" || m.Message == "TransactionEvent")
                                && m.Result != null)
                    .OrderBy(m => m.LogId)
                    .Take(MaxRows)
                    .Select(m => new { m.LogId, m.LogTime, m.Result })
                    .ToListAsync();

                state = Apply(state, rows.Select(r => ((long)r.LogId, r.LogTime, r.Result)), transactionId);
                // Ended a while ago and fully read: nothing more will arrive, later calls skip the query
                state = state with { Complete = rows.Count < MaxRows && endUtc < now.AddMinutes(-5) };
            }

            state = state with { LastUsedUtc = now };
            _states[key] = state;

            return new SessionPowerStats
            {
                PeakReportedKw = state.PeakReported > 0 ? state.PeakReported : null,
                PeakFromMeterKw = state.PeakFromMeter,
                SampleCount = state.Samples
            };
        }

        private static ProfileState Apply(ProfileState state, IEnumerable<(long LogId, DateTime LogTime, string Result)> rows, int? transactionId)
        {
            long lastLogId = state.LastLogId;
            double? peakReported = state.PeakReported;
            double? peakFromMeter = state.PeakFromMeter;
            int samples = state.Samples;
            double? anchorKwh = state.AnchorKwh;
            DateTime anchorTime = state.AnchorTime;

            foreach (var row in rows)
            {
                lastLogId = Math.Max(lastLogId, row.LogId);

                // 1.6 rows name their transaction: skip another session's readings on the same connector
                var tx = TransactionRegex.Match(row.Result);
                if (tx.Success && transactionId.HasValue &&
                    int.TryParse(tx.Groups["v"].Value, out int rowTx) && rowTx != transactionId.Value)
                    continue;

                bool counted = false;

                var power = PowerRegex.Match(row.Result);
                if (power.Success && TryParse(power.Groups["v"].Value, out double kw) && kw >= 0 && kw <= MaxPlausibleKw)
                {
                    peakReported = Math.Max(peakReported ?? 0, kw);
                    counted = true;
                }

                var meter = MeterRegex.Match(row.Result);
                if (meter.Success && TryParse(meter.Groups["v"].Value, out double kwh) && kwh >= 0)
                {
                    counted = true;
                    // Readings delivered late (sampled while offline) carry the wrong time here: rates only from live ones
                    if (row.Result.Contains("Sampled:"))
                    {
                        anchorKwh = null;
                    }
                    else if (!anchorKwh.HasValue || kwh < anchorKwh.Value)
                    {
                        anchorKwh = kwh;
                        anchorTime = row.LogTime;
                    }
                    else if (row.LogTime - anchorTime >= MinRateInterval)
                    {
                        double rate = (kwh - anchorKwh.Value) / (row.LogTime - anchorTime).TotalHours;
                        if (rate > 0 && rate <= MaxPlausibleKw)
                            peakFromMeter = Math.Max(peakFromMeter ?? 0, rate);
                        anchorKwh = kwh;
                        anchorTime = row.LogTime;
                    }
                }

                if (counted) samples++;
            }

            return state with
            {
                LastLogId = lastLogId,
                PeakReported = peakReported,
                PeakFromMeter = peakFromMeter,
                Samples = samples,
                AnchorKwh = anchorKwh,
                AnchorTime = anchorTime
            };
        }

        private static void PruneIfDue(DateTime now)
        {
            if (now - _lastPruneUtc < PruneEvery) return;
            _lastPruneUtc = now;
            foreach (var entry in _states)
            {
                if (now - entry.Value.LastUsedUtc > Retention)
                    _states.TryRemove(entry.Key, out _);
            }
        }

        // 2.x rows are written with the server culture ("12,5" on some locales)
        private static bool TryParse(string s, out double value)
            => double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
