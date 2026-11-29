using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MailServer.Migrations.MySql.Migrations
{
    /// <inheritdoc />
    public partial class RemoveWebmailSubmissionMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE `stored_messages`
                    DROP COLUMN `WebmailRecipientsJson`,
                    DROP COLUMN `WebmailSubmissionAccountId`;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WebmailRecipientsJson",
                table: "stored_messages",
                type: "longtext",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "WebmailSubmissionAccountId",
                table: "stored_messages",
                type: "char(36)",
                nullable: true);
        }
    }
}
