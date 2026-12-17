using System;
using System.ComponentModel.DataAnnotations;

namespace OCPP.Core.Management.Models.ChargingHub
{
    public class ChargingStationRequestDto
    {
        [Required]
        public string ChargingHubId { get; set; }
        
        [Required]
        public string ChargingPointId { get; set; }

        /// <summary>
        /// Optional display name for the ChargePoint. Defaults to "Station {ChargingPointId}" if not supplied.
        /// </summary>
        public string ChargePointName { get; set; }
        
        [Range(1, 10)]
        public int ChargingGunCount { get; set; }
        
        public string ChargingStationImage { get; set; }

        /// <summary>
        /// "AC" or "DC" (any casing). Optional: a new station defaults to "AC"; an update keeps the current value.
        /// </summary>
        public string CurrentType { get; set; }

        /// <summary>
        /// "Car" or "Bike" (any casing). Optional: a new station defaults to "Car"; an update keeps the current value.
        /// </summary>
        public string VehicleType { get; set; }
    }

    public class ChargingStationUpdateDto : ChargingStationRequestDto
    {
        [Required]
        public string RecId { get; set; }
    }
}
