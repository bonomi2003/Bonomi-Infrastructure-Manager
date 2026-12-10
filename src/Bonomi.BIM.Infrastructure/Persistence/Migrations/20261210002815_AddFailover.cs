using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFailover : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SqlEndpoint",
                table: "replication_members",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<List<Guid>>(
                name: "WitnessServerIds",
                table: "replication_groups",
                type: "uuid[]",
                nullable: false,
                defaultValueSql: "'{}'::uuid[]");

            migrationBuilder.CreateTable(
                name: "failover_operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ReplicationGroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetMemberId = table.Column<Guid>(type: "uuid", nullable: false),
                    BaseGeneration = table.Column<long>(type: "bigint", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FencingMethod = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    FencingEvidence = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ShippingPath = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    ApprovedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ApprovedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ApproverRole = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    ApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RecoveryPoint = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PrimaryLastBackupAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_failover_operations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "quorum_votes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    VoterId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubjectMemberId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrimaryUnavailable = table.Column<bool>(type: "boolean", nullable: false),
                    ConsecutiveFailures = table.Column<int>(type: "integer", nullable: false),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_quorum_votes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "failover_steps",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Order = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Detail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_failover_steps", x => x.Id);
                    table.ForeignKey(
                        name: "FK_failover_steps_failover_operations_OperationId",
                        column: x => x.OperationId,
                        principalTable: "failover_operations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_failover_operations_ReplicationGroupId_RequestedAt",
                table: "failover_operations",
                columns: new[] { "ReplicationGroupId", "RequestedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_failover_operations_Status",
                table: "failover_operations",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_failover_steps_OperationId",
                table: "failover_steps",
                column: "OperationId");

            migrationBuilder.CreateIndex(
                name: "IX_quorum_votes_GroupId_VoterId",
                table: "quorum_votes",
                columns: new[] { "GroupId", "VoterId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "failover_steps");

            migrationBuilder.DropTable(
                name: "quorum_votes");

            migrationBuilder.DropTable(
                name: "failover_operations");

            migrationBuilder.DropColumn(
                name: "SqlEndpoint",
                table: "replication_members");

            migrationBuilder.DropColumn(
                name: "WitnessServerIds",
                table: "replication_groups");
        }
    }
}
