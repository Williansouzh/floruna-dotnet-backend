using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TenantOnboardingGoLiveSubscription : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "dunning_notices_sent",
                table: "tenants",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "go_live_at",
                table: "tenants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "onboarding_completed",
                table: "tenants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "pending_plan",
                table: "tenants",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "plan_activated_at",
                table: "tenants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "profile",
                table: "tenants",
                type: "text",
                nullable: false,
                defaultValue: "{\"personality\":null,\"occasions\":[],\"goal\":null,\"region\":\"\"}");

            migrationBuilder.AddColumn<Guid>(
                name: "referred_by_tenant_id",
                table: "tenants",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "subscription_id",
                table: "tenants",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "supported_locales",
                table: "tenants",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "pt-BR");

            migrationBuilder.CreateIndex(
                name: "ix_tenants_go_live_at",
                table: "tenants",
                column: "go_live_at");

            migrationBuilder.CreateIndex(
                name: "ix_tenants_subscription_id",
                table: "tenants",
                column: "subscription_id",
                filter: "subscription_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_tenants_go_live_at",
                table: "tenants");

            migrationBuilder.DropIndex(
                name: "ix_tenants_subscription_id",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "dunning_notices_sent",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "go_live_at",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "onboarding_completed",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "pending_plan",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "plan_activated_at",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "profile",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "referred_by_tenant_id",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "subscription_id",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "supported_locales",
                table: "tenants");
        }
    }
}
