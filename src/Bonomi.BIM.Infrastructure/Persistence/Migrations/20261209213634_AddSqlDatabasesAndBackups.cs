using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSqlDatabasesAndBackups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "backup_files",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DatabaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    CommandId = table.Column<Guid>(type: "uuid", nullable: true),
                    BackupType = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    BackupSetUuid = table.Column<Guid>(type: "uuid", nullable: true),
                    FileName = table.Column<string>(type: "character varying(260)", maxLength: 260, nullable: false),
                    FilePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FirstLsn = table.Column<decimal>(type: "numeric(25,0)", precision: 25, scale: 0, nullable: false),
                    LastLsn = table.Column<decimal>(type: "numeric(25,0)", precision: 25, scale: 0, nullable: false),
                    CheckpointLsn = table.Column<decimal>(type: "numeric(25,0)", precision: 25, scale: 0, nullable: false),
                    DatabaseBackupLsn = table.Column<decimal>(type: "numeric(25,0)", precision: 25, scale: 0, nullable: false),
                    RecoveryForkId = table.Column<Guid>(type: "uuid", nullable: true),
                    FirstRecoveryForkId = table.Column<Guid>(type: "uuid", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ErrorMessage = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_backup_files", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "sql_databases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstanceName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Edition = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    IsExpress = table.Column<bool>(type: "boolean", nullable: false),
                    State = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    RecoveryModel = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DataSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    LogSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    LogUsedBytes = table.Column<long>(type: "bigint", nullable: true),
                    ActiveConnections = table.Column<int>(type: "integer", nullable: false),
                    ReportedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sql_databases", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_backup_files_DatabaseId_BackupSetUuid",
                table: "backup_files",
                columns: new[] { "DatabaseId", "BackupSetUuid" });

            migrationBuilder.CreateIndex(
                name: "IX_backup_files_DatabaseId_RecordedAt",
                table: "backup_files",
                columns: new[] { "DatabaseId", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_sql_databases_ServerId_InstanceName_Name",
                table: "sql_databases",
                columns: new[] { "ServerId", "InstanceName", "Name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "backup_files");

            migrationBuilder.DropTable(
                name: "sql_databases");
        }
    }
}
