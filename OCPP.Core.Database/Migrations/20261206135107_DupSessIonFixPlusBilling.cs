using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OCPP.Core.Database.Migrations
{
    /// <inheritdoc />
    public partial class DupSessIonFixPlusBilling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_WalletTransactionLogs_SessionDebit",
                table: "WalletTransactionLogs",
                column: "ChargingSessionId",
                unique: true,
                filter: "[ChargingSessionId] IS NOT NULL AND [TransactionType] = 'Debit' AND [Active] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_ChargingSessions_TransactionId_Active",
                table: "ChargingSessions",
                column: "TransactionId",
                unique: true,
                filter: "[TransactionId] IS NOT NULL AND [Active] = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WalletTransactionLogs_SessionDebit",
                table: "WalletTransactionLogs");

            migrationBuilder.DropIndex(
                name: "IX_ChargingSessions_TransactionId_Active",
                table: "ChargingSessions");
        }
    }
}
