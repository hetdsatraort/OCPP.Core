using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OCPP.Core.Database.Migrations
{
    /// <summary>
    /// Admin email log + customer email preferences:
    /// - UserNotification.EmailTo: the address an email actually went to.
    /// - IX_UserNotification_EmailLog: filtered (email rows only) covering index for the log and its stats.
    /// - UserEmailPreference: sparse per-customer opt-outs, keyed (UserId, Category).
    /// Hand-written (no Designer file): the attributes below are what EF uses to find it.
    /// </summary>
    [DbContext(typeof(OCPPCoreContext))]
    [Migration("20261212120000_EmailLogAndPreferences")]
    public partial class EmailLogAndPreferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EmailTo",
                table: "UserNotification",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserNotification_EmailLog",
                table: "UserNotification",
                columns: new[] { "CreatedOn", "RecId" },
                filter: "[EmailTemplate] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "EmailStatus", "EmailTemplate", "UserId" });

            migrationBuilder.CreateTable(
                name: "UserEmailPreference",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    Category = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Enabled = table.Column<bool>(type: "bit", nullable: false),
                    UpdatedOn = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserEmailPreference", x => new { x.UserId, x.Category });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UserEmailPreference");

            migrationBuilder.DropIndex(
                name: "IX_UserNotification_EmailLog",
                table: "UserNotification");

            migrationBuilder.DropColumn(
                name: "EmailTo",
                table: "UserNotification");
        }
    }
}
