using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "server_metrics_hourly",
                columns: table => new
                {
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Hour = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Samples = table.Column<int>(type: "integer", nullable: false),
                    CpuAvg = table.Column<double>(type: "double precision", nullable: false),
                    CpuMax = table.Column<double>(type: "double precision", nullable: false),
                    MemoryAvg = table.Column<double>(type: "double precision", nullable: false),
                    MemoryMax = table.Column<double>(type: "double precision", nullable: false),
                    DiskAvg = table.Column<double>(type: "double precision", nullable: false),
                    DiskMax = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_server_metrics_hourly", x => new { x.ServerId, x.Hour });
                });

            migrationBuilder.CreateIndex(
                name: "IX_server_metrics_CollectedAt",
                table: "server_metrics",
                column: "CollectedAt");

            migrationBuilder.CreateIndex(
                name: "IX_server_metrics_hourly_Hour",
                table: "server_metrics_hourly",
                column: "Hour");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "server_metrics_hourly");

            migrationBuilder.DropIndex(
                name: "IX_server_metrics_CollectedAt",
                table: "server_metrics");
        }
    }
}
