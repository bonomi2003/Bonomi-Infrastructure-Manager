using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bonomi.BIM.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddEnvironments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "projects",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Company = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_projects", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "environments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_environments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_environments_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "projects",
                columns: new[] { "Id", "Company", "CreatedAt", "Description", "Name" },
                values: new object[] { new Guid("00000000-0000-0000-0000-000000000019"), "Bonomi Sistemas", new DateTimeOffset(new DateTime(2026, 12, 10, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null, "Fiado Digital" });

            migrationBuilder.InsertData(
                table: "environments",
                columns: new[] { "Id", "CreatedAt", "Description", "Kind", "Name", "ProjectId" },
                values: new object[] { new Guid("00000000-0000-0000-0000-00000000001a"), new DateTimeOffset(new DateTime(2026, 12, 10, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), null, "Production", "Produção", new Guid("00000000-0000-0000-0000-000000000019") });

            migrationBuilder.CreateIndex(
                name: "IX_environments_ProjectId_Name",
                table: "environments",
                columns: new[] { "ProjectId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_projects_Name",
                table: "projects",
                column: "Name",
                unique: true);

            // Servidores e aplicações cadastrados antes com outro id de ambiente ganham um ambiente "importado" no
            // projeto padrão, para continuarem válidos (SDD §19.1). Renomeie-os em Configurações → Ambientes.
            migrationBuilder.Sql("""
                INSERT INTO environments ("Id", "ProjectId", "Name", "Kind", "Description", "CreatedAt")
                SELECT ids."EnvironmentId", '00000000-0000-0000-0000-000000000019',
                       'Importado ' || left(ids."EnvironmentId"::text, 8), 'Production', 'Criado pela migração a partir de cadastros antigos', now()
                FROM (SELECT "EnvironmentId" FROM servers UNION SELECT "EnvironmentId" FROM applications) ids
                WHERE ids."EnvironmentId" NOT IN (SELECT "Id" FROM environments);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "environments");

            migrationBuilder.DropTable(
                name: "projects");
        }
    }
}
