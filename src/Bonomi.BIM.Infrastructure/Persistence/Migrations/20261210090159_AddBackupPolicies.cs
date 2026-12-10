using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBackupPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "backup_policies",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstanceName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DatabaseName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    FullAtUtc = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    FullEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    LogIntervalSeconds = table.Column<int>(type: "integer", nullable: false),
                    DifferentialIntervalHours = table.Column<int>(type: "integer", nullable: false),
                    MonthlyDay = table.Column<int>(type: "integer", nullable: false),
                    MonthlyAtUtc = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    FullRetentionDays = table.Column<int>(type: "integer", nullable: false),
                    DifferentialRetentionDays = table.Column<int>(type: "integer", nullable: false),
                    LogRetentionDays = table.Column<int>(type: "integer", nullable: false),
                    MonthlyRetentionMonths = table.Column<int>(type: "integer", nullable: false),
                    RetentionEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    RestoreTestDay = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    RestoreTestAtUtc = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_backup_policies", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_backup_policies_ServerId_InstanceName_DatabaseName",
                table: "backup_policies",
                columns: new[] { "ServerId", "InstanceName", "DatabaseName" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "backup_policies");
        }
    }
}
