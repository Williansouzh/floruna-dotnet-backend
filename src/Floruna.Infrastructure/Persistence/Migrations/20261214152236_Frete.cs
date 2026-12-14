using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Frete : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "height_cm",
                table: "products",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "length_cm",
                table: "products",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "weight_grams",
                table: "products",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "width_cm",
                table: "products",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "shipping_settings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    origin_zip = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    sender_name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    sender_email = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    sender_phone = table.Column<string>(type: "character varying(13)", maxLength: 13, nullable: false),
                    sender_document = table.Column<string>(type: "character varying(14)", maxLength: 14, nullable: false),
                    street = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    number = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    complement = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    neighborhood = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    city = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    state = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                    extra_production_days = table.Column<int>(type: "integer", nullable: false),
                    enabled_services = table.Column<List<string>>(type: "text[]", nullable: false),
                    fallback_mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    fallback_message = table.Column<string>(type: "character varying(280)", maxLength: 280, nullable: false),
                    local_zone_priority = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    default_height_cm = table.Column<int>(type: "integer", nullable: true),
                    default_length_cm = table.Column<int>(type: "integer", nullable: true),
                    default_weight_grams = table.Column<int>(type: "integer", nullable: true),
                    default_width_cm = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_shipping_settings", x => x.id);
                    table.CheckConstraint("ck_shipping_settings_fallback_mode", "fallback_mode IN ('flat_rate', 'message')");
                    table.CheckConstraint("ck_shipping_settings_local_zone_priority", "local_zone_priority IN ('both', 'local_only')");
                    table.CheckConstraint("ck_shipping_settings_production_days", "extra_production_days BETWEEN 0 AND 30");
                    table.ForeignKey(
                        name: "fk_shipping_settings_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_products_package_all_or_none",
                table: "products",
                sql: "(weight_grams IS NULL) = (height_cm IS NULL) AND (weight_grams IS NULL) = (width_cm IS NULL) AND (weight_grams IS NULL) = (length_cm IS NULL)");

            migrationBuilder.CreateIndex(
                name: "ix_shipping_settings_tenant_id",
                table: "shipping_settings",
                column: "tenant_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "shipping_settings");

            migrationBuilder.DropCheckConstraint(
                name: "ck_products_package_all_or_none",
                table: "products");

            migrationBuilder.DropColumn(
                name: "height_cm",
                table: "products");

            migrationBuilder.DropColumn(
                name: "length_cm",
                table: "products");

            migrationBuilder.DropColumn(
                name: "weight_grams",
                table: "products");

            migrationBuilder.DropColumn(
                name: "width_cm",
                table: "products");
        }
    }
}
