using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AcronisVariasContas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_acronis_workloads_ExternalId",
                table: "acronis_workloads");

            migrationBuilder.AddColumn<Guid>(
                name: "IntegrationId",
                table: "acronis_workloads",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-00000000ac01")); // máquinas existentes são da conta original (D62)

            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "acronis_integration",
                type: "character varying(80)",
                maxLength: 80,
                nullable: false,
                defaultValue: "Acronis"); // a conta existente vira "Acronis" (D61)

            migrationBuilder.CreateIndex(
                name: "IX_acronis_workloads_IntegrationId_ExternalId",
                table: "acronis_workloads",
                columns: new[] { "IntegrationId", "ExternalId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_acronis_workloads_IntegrationId_ExternalId",
                table: "acronis_workloads");

            migrationBuilder.DropColumn(
                name: "IntegrationId",
                table: "acronis_workloads");

            migrationBuilder.DropColumn(
                name: "Name",
                table: "acronis_integration");

            migrationBuilder.CreateIndex(
                name: "IX_acronis_workloads_ExternalId",
                table: "acronis_workloads",
                column: "ExternalId",
                unique: true);
        }
    }
}
