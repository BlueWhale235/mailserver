using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MailServer.Migrations.MySql.Migrations
{
    /// <inheritdoc />
    public partial class DurableBounceNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "bounce_notifications",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    DeliveryAttempt = table.Column<int>(type: "int", nullable: false),
                    Sender = table.Column<string>(type: "varchar(320)", maxLength: 320, nullable: false),
                    Recipient = table.Column<string>(type: "varchar(320)", maxLength: 320, nullable: false),
                    Reason = table.Column<string>(type: "longtext", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    AvailableAt = table.Column<DateTimeOffset>(type: "datetime", nullable: true),
                    Claims = table.Column<int>(type: "int", nullable: false),
                    LastError = table.Column<string>(type: "longtext", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bounce_notifications", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_bounce_notifications_AvailableAt_Id",
                table: "bounce_notifications",
                columns: new[] { "AvailableAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_bounce_notifications_JobId_DeliveryAttempt",
                table: "bounce_notifications",
                columns: new[] { "JobId", "DeliveryAttempt" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bounce_notifications");
        }
    }
}
