using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SqlDatabaseOptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutoClose",
                table: "sql_databases",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AutoShrink",
                table: "sql_databases",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BlockedSessions",
                table: "sql_databases",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LongestBlockSeconds",
                table: "sql_databases",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PageVerify",
                table: "sql_databases",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoClose",
                table: "sql_databases");

            migrationBuilder.DropColumn(
                name: "AutoShrink",
                table: "sql_databases");

            migrationBuilder.DropColumn(
                name: "BlockedSessions",
                table: "sql_databases");

            migrationBuilder.DropColumn(
                name: "LongestBlockSeconds",
                table: "sql_databases");

            migrationBuilder.DropColumn(
                name: "PageVerify",
                table: "sql_databases");
        }
    }
}
