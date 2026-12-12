using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReguasDeRelacionamento : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "delivered_at",
                table: "orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "link_token_hash",
                table: "orders",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "recovery_email_sent_at",
                table: "orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "review_invite_sent_at",
                table: "orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "expiry_warned_at",
                table: "loyalty_entries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "win_back_sent_at",
                table: "loyalty_accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "reminded_for",
                table: "customer_reminders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "auto_generated",
                table: "coupons",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "rule_type",
                table: "coupons",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "manual");

            migrationBuilder.CreateIndex(
                name: "ix_orders_delivered_at",
                table: "orders",
                column: "delivered_at",
                filter: "review_invite_sent_at IS NULL AND status = 'Entregue'");

            migrationBuilder.CreateIndex(
                name: "ix_orders_pending_recovery",
                table: "orders",
                column: "created_at",
                filter: "recovery_email_sent_at IS NULL AND status = 'Pendente'");

            migrationBuilder.CreateIndex(
                name: "ix_coupons_tenant_id_target_email_rule_type",
                table: "coupons",
                columns: new[] { "tenant_id", "target_email", "rule_type" },
                filter: "auto_generated");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_orders_delivered_at",
                table: "orders");

            migrationBuilder.DropIndex(
                name: "ix_orders_pending_recovery",
                table: "orders");

            migrationBuilder.DropIndex(
                name: "ix_coupons_tenant_id_target_email_rule_type",
                table: "coupons");

            migrationBuilder.DropColumn(
                name: "delivered_at",
                table: "orders");

            migrationBuilder.DropColumn(
                name: "link_token_hash",
                table: "orders");

            migrationBuilder.DropColumn(
                name: "recovery_email_sent_at",
                table: "orders");

            migrationBuilder.DropColumn(
                name: "review_invite_sent_at",
                table: "orders");

            migrationBuilder.DropColumn(
                name: "expiry_warned_at",
                table: "loyalty_entries");

            migrationBuilder.DropColumn(
                name: "win_back_sent_at",
                table: "loyalty_accounts");

            migrationBuilder.DropColumn(
                name: "reminded_for",
                table: "customer_reminders");

            migrationBuilder.DropColumn(
                name: "auto_generated",
                table: "coupons");

            migrationBuilder.DropColumn(
                name: "rule_type",
                table: "coupons");
        }
    }
}
