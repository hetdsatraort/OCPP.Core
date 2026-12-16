using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace OCPP.Core.Database.EVCDTO
{
    public class ChargingSession
    {
        public string RecId { get; set; }
        public string UserId { get; set; }
        public int? TransactionId { get; set; }
        public string ChargingGunId { get; set; }
        public string ChargingStationID { get; set; }
        public string StartMeterReading { get; set; }
        public string EndMeterReading { get; set; }
        public string EnergyTransmitted { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime EndTime { get; set; }
        public string ChargingSpeed { get; set; }
        public string ChargingTariff { get; set; }
        public string ChargingTotalFee { get; set; }
        public int Active { get; set; }
        public DateTime CreatedOn { get; set; }
        public DateTime UpdatedOn { get; set; }
        public double? SoCStart { get; set; }
        public double? SoCEnd { get; set; }
        public DateTime? SoCLastUpdate { get; set; }
        
        // Session Limits
        public double? EnergyLimit { get; set; }  // kWh
        public double? CostLimit { get; set; }  // Currency units
        public int? TimeLimit { get; set; }  // Minutes
        public double? BatteryIncreaseLimit { get; set; }  // Percentage (0-100)

        public string VehicleId { get; set; }

        // How the session was started: "App" or "Autocharge" (see ChargingSessionStartSources). Null on older rows = App.
        public string StartSource { get; set; }

        // Why the session ended — a SessionStopReasons code written by the code path that ended it.
        // Null on sessions closed before these columns existed (readers fall back to wallet-log text).
        public string StopReason { get; set; }
        /// <summary>Extra context, e.g. the violated limits "Energy, Cost"</summary>
        public string StopReasonDetail { get; set; }
    }
}
