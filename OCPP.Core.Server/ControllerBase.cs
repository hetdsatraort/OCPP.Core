/*
 * OCPP.Core - https://github.com/dallmann-consulting/OCPP.Core
 * Copyright (C) 2020-2021 dallmann consulting GmbH.
 * All Rights Reserved.
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Schema;
using OCPP.Core.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace OCPP.Core.Server
{
    public partial class ControllerBase
    {
        /// <summary>
        /// Internal string for OCPP protocol version
        /// </summary>
        protected virtual string ProtocolVersion { get;  }

        /// <summary>
        /// Configuration context for reading app settings
        /// </summary>
        protected IConfiguration Configuration { get; set; }

        /// <summary>
        /// Chargepoint status
        /// </summary>
        protected ChargePointStatus ChargePointStatus { get; set; }

        /// <summary>
        /// ILogger object
        /// </summary>
        protected ILogger Logger { get; set; }

        /// <summary>
        /// DbContext object
        /// </summary>
        protected OCPPCoreContext DbContext { get; set; }

        /// <summary>
        /// Constructor
        /// </summary>
        public ControllerBase(IConfiguration config, ILoggerFactory loggerFactory, ChargePointStatus chargePointStatus, OCPPCoreContext dbContext)
        {
            Configuration = config;

            if (chargePointStatus != null)
            {
                ChargePointStatus = chargePointStatus;
            }
            else
            {
                Logger.LogError("New ControllerBase => empty chargepoint status");
            }
            DbContext = dbContext;
        }

        /// <summary>
        /// Deserialize and validate JSON message (if schema file exists)
        /// </summary>
        protected T DeserializeMessage<T>(OCPPMessage msg)
        {
            string path = Assembly.GetExecutingAssembly().Location;
            string codeBase = Path.GetDirectoryName(path);

            bool validateMessages = Configuration.GetValue<bool>("ValidateMessages", false);

            string schemaJson = null;
            if (validateMessages && 
                !string.IsNullOrEmpty(codeBase) && 
                Directory.Exists(codeBase))
            {
                string msgTypeName = typeof(T).Name;
                string filename = Path.Combine(codeBase, $"Schema{ProtocolVersion}", $"{msgTypeName}.json");
                if (File.Exists(filename))
                {
                    Logger.LogTrace("DeserializeMessage => Using schema file: {0}", filename);
                    schemaJson = File.ReadAllText(filename);
                }
            }

            JsonTextReader reader = new JsonTextReader(new StringReader(msg.JsonPayload));
            JsonSerializer serializer = new JsonSerializer();

            if (!string.IsNullOrEmpty(schemaJson))
            {
                JSchemaValidatingReader validatingReader = new JSchemaValidatingReader(reader);
                validatingReader.Schema = JSchema.Parse(schemaJson);

                IList<string> messages = new List<string>();
                validatingReader.ValidationEventHandler += (o, a) => messages.Add(a.Message);
                T obj = serializer.Deserialize<T>(validatingReader);
                if (messages.Count > 0)
                {
                    foreach (string err in messages)
                    {
                        Logger.LogWarning("DeserializeMessage {0} => Validation error: {1}", msg.Action, err);
                    }
                    throw new FormatException("Message validation failed");
                }
                return obj;
            }
            else
            {
                // Deserialization WITHOUT schema validation
                Logger.LogTrace("DeserializeMessage => Deserialization without schema validation");
                return serializer.Deserialize<T>(reader);
            }
        }

        /// <summary>
        /// Why a transaction message doesn't apply to an open transaction of this charge point:
        /// "UnknownTransaction", "BelongsTo={chargepoint}" or "AlreadyClosed".
        /// Such messages are acknowledged without changes: a CALLERROR keeps them in the charger's queue,
        /// they are resent forever and block the charger's later transaction messages.
        /// </summary>
        protected string DescribeUnmatchedTransaction(Transaction transaction)
        {
            if (transaction == null) return "UnknownTransaction";
            if (transaction.ChargePointId != ChargePointStatus?.Id) return $"BelongsTo={transaction.ChargePointId}";
            return "AlreadyClosed";
        }

        /// <summary>
        /// Helper function for creating and updating the ConnectorStatus in then database
        /// </summary>
        protected bool UpdateConnectorStatus(int connectorId, string status, DateTimeOffset? statusTime, double? meter, DateTimeOffset? meterTime)
        {
            try
            {
                ConnectorStatus connectorStatus = DbContext.Find<ConnectorStatus>(ChargePointStatus.Id, connectorId);
                if (connectorStatus == null)
                {
                    // no matching entry => create connector status
                    connectorStatus = new ConnectorStatus();
                    connectorStatus.ChargePointId = ChargePointStatus.Id;
                    connectorStatus.ConnectorId = connectorId;
                    Logger.LogTrace("UpdateConnectorStatus => Creating new DB-ConnectorStatus: ID={0} / Connector={1}", connectorStatus.ChargePointId, connectorStatus.ConnectorId);
                    DbContext.Add<ConnectorStatus>(connectorStatus);
                    DbContext.SaveChanges();
                }

                if (!string.IsNullOrEmpty(status))
                {
                    DateTime dbTime = ((statusTime.HasValue) ? statusTime.Value : DateTimeOffset.UtcNow).DateTime;
                    DbContext.ConnectorStatuses.Where(cs => cs.ChargePointId == ChargePointStatus.Id && cs.ConnectorId == connectorId)
                        .ExecuteUpdate(s => s
                            .SetProperty(cs => cs.LastStatus, status)
                            .SetProperty(cs => cs.LastStatusTime, dbTime)
                            );
                }

                if (meter.HasValue)
                {
                    DateTime dbTime = ((meterTime.HasValue) ? meterTime.Value : DateTimeOffset.UtcNow).DateTime;
                    DbContext.ConnectorStatuses.Where(cs => cs.ChargePointId == ChargePointStatus.Id && cs.ConnectorId == connectorId)
                        .ExecuteUpdate(s => s
                            .SetProperty(cs => cs.LastMeter, meter.Value)
                            .SetProperty(cs => cs.LastMeterTime, dbTime)
                            );
                }
                Logger.LogInformation("UpdateConnectorStatus => Save ConnectorStatus: ID={0} / Connector={1} / Status={2} / Meter={3}", connectorStatus.ChargePointId, connectorId, status, meter);
                return true;
            }
            catch (Exception exp)
            {
                Logger.LogError(exp, "UpdateConnectorStatus => Exception writing connector status (ID={0} / Connector={1}): {2}", ChargePointStatus?.Id, connectorId, exp.Message);
            }

            return false;
        }

        /// <summary>
        /// Set/Update in memory connector status with meter (and more) values
        /// </summary>
        protected void UpdateMemoryConnectorStatus(int connectorId, double meterKWH, DateTimeOffset meterTime, double? currentChargeKW, double? stateOfCharge)
        {
            // Values <1 have no meaning => null
            if (currentChargeKW.HasValue && currentChargeKW < 0) currentChargeKW = null;
            if (stateOfCharge.HasValue && stateOfCharge < 0) stateOfCharge = null;

            OnlineConnectorStatus ocs = null;
            bool isNew = false;
            if (ChargePointStatus.OnlineConnectors.ContainsKey(connectorId))
            {
                ocs = ChargePointStatus.OnlineConnectors[connectorId];
            }
            else
            {
                ocs = new OnlineConnectorStatus();
                isNew = true; // append later when all values are correct
            }

            ocs.ChargeRateKW = currentChargeKW;

            // Some chargers report Power.Active.Import = 0 (or a near-zero idle value) while the
            // energy register keeps climbing. Treat that like "no power reported" whenever the
            // meter has actually advanced since the last sample, so the rate is derived from it.
            bool reportedNearZero = currentChargeKW.HasValue && currentChargeKW.Value <= NearZeroPowerKW;
            bool meterAdvanced = meterKWH >= 0 && ocs.MeterKWH.HasValue && meterKWH > ocs.MeterKWH.Value;

            if (meterKWH >= 0 && (!currentChargeKW.HasValue || (reportedNearZero && meterAdvanced)) &&
                ocs.MeterKWH.HasValue && ocs.MeterKWH <= meterKWH &&
                ocs.MeterValueDate < meterTime)
            {
                try
                {
                    // Chargepoint sends no (or a zero) power value => calculate from meter and time (from last sample)
                    if (reportedNearZero)
                    {
                        Logger.LogDebug("MeterValues => ChargePoint={0} / Connector={1} reported {2}kW but meter advanced {3} => {4}kWh; deriving power from meter",
                            ChargePointStatus?.Id, connectorId, currentChargeKW, ocs.MeterKWH, meterKWH);
                    }
                    double diffMeter = meterKWH - ocs.MeterKWH.Value;
                    ocs.ChargeRateKW = diffMeter / ((meterTime.Subtract(ocs.MeterValueDate).TotalSeconds) / (60 * 60));
                    Logger.LogDebug("MeterValues => Calculated power for ChargePoint={0} / Connector={1} / Power: {2}kW", ChargePointStatus?.Id, connectorId, ocs.ChargeRateKW);
                }
                catch (Exception exp)
                {
                    Logger.LogWarning("MeterValues => Error calculating power for ChargePoint={0} / Connector={1}: {2}", ChargePointStatus?.Id, connectorId, exp.ToString());
                }
            }
            ocs.MeterKWH = meterKWH;
            ocs.MeterValueDate = meterTime;
            ocs.SoC = stateOfCharge;

            if (isNew)
            {
                if (ChargePointStatus.OnlineConnectors.TryAdd(connectorId, ocs))
                {
                    Logger.LogTrace("MeterValues => Set OnlineConnectorStatus for ChargePoint={0} / Connector={1} / meterKWH: {2}", ChargePointStatus?.Id, connectorId, meterKWH);
                }
                else
                {
                    Logger.LogError("MeterValues => Error adding new OnlineConnectorStatus for ChargePoint={0} / Connector={1} / meterKWH: {2}", ChargePointStatus?.Id, connectorId, meterKWH);
                }
            }
        }

        /// <summary>
        /// Reported power at or below this (kW) is treated as "not charging" — and, if the energy
        /// register still moved, as a bogus reading to be replaced by the meter-derived rate.
        /// </summary>
        protected const double NearZeroPowerKW = 0.05;

        /// <summary>
        /// Collects Power.Active.Import samples from ONE MeterValue (one timestamp).
        /// A total (no phase) sample wins. Otherwise per-phase samples (L1/L2/L3 or L1-N/L2-N/L3-N)
        /// are summed, one value per phase. N and line-to-line samples are ignored, since they are
        /// not the power delivered to the EV. Previously the last sample simply overwrote the
        /// others, so a charger sending a neutral or idle-phase value last read as 0 kW.
        /// </summary>
        protected sealed class PowerSampleCollector
        {
            private double _totalKW = -1;
            private readonly double?[] _phaseKW = new double?[3];

            /// <param name="kw">Sample value already converted to kW</param>
            /// <param name="phase">Phase enum name (e.g. "L1", "L1N", "N") or null for a total</param>
            public void Add(double kw, string phase)
            {
                if (double.IsNaN(kw) || double.IsInfinity(kw)) return;

                if (string.IsNullOrEmpty(phase))
                {
                    _totalKW = kw;
                    return;
                }

                int idx = phase switch
                {
                    "L1" or "L1N" => 0,
                    "L2" or "L2N" => 1,
                    "L3" or "L3N" => 2,
                    _ => -1,
                };
                if (idx >= 0) _phaseKW[idx] = kw;
            }

            /// <summary>Total kW for this MeterValue, or -1 if no usable power sample was seen.</summary>
            public double ResultKW
            {
                get
                {
                    if (_totalKW >= 0) return _totalKW;
                    if (_phaseKW.All(p => !p.HasValue)) return -1;
                    return _phaseKW.Where(p => p.HasValue).Sum(p => p.Value);
                }
            }
        }

        /// <summary>
        /// A connector can only run one transaction at a time. When a new transaction starts,
        /// any older transaction on the same connector that is still open in the DB is stale
        /// (the charger lost or never sent its stop). Close those records so they can't be
        /// mistaken for the running transaction by stop/monitoring logic.
        /// The new transaction's start meter is the best known stop meter for the stale one.
        /// </summary>
        protected void CloseSupersededTransactions(int connectorId, DateTime newStartTime, double newMeterStart, string excludeUid = null)
        {
            if (connectorId <= 0 || ChargePointStatus == null) return;

            try
            {
                var staleTransactions = DbContext.Transactions
                    .Where(t => t.ChargePointId == ChargePointStatus.Id &&
                                t.ConnectorId == connectorId &&
                                !t.StopTime.HasValue &&
                                (excludeUid == null || t.Uid != excludeUid))
                    .ToList();

                foreach (Transaction stale in staleTransactions)
                {
                    stale.StopTime = newStartTime > stale.StartTime ? newStartTime : DateTime.UtcNow;
                    stale.MeterStop = newMeterStart >= stale.MeterStart ? newMeterStart : stale.MeterStart;
                    stale.StopReason = TransactionStopReasons.StaleSuperseded;
                    Logger.LogWarning("CloseSupersededTransactions => Closing stale transaction {0} (started {1:u}) on ChargePoint={2} / Connector={3}: superseded by new transaction",
                        stale.TransactionId, stale.StartTime, ChargePointStatus.Id, connectorId);
                }

                if (staleTransactions.Count > 0)
                {
                    DbContext.SaveChanges();
                }
            }
            catch (Exception exp)
            {
                // Never block a new transaction because cleanup of an old one failed
                Logger.LogError(exp, "CloseSupersededTransactions => Exception (ChargePoint={0} / Connector={1})", ChargePointStatus?.Id, connectorId);
            }
        }

        /// <summary>
        /// Clean charge tag Id from possible suffix ("..._abc")
        /// </summary>
        protected static string CleanChargeTagId(string rawChargeTagId, ILogger logger)
        {
            string idTag = rawChargeTagId;

            // KEBA adds the serial to the idTag ("<idTag>_<serial>") => cut off suffix
            if (!string.IsNullOrWhiteSpace(rawChargeTagId))
            {
                int sep = rawChargeTagId.IndexOf('_');
                if (sep >= 0)
                {
                    idTag = rawChargeTagId.Substring(0, sep);
                    logger.LogTrace("CleanChargeTagId => Charge tag '{0}' => '{1}'", rawChargeTagId, idTag);
                }
            }

            return idTag;
        }

        /// <summary>
        /// Return UtcNow + 1 year
        /// </summary>
        protected static DateTimeOffset MaxExpiryDate
        {
            get
            {
                return DateTime.UtcNow.Date.AddYears(1);
            }
        }
    }
}
