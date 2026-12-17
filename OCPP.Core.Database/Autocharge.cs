using System;
using System.Collections.Generic;
using System.Linq;

namespace OCPP.Core.Database
{
    /// <summary>
    /// Autocharge: the charger reads the car's MAC address (EVCCID) over the CCS cable and sends it as
    /// the OCPP idTag "VID:&lt;mac&gt;". A MAC linked to a user's vehicle (UserVehicle.AutochargeMac)
    /// authorizes a session billed to that user's wallet, with no app or RFID step.
    ///
    /// Shared by the OCPP server (authorize / start) and the Management API (linking, admin edits) so
    /// both read and compare MACs the same way.
    /// </summary>
    public static class Autocharge
    {
        /// <summary>idTag prefix chargers use for the vehicle MAC</summary>
        public const string IdTagPrefix = "VID:";

        /// <summary>ChargingSession.StartSource: started from the app (also assumed when null)</summary>
        public const string StartSourceApp = "App";

        /// <summary>ChargingSession.StartSource: started by the charger from the plugged-in car's MAC</summary>
        public const string StartSourceAutocharge = "Autocharge";

        /// <summary>True for ChargingSession.StartSource "Autocharge"; null/empty (older rows) and "App" are app starts</summary>
        public static bool IsAutochargeStartSource(string startSource) =>
            string.Equals(startSource, StartSourceAutocharge, StringComparison.OrdinalIgnoreCase);

        /// <summary>True for an idTag the charger built from the vehicle MAC ("VID:...")</summary>
        public static bool IsAutochargeIdTag(string idTag) =>
            !string.IsNullOrEmpty(idTag) && idTag.StartsWith(IdTagPrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// "VID:60A434D0273E", "60:a4:34:d0:27:3e" or "60-A4-34-D0-27-3E" => "60A434D0273E".
        /// Null when the value is not a 48-bit MAC.
        /// </summary>
        public static string NormalizeMac(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;

            string s = value.Trim();
            if (s.StartsWith(IdTagPrefix, StringComparison.OrdinalIgnoreCase))
                s = s.Substring(IdTagPrefix.Length);

            s = new string(s.Where(c => c != ':' && c != '-' && c != '.' && !char.IsWhiteSpace(c)).ToArray())
                .ToUpperInvariant();

            if (s.Length != 12 || !s.All(Uri.IsHexDigit)) return null;
            return s;
        }

        /// <summary>
        /// Why this MAC can't identify one car, or null when it can. A MAC shared by many cars (a modem
        /// default or placeholder) would bill every such car to whoever linked it first.
        /// </summary>
        /// <param name="normalizedMac">Output of <see cref="NormalizeMac"/></param>
        /// <param name="blockedMacs">Config "Autocharge:BlockedMacs": known shared/placeholder MACs, any format</param>
        public static string RejectReason(string normalizedMac, IEnumerable<string> blockedMacs)
        {
            if (normalizedMac == null) return "not a valid MAC address";
            if (normalizedMac.All(c => c == '0') || normalizedMac.All(c => c == 'F'))
                return "placeholder MAC address";

            // Least significant bit of the first octet = group (multicast) address, never a single device
            if ((Convert.ToByte(normalizedMac.Substring(0, 2), 16) & 0x01) != 0)
                return "multicast MAC address";

            if (blockedMacs != null && blockedMacs.Any(b => NormalizeMac(b) == normalizedMac))
                return "MAC address shared by several vehicles (blocked)";

            return null;
        }
    }
}
