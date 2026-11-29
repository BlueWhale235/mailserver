using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MailServer.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class RemoveWebmailSubmissionMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Both columns are unindexed. Native DROP COLUMN keeps the changes in one transaction.
            migrationBuilder.Sql("""
                ALTER TABLE "stored_messages" DROP COLUMN "WebmailRecipientsJson";
                ALTER TABLE "stored_messages" DROP COLUMN "WebmailSubmissionAccountId";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WebmailRecipientsJson",
                table: "stored_messages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "WebmailSubmissionAccountId",
                table: "stored_messages",
                type: "TEXT",
                nullable: true);
        }
    }
}
