using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LogsDeAplicacao : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "app_logs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    level = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    context = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    message = table.Column<string>(type: "character varying(2001)", maxLength: 2001, nullable: false),
                    stack = table.Column<string>(type: "character varying(8001)", maxLength: 8001, nullable: false),
                    tenant_slug = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    request_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app_logs", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_app_logs_created_at",
                table: "app_logs",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_app_logs_level_created_at",
                table: "app_logs",
                columns: new[] { "level", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_app_logs_tenant_slug_created_at",
                table: "app_logs",
                columns: new[] { "tenant_slug", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "app_logs");
        }
    }
}
