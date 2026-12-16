using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OCPP.Core.Database.Migrations
{
    /// <inheritdoc />
    public partial class AutoCharge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AutochargeEnabled",
                table: "UserVehicles",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "AutochargeLinkedOn",
                table: "UserVehicles",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutochargeMac",
                table: "UserVehicles",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastVehicleId",
                table: "ConnectorStatus",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastVehicleIdTime",
                table: "ConnectorStatus",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StartSource",
                table: "ChargingSessions",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserVehicles_AutochargeMac",
                table: "UserVehicles",
                column: "AutochargeMac");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UserVehicles_AutochargeMac",
                table: "UserVehicles");

            migrationBuilder.DropColumn(
                name: "AutochargeEnabled",
                table: "UserVehicles");

            migrationBuilder.DropColumn(
                name: "AutochargeLinkedOn",
                table: "UserVehicles");

            migrationBuilder.DropColumn(
                name: "AutochargeMac",
                table: "UserVehicles");

            migrationBuilder.DropColumn(
                name: "LastVehicleId",
                table: "ConnectorStatus");

            migrationBuilder.DropColumn(
                name: "LastVehicleIdTime",
                table: "ConnectorStatus");

            migrationBuilder.DropColumn(
                name: "StartSource",
                table: "ChargingSessions");
        }
    }
}
