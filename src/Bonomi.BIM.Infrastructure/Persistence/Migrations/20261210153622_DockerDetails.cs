using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DockerDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ComposeProject",
                table: "docker_containers",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ComposeService",
                table: "docker_containers",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "CpuLimit",
                table: "docker_containers",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "MemoryLimitBytes",
                table: "docker_containers",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Mounts",
                table: "docker_containers",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Networks",
                table: "docker_containers",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Ports",
                table: "docker_containers",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RestartCount",
                table: "docker_containers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RestartCountAtWindowStart",
                table: "docker_containers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RestartPolicy",
                table: "docker_containers",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RestartWindowStartedAt",
                table: "docker_containers",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ComposeProject",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "ComposeService",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "CpuLimit",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "MemoryLimitBytes",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "Mounts",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "Networks",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "Ports",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "RestartCount",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "RestartCountAtWindowStart",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "RestartPolicy",
                table: "docker_containers");

            migrationBuilder.DropColumn(
                name: "RestartWindowStartedAt",
                table: "docker_containers");
        }
    }
}
