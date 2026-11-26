using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MailServer.Migrations.MySql.Migrations
{
    /// <inheritdoc />
    public partial class DomainDeliveryProbes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "domain_delivery_probes",
                columns: table => new
                {
                    DomainId = table.Column<long>(type: "bigint", nullable: false),
                    MessageId = table.Column<long>(type: "bigint", nullable: false),
                    DeliveryJobId = table.Column<long>(type: "bigint", nullable: false),
                    InternetMessageId = table.Column<string>(type: "varchar(320)", maxLength: 320, nullable: false),
                    Sender = table.Column<string>(type: "varchar(254)", maxLength: 254, nullable: false),
                    Recipient = table.Column<string>(type: "varchar(254)", maxLength: 254, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetime", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetime", nullable: false),
                    ReplyMessageId = table.Column<long>(type: "bigint", nullable: true),
                    RepliedAt = table.Column<DateTimeOffset>(type: "datetime", nullable: true),
                    Status = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false),
                    Route = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: true),
                    Stage = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: true),
                    RemoteHost = table.Column<string>(type: "varchar(320)", maxLength: 320, nullable: true),
                    RemoteAddress = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true),
                    TlsProtocol = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: true),
                    TlsCipherSuite = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: true),
                    SmtpStatusCode = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: true),
                    SmtpResponse = table.Column<string>(type: "varchar(4096)", maxLength: 4096, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_domain_delivery_probes", x => x.DomainId);
                    table.ForeignKey(
                        name: "FK_domain_delivery_probes_mail_domains_DomainId",
                        column: x => x.DomainId,
                        principalTable: "mail_domains",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "domain_delivery_probes");
        }
    }
}
