using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OCPP.Core.Database.Migrations
{
    /// <inheritdoc />
    public partial class UserEmailPreferencesAndLog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            //migrationBuilder.DropIndex(
            //    name: "IX_UserNotification_EmailLog",
            //    table: "UserNotification");

            migrationBuilder.AddColumn<string>(
                name: "EmailTo",
                table: "UserNotification",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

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

            migrationBuilder.CreateIndex(
                name: "IX_UserNotification_EmailLog",
                table: "UserNotification",
                columns: new[] { "CreatedOn", "RecId" },
                filter: "[EmailTemplate] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "EmailStatus", "EmailTemplate", "UserId" });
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

            migrationBuilder.CreateIndex(
                name: "IX_UserNotification_EmailLog",
                table: "UserNotification",
                columns: new[] { "CreatedOn", "RecId" })
                .Annotation("SqlServer:Include", new[] { "EmailStatus", "EmailTemplate", "UserId" });
        }
    }
}
