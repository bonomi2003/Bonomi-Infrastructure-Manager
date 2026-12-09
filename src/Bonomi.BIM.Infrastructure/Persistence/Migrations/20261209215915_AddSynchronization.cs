using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSynchronization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "replication_groups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EnvironmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    PrimaryMemberId = table.Column<Guid>(type: "uuid", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    SynchronizationIntervalSeconds = table.Column<int>(type: "integer", nullable: false),
                    WarningLagSeconds = table.Column<int>(type: "integer", nullable: false),
                    CriticalLagSeconds = table.Column<int>(type: "integer", nullable: false),
                    FailoverMode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    LastSuccessfulBackupAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSuccessfulRestoreAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Databases = table.Column<List<string>>(type: "text[]", nullable: false),
                    IsPaused = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_replication_groups", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "replication_operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    MemberId = table.Column<Guid>(type: "uuid", nullable: false),
                    DatabaseName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    FileName = table.Column<string>(type: "character varying(260)", maxLength: 260, nullable: false),
                    BackupSetUuid = table.Column<Guid>(type: "uuid", nullable: true),
                    FirstLsn = table.Column<decimal>(type: "numeric(25,0)", precision: 25, scale: 0, nullable: true),
                    LastLsn = table.Column<decimal>(type: "numeric(25,0)", precision: 25, scale: 0, nullable: true),
                    Succeeded = table.Column<bool>(type: "boolean", nullable: false),
                    Message = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_replication_operations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "replication_states",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    MemberId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    DatabaseName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SqlState = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    RestoredLsn = table.Column<decimal>(type: "numeric(25,0)", precision: 25, scale: 0, nullable: true),
                    LastRestoredBackupFinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PendingFiles = table.Column<int>(type: "integer", nullable: false),
                    BlockReason = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ReportedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_replication_states", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "replication_members",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ShippingPath = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_replication_members", x => x.Id);
                    table.ForeignKey(
                        name: "FK_replication_members_replication_groups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "replication_groups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_replication_members_GroupId",
                table: "replication_members",
                column: "GroupId");

            migrationBuilder.CreateIndex(
                name: "IX_replication_members_ServerId",
                table: "replication_members",
                column: "ServerId");

            migrationBuilder.CreateIndex(
                name: "IX_replication_operations_GroupId_OccurredAt",
                table: "replication_operations",
                columns: new[] { "GroupId", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_replication_operations_MemberId_IdempotencyKey",
                table: "replication_operations",
                columns: new[] { "MemberId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_replication_states_GroupId_MemberId_DatabaseName",
                table: "replication_states",
                columns: new[] { "GroupId", "MemberId", "DatabaseName" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "replication_members");

            migrationBuilder.DropTable(
                name: "replication_operations");

            migrationBuilder.DropTable(
                name: "replication_states");

            migrationBuilder.DropTable(
                name: "replication_groups");
        }
    }
}
