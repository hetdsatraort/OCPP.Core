using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OCPP.Core.Database.Migrations
{
    /// <inheritdoc />
    public partial class WalletDateIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_WalletTransactionLogs_CreatedOn",
                table: "WalletTransactionLogs",
                columns: new[] { "CreatedOn", "RecId" },
                filter: "[Active] = 1")
                .Annotation("SqlServer:Include", new[] { "UserId", "TransactionType", "PreviousCreditBalance", "CurrentCreditBalance", "ChargingSessionId", "AdditionalInfo1" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WalletTransactionLogs_CreatedOn",
                table: "WalletTransactionLogs");
        }
    }
}
