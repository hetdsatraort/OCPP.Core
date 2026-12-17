using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OCPP.Core.Database.Migrations
{
    /// <inheritdoc />
    public partial class ACDCDemarcartion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CurrentType",
                table: "ChargingStations",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "AC");

            migrationBuilder.AddColumn<string>(
                name: "VehicleType",
                table: "ChargingStations",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "Car");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CurrentType",
                table: "ChargingStations");

            migrationBuilder.DropColumn(
                name: "VehicleType",
                table: "ChargingStations");
        }
    }
}
