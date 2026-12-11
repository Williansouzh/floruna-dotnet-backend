using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ItensDeInventarioEVinculos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "default_shelf_life_days",
                table: "inventory_items",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "lot_tracked",
                table: "inventory_items",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "variant_inventory_links",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: false),
                    variant_id = table.Column<string>(type: "character varying(28)", maxLength: 28, nullable: false),
                    inventory_item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_variant_inventory_links", x => x.id);
                    table.ForeignKey(
                        name: "fk_variant_inventory_links_inventory_items_inventory_item_id",
                        column: x => x.inventory_item_id,
                        principalTable: "inventory_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_variant_inventory_links_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_variant_inventory_links_inventory_item_id",
                table: "variant_inventory_links",
                column: "inventory_item_id");

            migrationBuilder.CreateIndex(
                name: "ix_variant_inventory_links_tenant_id_inventory_item_id_is_acti",
                table: "variant_inventory_links",
                columns: new[] { "tenant_id", "inventory_item_id", "is_active" });

            migrationBuilder.CreateIndex(
                name: "ix_variant_inventory_links_tenant_id_variant_id",
                table: "variant_inventory_links",
                columns: new[] { "tenant_id", "variant_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "variant_inventory_links");

            migrationBuilder.DropColumn(
                name: "default_shelf_life_days",
                table: "inventory_items");

            migrationBuilder.DropColumn(
                name: "lot_tracked",
                table: "inventory_items");
        }
    }
}
