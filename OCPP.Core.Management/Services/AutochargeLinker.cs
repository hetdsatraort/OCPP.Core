using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Services
{
    /// <summary>
    /// Links a vehicle MAC (Autocharge) to a user's vehicle. The OCPP server accepts a "VID:&lt;mac&gt;"
    /// tag only for a MAC linked here (see OCPP.Core.Server ControllerBase.Autocharge).
    /// </summary>
    public static class AutochargeLinker
    {
        public sealed record LinkResult(bool Success, string Message, string Mac = null)
        {
            /// <summary>Vehicles of OTHER users the car was taken from (hand-over). Their owners must be told.</summary>
            public IReadOnlyList<UserVehicle> TakenFrom { get; init; } = Array.Empty<UserVehicle>();
        }

        public static string[] BlockedMacs(IConfiguration config) =>
            config.GetSection("Autocharge:BlockedMacs").Get<string[]>() ?? Array.Empty<string>();

        /// <summary>"60A434D0273E" => "••••••••273E": enough for a user to recognise it, not to copy it</summary>
        public static string Mask(string mac) =>
            string.IsNullOrEmpty(mac) || mac.Length <= 4 ? mac : new string('•', mac.Length - 4) + mac[^4..];

        /// <summary>
        /// Links <paramref name="rawMac"/> to <paramref name="vehicle"/> and turns Autocharge on (not saved:
        /// the caller saves). Refused when the MAC can't identify a single car.
        ///
        /// A car has exactly one paying account (the charger only sends the MAC, never who is driving), so
        /// linking it here takes it away from whichever vehicle held it: hand-over. The app can only link a
        /// car that is plugged into the charger, i.e. by whoever is with it (new owner, change of payer);
        /// admins can move it directly. The caller must save, then notify the owners in
        /// <see cref="LinkResult.TakenFrom"/> so a hand-over is never silent.
        /// </summary>
        public static async Task<LinkResult> LinkAsync(OCPPCoreContext db, IConfiguration config, UserVehicle vehicle, string rawMac)
        {
            string mac = Autocharge.NormalizeMac(rawMac);
            string reject = Autocharge.RejectReason(mac, BlockedMacs(config));
            if (reject != null)
                return new LinkResult(false, $"This vehicle ID can't be used for Autocharge ({reject}).");

            if (vehicle.AutochargeMac == mac)
            {
                vehicle.AutochargeEnabled = 1;
                vehicle.UpdatedOn = DateTime.UtcNow;
                return new LinkResult(true, "Autocharge is already set up for this vehicle.", mac);
            }

            var holders = await db.UserVehicles
                .Where(v => v.AutochargeMac == mac && v.Active == 1 && v.RecId != vehicle.RecId)
                .ToListAsync();

            // Only one vehicle may hold the car: take it from the previous holder(s)
            foreach (var other in holders)
            {
                Unlink(other);
            }
            var takenFrom = holders.Where(v => v.UserId != vehicle.UserId).ToList();

            vehicle.AutochargeMac = mac;
            vehicle.AutochargeEnabled = 1;
            vehicle.AutochargeLinkedOn = DateTime.UtcNow;
            vehicle.UpdatedOn = DateTime.UtcNow;
            return new LinkResult(true, takenFrom.Count > 0
                ? "Autocharge is on. This car was set up on another account before; it is now paid from yours, and the previous account has been told."
                : "Autocharge is on: next time, just plug in to start charging.", mac)
            {
                TakenFrom = takenFrom
            };
        }

        /// <summary>Removes the MAC from the vehicle (not saved: the caller saves)</summary>
        public static void Unlink(UserVehicle vehicle)
        {
            vehicle.AutochargeMac = null;
            vehicle.AutochargeEnabled = 0;
            vehicle.AutochargeLinkedOn = null;
            vehicle.UpdatedOn = DateTime.UtcNow;
        }

        /// <summary>
        /// MAC the charger reported for the car on this connector (OCPP server writes it on "VID:" Authorize
        /// / StartTransaction and clears it when the connector is Available again), if seen no earlier than
        /// <paramref name="notBefore"/>. Null when the car or charger doesn't support Autocharge.
        /// </summary>
        public static async Task<string> ReadConnectorMacAsync(OCPPCoreContext db, string chargePointId, int connectorId, DateTime notBefore)
        {
            var connector = await db.ConnectorStatuses.AsNoTracking()
                .Where(cs => cs.ChargePointId == chargePointId && cs.ConnectorId == connectorId)
                .Select(cs => new { cs.LastVehicleId, cs.LastVehicleIdTime })
                .FirstOrDefaultAsync();

            if (connector?.LastVehicleId == null || connector.LastVehicleIdTime == null || connector.LastVehicleIdTime < notBefore)
                return null;
            return connector.LastVehicleId;
        }
    }
}
