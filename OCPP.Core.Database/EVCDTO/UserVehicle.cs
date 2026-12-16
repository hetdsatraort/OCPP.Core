using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace OCPP.Core.Database.EVCDTO
{
    public class UserVehicle
    {
        public string RecId { get; set; }
        public string UserId { get; set; }
        public string EVManufacturerID { get; set; }
        public string CarModelID { get; set; }
        public string CarModelVariant { get; set; }
        public string CarRegistrationNumber { get; set; }
        public int DefaultConfig { get; set; }
        public string BatteryTypeId { get; set; }
        public string BatteryCapacityId { get; set; }
        public string ChargerTypeId { get; set; }
        public int Active { get; set; }

        // Autocharge: the vehicle's MAC (EVCCID) as the charger reports it in "VID:<mac>" idTags,
        // normalized to 12 uppercase hex digits without separators. Null = not linked.
        public string AutochargeMac { get; set; }
        // 1 = plugging this vehicle in starts a session on its own; 0 = linked but paused by the user/admin
        public int AutochargeEnabled { get; set; }
        public DateTime? AutochargeLinkedOn { get; set; }
        public DateTime CreatedOn { get; set; }
        public DateTime UpdatedOn { get; set; }
    }
}
