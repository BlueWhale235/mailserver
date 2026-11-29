using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MailServer.Migrations.MySql.Migrations;

public partial class DomainDnsSettingsText : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE `domain_dns_settings`
                MODIFY COLUMN `SpfIpv4` TEXT NOT NULL,
                MODIFY COLUMN `SpfIpv6` TEXT NOT NULL,
                MODIFY COLUMN `SpfIncludes` TEXT NOT NULL,
                MODIFY COLUMN `SpfCustomMechanisms` TEXT NOT NULL,
                MODIFY COLUMN `DmarcAggregateReportUris` TEXT NOT NULL,
                MODIFY COLUMN `DmarcForensicReportUris` TEXT NOT NULL,
                MODIFY COLUMN `MtaStsMxPatterns` TEXT NOT NULL,
                MODIFY COLUMN `TlsReportUris` TEXT NOT NULL,
                MODIFY COLUMN `DaneTlsaRecords` TEXT NOT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // 初始迁移也使用 TEXT。改回 VARCHAR 会重新触发 utf8mb4 的单行上限。
    }
}
