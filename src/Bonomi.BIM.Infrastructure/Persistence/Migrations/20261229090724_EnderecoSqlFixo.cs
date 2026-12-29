using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EnderecoSqlFixo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SqlRoutingPort",
                table: "replication_groups",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<List<Guid>>(
                name: "SqlRoutingServerIds",
                table: "replication_groups",
                type: "uuid[]",
                nullable: false,
                defaultValueSql: "'{}'::uuid[]"); // grupos que já existem começam com o endereço fixo desligado

            migrationBuilder.CreateTable(
                name: "sql_route_states",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    Port = table.Column<int>(type: "integer", nullable: false),
                    Endpoint = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Listening = table.Column<bool>(type: "boolean", nullable: false),
                    Error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ActiveConnections = table.Column<int>(type: "integer", nullable: false),
                    Unreachable = table.Column<List<string>>(type: "text[]", nullable: false),
                    ReportedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sql_route_states", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_sql_route_states_GroupId_ServerId",
                table: "sql_route_states",
                columns: new[] { "GroupId", "ServerId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sql_route_states");

            migrationBuilder.DropColumn(
                name: "SqlRoutingPort",
                table: "replication_groups");

            migrationBuilder.DropColumn(
                name: "SqlRoutingServerIds",
                table: "replication_groups");
        }
    }
}
