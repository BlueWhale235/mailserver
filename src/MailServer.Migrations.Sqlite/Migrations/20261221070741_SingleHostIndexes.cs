using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MailServer.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class SingleHostIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_delivery_jobs_Status_NextAttemptAt",
                table: "delivery_jobs");

            migrationBuilder.CreateIndex(
                name: "ix_folder_active_uid",
                table: "mailbox_messages",
                columns: new[] { "MailboxId", "DeletedAt", "Uid" });

            migrationBuilder.CreateIndex(
                name: "ix_folder_changes",
                table: "mailbox_messages",
                columns: new[] { "MailboxId", "ModSeq" });

            migrationBuilder.CreateIndex(
                name: "ix_folder_page",
                table: "mailbox_messages",
                columns: new[] { "MailboxId", "DeletedAt", "InternalDate", "Id" });

            migrationBuilder.CreateIndex(
                name: "ix_delivery_expired",
                table: "delivery_jobs",
                columns: new[] { "Status", "LeaseUntil" });

            migrationBuilder.CreateIndex(
                name: "ix_delivery_ready",
                table: "delivery_jobs",
                columns: new[] { "Status", "NextAttemptAt", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_folder_active_uid",
                table: "mailbox_messages");

            migrationBuilder.DropIndex(
                name: "ix_folder_changes",
                table: "mailbox_messages");

            migrationBuilder.DropIndex(
                name: "ix_folder_page",
                table: "mailbox_messages");

            migrationBuilder.DropIndex(
                name: "ix_delivery_expired",
                table: "delivery_jobs");

            migrationBuilder.DropIndex(
                name: "ix_delivery_ready",
                table: "delivery_jobs");

            migrationBuilder.CreateIndex(
                name: "IX_delivery_jobs_Status_NextAttemptAt",
                table: "delivery_jobs",
                columns: new[] { "Status", "NextAttemptAt" });
        }
    }
}
