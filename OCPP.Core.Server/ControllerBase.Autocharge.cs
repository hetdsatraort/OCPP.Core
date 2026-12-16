using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using System;
using System.Linq;

namespace OCPP.Core.Server
{
    /// <summary>
    /// Autocharge (plug and charge by vehicle MAC), protocol independent.
    ///
    ///  1. The car is plugged in; the charger reads its MAC and sends Authorize "VID:&lt;mac&gt;".
    ///     The MAC is remembered on the connector (ConnectorStatus.LastVehicleId) so the Management API
    ///     can link it to the user who then starts from the app ("Enable Autocharge").
    ///  2. If the MAC belongs to an active vehicle with Autocharge on, and its owner's wallet holds at
    ///     least Autocharge:MinBalance, the tag is Accepted and the charger starts by itself.
    ///  3. On StartTransaction the server creates the user's ChargingSession (normally done by the app's
    ///     start request), capped at the wallet balance. From there the existing Management checks
    ///     stop, close and bill it like any app session.
    /// </summary>
    public partial class ControllerBase
    {
        /// <summary>Result of checking a "VID:" idTag</summary>
        internal sealed class AutochargeAuthorization
        {
            public bool Accepted { get; set; }
            /// <summary>Why it was not accepted (for the log)</summary>
            public string Reason { get; set; }
            public string Mac { get; set; }
            public UserVehicle Vehicle { get; set; }
            public Users User { get; set; }
            public decimal Balance { get; set; }
            /// <summary>Gun the session is billed on (resolved when a connector is known)</summary>
            public ChargingGuns Gun { get; set; }
        }

        protected bool AutochargeEnabled => Configuration.GetValue<bool>("Autocharge:Enabled", false);

        protected string[] AutochargeBlockedMacs =>
            Configuration.GetSection("Autocharge:BlockedMacs").Get<string[]>() ?? Array.Empty<string>();

        /// <summary>
        /// Decides whether a "VID:" idTag may start charging.
        /// </summary>
        /// <param name="connectorId">0 when unknown (OCPP 1.6 Authorize): only checks that this charger
        /// is set up in a hub. &gt; 0 (StartTransaction): also resolves the gun the session is billed on.</param>
        private protected AutochargeAuthorization AuthorizeAutocharge(string idTag, int connectorId)
        {
            var result = new AutochargeAuthorization();

            if (!AutochargeEnabled)
            {
                result.Reason = "Autocharge is disabled (Autocharge:Enabled)";
                return result;
            }

            result.Mac = Autocharge.NormalizeMac(idTag);
            string rejectReason = Autocharge.RejectReason(result.Mac, AutochargeBlockedMacs);
            if (rejectReason != null)
            {
                result.Reason = rejectReason;
                return result;
            }

            // One Autocharge session per plug-in: after it ended, the car must be unplugged first
            if (ChargePointStatus.OnlineConnectors.Values.Any(o => o.AutochargeStoppedMac == result.Mac))
            {
                result.Reason = "Autocharge session already ended for this plug-in (unplug to start again)";
                return result;
            }

            // An active vehicle can only hold a MAC no other active vehicle has (enforced by the API).
            // Two matches means bad data: never guess whom to bill.
            var vehicles = DbContext.UserVehicles.AsNoTracking()
                .Where(v => v.AutochargeMac == result.Mac && v.Active == 1)
                .Take(2)
                .ToList();
            if (vehicles.Count == 0)
            {
                result.Reason = "MAC is not linked to a vehicle";
                return result;
            }
            if (vehicles.Count > 1)
            {
                result.Reason = "MAC is linked to more than one vehicle";
                return result;
            }

            result.Vehicle = vehicles[0];
            if (result.Vehicle.AutochargeEnabled != 1)
            {
                result.Reason = $"Autocharge is paused for vehicle {result.Vehicle.RecId}";
                return result;
            }

            result.User = DbContext.Users.AsNoTracking()
                .FirstOrDefault(u => u.RecId == result.Vehicle.UserId && u.Active == 1);
            if (result.User == null)
            {
                result.Reason = $"Owner {result.Vehicle.UserId} of vehicle {result.Vehicle.RecId} is missing or inactive";
                return result;
            }

            // Without a station/gun in a hub there is no tariff and nowhere to bill the session
            var stationIds = DbContext.ChargingStations.AsNoTracking()
                .Where(cs => cs.ChargingPointId == ChargePointStatus.Id && cs.Active == 1)
                .Select(cs => cs.RecId)
                .ToList();
            if (stationIds.Count == 0)
            {
                result.Reason = "Charge point is not assigned to a charging station";
                return result;
            }
            if (connectorId > 0)
            {
                string connector = connectorId.ToString();
                result.Gun = DbContext.ChargingGuns.AsNoTracking()
                    .FirstOrDefault(g => stationIds.Contains(g.ChargingStationId) && g.ConnectorId == connector && g.Active == 1);
                if (result.Gun == null)
                {
                    result.Reason = $"No active charging gun for connector {connectorId}";
                    return result;
                }
            }

            result.Balance = WalletLedger.GetBalance(DbContext, result.User.RecId);
            decimal minBalance = Configuration.GetValue<decimal>("Autocharge:MinBalance", 100m);
            if (result.Balance < minBalance)
            {
                result.Reason = $"Wallet balance ₹{result.Balance:F2} is below the Autocharge minimum ₹{minBalance:F2}";
                return result;
            }

            result.Accepted = true;
            return result;
        }

        /// <summary>
        /// Creates the owner's ChargingSession for a transaction the charger started from the car's MAC.
        /// Without it nobody is billed, and Management's orphan check stops the transaction.
        /// </summary>
        private protected ChargingSession CreateAutochargeSession(AutochargeAuthorization auth, Transaction transaction)
        {
            var session = new ChargingSession
            {
                RecId = Guid.NewGuid().ToString(),
                UserId = auth.User.RecId,
                TransactionId = transaction.TransactionId,
                ChargingGunId = auth.Gun.RecId,
                ChargingStationID = auth.Gun.ChargingStationId,
                StartMeterReading = transaction.MeterStart.ToString("F2"),
                EndMeterReading = "0",
                EnergyTransmitted = "0",
                StartTime = transaction.StartTime,
                EndTime = DateTime.MinValue,
                ChargingSpeed = "0",
                ChargingTariff = string.IsNullOrWhiteSpace(auth.Gun.ChargerTariff) ? "0" : auth.Gun.ChargerTariff,
                ChargingTotalFee = "0",
                Active = 1,
                CreatedOn = DateTime.UtcNow,
                UpdatedOn = DateTime.UtcNow,
                // No one chose limits: stop when the wallet is used up (CostLimit is GST-inclusive)
                CostLimit = (double)auth.Balance,
                VehicleId = auth.Vehicle.RecId,
                StartSource = Autocharge.StartSourceAutocharge
            };

            DbContext.ChargingSessions.Add(session);
            try
            {
                DbContext.SaveChanges();
            }
            catch
            {
                // Don't leave it pending: the next SaveChanges of this context would fail on it again
                DbContext.Entry(session).State = EntityState.Detached;
                throw;
            }

            Logger.LogInformation("Autocharge => Session {0} started for user {1} / vehicle {2} (MAC {3}) on ChargePoint={4} / Connector={5} / TransactionId={6} / Tariff={7} / CostLimit=₹{8:F2}",
                session.RecId, session.UserId, session.VehicleId, auth.Mac, ChargePointStatus?.Id, transaction.ConnectorId,
                transaction.TransactionId, session.ChargingTariff, auth.Balance);
            return session;
        }

        /// <summary>
        /// Connector a connector-less "VID:" (OCPP 1.6 Authorize) came from: the only connector in
        /// Preparing, or the only connector of a single-connector charger. 0 when it can't be told apart,
        /// so a MAC is never remembered on the wrong connector (and linked to the wrong user).
        /// </summary>
        protected int ResolveConnectorForVehicleId()
        {
            var preparing = ChargePointStatus.OnlineConnectors
                .Where(kv => kv.Key > 0 && string.Equals(kv.Value.RawStatus, "Preparing", StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            if (preparing.Count == 1) return preparing[0];
            if (preparing.Count > 1) return 0;

            try
            {
                // Status not seen since the server (re)started: fall back to the charger's known connectors
                var connectors = DbContext.ConnectorStatuses.AsNoTracking()
                    .Where(cs => cs.ChargePointId == ChargePointStatus.Id && cs.ConnectorId > 0)
                    .Select(cs => cs.ConnectorId)
                    .ToList();
                return connectors.Count == 1 ? connectors[0] : 0;
            }
            catch (Exception exp)
            {
                Logger.LogError(exp, "Autocharge => Exception reading connectors of ChargePoint={0}", ChargePointStatus?.Id);
                return 0;
            }
        }

        /// <summary>Remember the MAC of the car on this connector (for linking from the app)</summary>
        protected void RememberConnectorVehicleId(int connectorId, string idTag)
        {
            string mac = Autocharge.NormalizeMac(idTag);
            if (connectorId <= 0 || mac == null || ChargePointStatus == null) return;

            try
            {
                DateTime now = DateTime.UtcNow;
                int updated = DbContext.ConnectorStatuses
                    .Where(cs => cs.ChargePointId == ChargePointStatus.Id && cs.ConnectorId == connectorId)
                    .ExecuteUpdate(s => s
                        .SetProperty(cs => cs.LastVehicleId, mac)
                        .SetProperty(cs => cs.LastVehicleIdTime, now));
                Logger.LogInformation("Autocharge => Vehicle MAC {0} seen on ChargePoint={1} / Connector={2}{3}",
                    mac, ChargePointStatus.Id, connectorId, updated == 0 ? " (no connector status row; not stored)" : "");
            }
            catch (Exception exp)
            {
                Logger.LogError(exp, "Autocharge => Exception storing vehicle MAC for ChargePoint={0} / Connector={1}", ChargePointStatus?.Id, connectorId);
            }
        }

        /// <summary>
        /// An Autocharge transaction ended: block another Autocharge start for this car on this
        /// connector until it is unplugged (see <see cref="OnlineConnectorStatus.AutochargeStoppedMac"/>).
        /// </summary>
        protected void NoteAutochargeStopped(Transaction transaction)
        {
            if (transaction == null || transaction.ConnectorId <= 0 || !Autocharge.IsAutochargeIdTag(transaction.StartTagId))
                return;

            string mac = Autocharge.NormalizeMac(transaction.StartTagId);
            if (!ChargePointStatus.OnlineConnectors.TryGetValue(transaction.ConnectorId, out OnlineConnectorStatus ocs))
            {
                ocs = new OnlineConnectorStatus();
                if (!ChargePointStatus.OnlineConnectors.TryAdd(transaction.ConnectorId, ocs))
                    ocs = ChargePointStatus.OnlineConnectors[transaction.ConnectorId];
            }
            ocs.AutochargeStoppedMac = mac;
        }

        /// <summary>The car has left the connector: forget its MAC</summary>
        protected void ClearConnectorVehicleId(int connectorId)
        {
            if (connectorId <= 0 || ChargePointStatus == null) return;

            try
            {
                DbContext.ConnectorStatuses
                    .Where(cs => cs.ChargePointId == ChargePointStatus.Id && cs.ConnectorId == connectorId && cs.LastVehicleId != null)
                    .ExecuteUpdate(s => s
                        .SetProperty(cs => cs.LastVehicleId, (string)null)
                        .SetProperty(cs => cs.LastVehicleIdTime, (DateTime?)null));
            }
            catch (Exception exp)
            {
                Logger.LogError(exp, "Autocharge => Exception clearing vehicle MAC for ChargePoint={0} / Connector={1}", ChargePointStatus?.Id, connectorId);
            }
        }
    }
}
