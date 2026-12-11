using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SettingsBillingStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "billing_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    amount_cents = table.Column<long>(type: "bigint", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_billing_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_billing_events_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "storage_usages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    used_bytes = table.Column<long>(type: "bigint", nullable: false),
                    initialized = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_storage_usages", x => x.id);
                    table.CheckConstraint("ck_storage_usages_non_negative", "used_bytes >= 0");
                    table.ForeignKey(
                        name: "fk_storage_usages_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "store_settings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    gift_card_price_cents = table.Column<long>(type: "bigint", nullable: false),
                    delivery_fee_cents = table.Column<long>(type: "bigint", nullable: false),
                    alert_emails = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    checkout_strict_workflow = table.Column<bool>(type: "boolean", nullable: false),
                    assembly_queue_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    bouquet_approval_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    bouquet_approval_window_minutes = table.Column<int>(type: "integer", nullable: false),
                    bouquet_approval_on_timeout = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    whatsapp_number = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    delivery_time_cutoff_hour = table.Column<int>(type: "integer", nullable: false),
                    daily_pick_product_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    inventory_source_of_truth = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    theme_json = table.Column<string>(type: "jsonb", nullable: false),
                    home_sections_json = table.Column<string>(type: "jsonb", nullable: false),
                    saved_themes_json = table.Column<string>(type: "jsonb", nullable: false),
                    order_fields_json = table.Column<string>(type: "jsonb", nullable: false),
                    message_templates_json = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_store_settings", x => x.id);
                    table.CheckConstraint("ck_store_settings_cutoff_hour", "delivery_time_cutoff_hour BETWEEN 0 AND 23");
                    table.CheckConstraint("ck_store_settings_money_non_negative", "gift_card_price_cents >= 0 AND delivery_fee_cents >= 0");
                    table.ForeignKey(
                        name: "fk_store_settings_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_billing_events_tenant_id_created_at",
                table: "billing_events",
                columns: new[] { "tenant_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_storage_usages_tenant_id",
                table: "storage_usages",
                column: "tenant_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_store_settings_tenant_id",
                table: "store_settings",
                column: "tenant_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "billing_events");

            migrationBuilder.DropTable(
                name: "storage_usages");

            migrationBuilder.DropTable(
                name: "store_settings");
        }
    }
}
