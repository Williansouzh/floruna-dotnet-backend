using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AprovacaoDoBuqueETrocaDeMaterial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "job_id",
                table: "substitution_proposals",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "material_quantity",
                table: "substitution_proposals",
                type: "numeric(12,3)",
                precision: 12,
                scale: 3,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "original_inventory_item_id",
                table: "substitution_proposals",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "substitute_inventory_item_id",
                table: "substitution_proposals",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "bouquet_previews",
                table: "orders",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "job_id",
                table: "substitution_proposals");

            migrationBuilder.DropColumn(
                name: "material_quantity",
                table: "substitution_proposals");

            migrationBuilder.DropColumn(
                name: "original_inventory_item_id",
                table: "substitution_proposals");

            migrationBuilder.DropColumn(
                name: "substitute_inventory_item_id",
                table: "substitution_proposals");

            migrationBuilder.DropColumn(
                name: "bouquet_previews",
                table: "orders");
        }
    }
}
