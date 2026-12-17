using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace OCPP.Core.Database.EVCDTO
{
    public class ChargingStation
    {
        public string RecId { get; set; }
        public string ChargingPointId { get; set; }
        public string ChargingHubId { get; set; }
        public int ChargingGunCount { get; set; }
        public string ChargingStationImage { get; set; }

        /// <summary>Supply current: "AC" or "DC" (see <see cref="ChargingStationTypes"/>).</summary>
        public string CurrentType { get; set; } = ChargingStationTypes.AC;

        /// <summary>Vehicles the station is meant for: "Car" or "Bike" (see <see cref="ChargingStationTypes"/>).</summary>
        public string VehicleType { get; set; } = ChargingStationTypes.Car;

        public int Active { get; set; }
        public DateTime CreatedOn { get; set; }
        public DateTime UpdatedOn { get; set; }
    }

    /// <summary>
    /// Allowed values for <see cref="ChargingStation.CurrentType"/> and <see cref="ChargingStation.VehicleType"/>.
    /// </summary>
    public static class ChargingStationTypes
    {
        public const string AC = "AC";
        public const string DC = "DC";

        public const string Car = "Car";
        public const string Bike = "Bike";

        /// <summary>
        /// Canonical "AC"/"DC" for any casing; null for blank input or an unknown value.
        /// </summary>
        public static string NormalizeCurrentType(string value)
        {
            if (string.Equals(value?.Trim(), AC, StringComparison.OrdinalIgnoreCase)) return AC;
            if (string.Equals(value?.Trim(), DC, StringComparison.OrdinalIgnoreCase)) return DC;
            return null;
        }

        /// <summary>
        /// Canonical "Car"/"Bike" for any casing; null for blank input or an unknown value.
        /// </summary>
        public static string NormalizeVehicleType(string value)
        {
            if (string.Equals(value?.Trim(), Car, StringComparison.OrdinalIgnoreCase)) return Car;
            if (string.Equals(value?.Trim(), Bike, StringComparison.OrdinalIgnoreCase)) return Bike;
            return null;
        }
    }
}
