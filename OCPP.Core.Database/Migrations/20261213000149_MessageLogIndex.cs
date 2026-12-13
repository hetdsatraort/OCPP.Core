using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OCPP.Core.Database.Migrations
{
    /// <inheritdoc />
    public partial class MessageLogIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_MessageLog_ChargePointId_ConnectorId_LogTime",
                table: "MessageLog",
                columns: new[] { "ChargePointId", "ConnectorId", "LogTime" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MessageLog_ChargePointId_ConnectorId_LogTime",
                table: "MessageLog");
        }
    }
}
