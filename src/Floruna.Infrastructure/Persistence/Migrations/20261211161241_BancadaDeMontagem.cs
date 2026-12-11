using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BancadaDeMontagem : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "assembly_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_item_index = table.Column<int>(type: "integer", nullable: false),
                    variant_id = table.Column<string>(type: "character varying(28)", maxLength: 28, nullable: true),
                    product_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    quantity = table.Column<int>(type: "integer", nullable: false),
                    composition_version_id = table.Column<Guid>(type: "uuid", nullable: false),
                    composition_version = table.Column<int>(type: "integer", nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    due_date = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    allocated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ready_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    blocked_reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    lines = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_assembly_jobs", x => x.id);
                    table.ForeignKey(
                        name: "fk_assembly_jobs_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "waste_records",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: true),
                    inventory_item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    total_cost_cents = table.Column<long>(type: "bigint", nullable: false),
                    actor_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    note = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_waste_records", x => x.id);
                    table.ForeignKey(
                        name: "fk_waste_records_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "material_allocations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    inventory_item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    reserved_quantity = table.Column<int>(type: "integer", nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_material_allocations", x => x.id);
                    table.ForeignKey(
                        name: "fk_material_allocations_assembly_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "assembly_jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_material_allocations_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "material_consumptions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    inventory_item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<int>(type: "integer", nullable: false),
                    expected_quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    total_cost_cents = table.Column<long>(type: "bigint", nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_material_consumptions", x => x.id);
                    table.ForeignKey(
                        name: "fk_material_consumptions_assembly_jobs_job_id",
                        column: x => x.job_id,
                        principalTable: "assembly_jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_material_consumptions_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_assembly_jobs_tenant_id_order_id_order_item_index",
                table: "assembly_jobs",
                columns: new[] { "tenant_id", "order_id", "order_item_index" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_assembly_jobs_tenant_id_state_due_date",
                table: "assembly_jobs",
                columns: new[] { "tenant_id", "state", "due_date" });

            migrationBuilder.CreateIndex(
                name: "ix_material_allocations_job_id",
                table: "material_allocations",
                column: "job_id");

            migrationBuilder.CreateIndex(
                name: "ix_material_allocations_tenant_id_idempotency_key",
                table: "material_allocations",
                columns: new[] { "tenant_id", "idempotency_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_material_allocations_tenant_id_inventory_item_id_state",
                table: "material_allocations",
                columns: new[] { "tenant_id", "inventory_item_id", "state" });

            migrationBuilder.CreateIndex(
                name: "ix_material_allocations_tenant_id_job_id_state",
                table: "material_allocations",
                columns: new[] { "tenant_id", "job_id", "state" });

            migrationBuilder.CreateIndex(
                name: "ix_material_consumptions_job_id",
                table: "material_consumptions",
                column: "job_id");

            migrationBuilder.CreateIndex(
                name: "ix_material_consumptions_tenant_id_idempotency_key",
                table: "material_consumptions",
                columns: new[] { "tenant_id", "idempotency_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_material_consumptions_tenant_id_inventory_item_id_created_at",
                table: "material_consumptions",
                columns: new[] { "tenant_id", "inventory_item_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_material_consumptions_tenant_id_job_id_created_at",
                table: "material_consumptions",
                columns: new[] { "tenant_id", "job_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_waste_records_tenant_id_idempotency_key",
                table: "waste_records",
                columns: new[] { "tenant_id", "idempotency_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_waste_records_tenant_id_job_id_created_at",
                table: "waste_records",
                columns: new[] { "tenant_id", "job_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_waste_records_tenant_id_reason_created_at",
                table: "waste_records",
                columns: new[] { "tenant_id", "reason", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "material_allocations");

            migrationBuilder.DropTable(
                name: "material_consumptions");

            migrationBuilder.DropTable(
                name: "waste_records");

            migrationBuilder.DropTable(
                name: "assembly_jobs");
        }
    }
}
