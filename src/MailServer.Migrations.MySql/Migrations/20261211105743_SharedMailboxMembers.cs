using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MailServer.Migrations.MySql.Migrations
{
    /// <inheritdoc />
    public partial class SharedMailboxMembers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "shared_mailbox_members",
                columns: table => new
                {
                    SharedAccountId = table.Column<long>(type: "bigint", nullable: false),
                    MemberAccountId = table.Column<long>(type: "bigint", nullable: false),
                    DomainId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_shared_mailbox_members", x => new { x.SharedAccountId, x.MemberAccountId });
                    table.ForeignKey(
                        name: "FK_shared_mailbox_members_mail_accounts_MemberAccountId_DomainId",
                        columns: x => new { x.MemberAccountId, x.DomainId },
                        principalTable: "mail_accounts",
                        principalColumns: new[] { "Id", "DomainId" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_shared_mailbox_members_mail_accounts_SharedAccountId_DomainId",
                        columns: x => new { x.SharedAccountId, x.DomainId },
                        principalTable: "mail_accounts",
                        principalColumns: new[] { "Id", "DomainId" },
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_shared_mailbox_members_MemberAccountId_DomainId",
                table: "shared_mailbox_members",
                columns: new[] { "MemberAccountId", "DomainId" });

            migrationBuilder.CreateIndex(
                name: "IX_shared_mailbox_members_SharedAccountId_DomainId",
                table: "shared_mailbox_members",
                columns: new[] { "SharedAccountId", "DomainId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "shared_mailbox_members");
        }
    }
}
