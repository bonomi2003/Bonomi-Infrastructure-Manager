using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AutomaticFailover : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AutoCooldownMinutes",
                table: "replication_groups",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AutoDetectionSeconds",
                table: "replication_groups",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AutoMaxDataLossSeconds",
                table: "replication_groups",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AutoPreferredTargetMemberId",
                table: "replication_groups",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AutomaticEnabledAt",
                table: "replication_groups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutomaticEnabledBy",
                table: "replication_groups",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutomaticLastState",
                table: "replication_groups",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PrimarySelfFencedAt",
                table: "replication_groups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SuspectedSince",
                table: "replication_groups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsAutomatic",
                table: "failover_operations",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoCooldownMinutes",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "AutoDetectionSeconds",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "AutoMaxDataLossSeconds",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "AutoPreferredTargetMemberId",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "AutomaticEnabledAt",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "AutomaticEnabledBy",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "AutomaticLastState",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "PrimarySelfFencedAt",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "SuspectedSince",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "IsAutomatic",
                table: "failover_operations");
        }
    }
}
