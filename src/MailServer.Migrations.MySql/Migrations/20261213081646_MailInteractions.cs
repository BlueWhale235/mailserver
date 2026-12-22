using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MailServer.Migrations.MySql.Migrations
{
    /// <inheritdoc />
    public partial class MailInteractions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DsnOptions",
                table: "delivery_jobs",
                type: "longtext",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DsnOptions",
                table: "bounce_notifications",
                type: "longtext",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "mail_interactions",
                columns: table => new
                {
                    Key = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    AccountId = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false),
                    Payload = table.Column<string>(type: "longtext", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mail_interactions", x => x.Key);
                    table.ForeignKey(
                        name: "FK_mail_interactions_mail_accounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "mail_accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_mail_interactions_AccountId_Kind",
                table: "mail_interactions",
                columns: new[] { "AccountId", "Kind" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "mail_interactions");

            migrationBuilder.DropColumn(
                name: "DsnOptions",
                table: "delivery_jobs");

            migrationBuilder.DropColumn(
                name: "DsnOptions",
                table: "bounce_notifications");
        }
    }
}
