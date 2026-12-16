using System.ComponentModel.DataAnnotations;

namespace OCPP.Core.Management.Models.Auth
{
    public class UserVehicleRequestDto
    {
        public string EVManufacturerID { get; set; }

        public string CarModelID { get; set; }

        [Required]
        public string CarRegistrationNumber { get; set; }
    }

    public class UserVehicleUpdateDto
    {
        [Required]
        public string RecId { get; set; }

        public string EVManufacturerID { get; set; }

        public string CarModelID { get; set; }

        public string CarRegistrationNumber { get; set; }
    }

    /// <summary>User pauses / resumes Autocharge on a linked vehicle</summary>
    public class VehicleAutochargeToggleDto
    {
        public bool Enabled { get; set; }
    }

    /// <summary>Admin sets or clears a vehicle's Autocharge MAC</summary>
    public class AdminVehicleAutochargeDto
    {
        [Required]
        public string VehicleId { get; set; }

        /// <summary>Any format ("VID:60A434D0273E", "60:A4:34:D0:27:3E", ...). Empty = unlink.</summary>
        public string Mac { get; set; }

        public bool Enabled { get; set; } = true;
    }

    public class SessionVehicleLinkDto
    {
        [Required]
        public string SessionId { get; set; }

        [Required]
        public string VehicleId { get; set; }
    }
}
