using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FidelidadeCompleta : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "points_awarded",
                table: "reviews",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "abandoned_cart_percent",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "abandoned_cart_valid_days",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 3);

            migrationBuilder.AddColumn<string>(
                name: "cashback_by_category",
                table: "loyalty_programs",
                type: "jsonb",
                nullable: true,
                defaultValue: "[]");

            migrationBuilder.AddColumn<int>(
                name: "occasion_percent",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "occasion_reminder_days",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 7);

            migrationBuilder.AddColumn<int>(
                name: "occasion_valid_days",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 14);

            migrationBuilder.AddColumn<int>(
                name: "point_cents_value",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "points_expiry_days",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 365);

            migrationBuilder.AddColumn<long>(
                name: "points_min_redemption",
                table: "loyalty_programs",
                type: "bigint",
                nullable: false,
                defaultValue: 500L);

            migrationBuilder.AddColumn<int>(
                name: "points_per_brl",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "referral_invitee_percent",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 10);

            migrationBuilder.AddColumn<int>(
                name: "referral_points",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 300);

            migrationBuilder.AddColumn<bool>(
                name: "require_opt_in",
                table: "loyalty_programs",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "review_long_text_min_length",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 100);

            migrationBuilder.AddColumn<int>(
                name: "review_rating_only_points",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "review_with_long_text_points",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 100);

            migrationBuilder.AddColumn<int>(
                name: "review_with_photo_and_long_text_points",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 200);

            migrationBuilder.AddColumn<int>(
                name: "review_with_photo_points",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 150);

            migrationBuilder.AddColumn<int>(
                name: "review_with_text_points",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 50);

            migrationBuilder.AddColumn<int>(
                name: "win_back_after_days",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 60);

            migrationBuilder.AddColumn<int>(
                name: "win_back_percent",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "win_back_valid_days",
                table: "loyalty_programs",
                type: "integer",
                nullable: false,
                defaultValue: 15);

            migrationBuilder.AddColumn<string>(
                name: "currency",
                table: "loyalty_entries",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Cashback");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_activity_at",
                table: "loyalty_accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "name",
                table: "loyalty_accounts",
                type: "character varying(120)",
                maxLength: 120,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<long>(
                name: "points_balance",
                table: "loyalty_accounts",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateIndex(
                name: "ix_loyalty_accounts_tenant_id_last_activity_at",
                table: "loyalty_accounts",
                columns: new[] { "tenant_id", "last_activity_at" },
                filter: "opt_in_at IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_loyalty_accounts_points",
                table: "loyalty_accounts",
                sql: "points_balance >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_loyalty_accounts_tenant_id_last_activity_at",
                table: "loyalty_accounts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_loyalty_accounts_points",
                table: "loyalty_accounts");

            migrationBuilder.DropColumn(
                name: "points_awarded",
                table: "reviews");

            migrationBuilder.DropColumn(
                name: "abandoned_cart_percent",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "abandoned_cart_valid_days",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "cashback_by_category",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "occasion_percent",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "occasion_reminder_days",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "occasion_valid_days",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "point_cents_value",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "points_expiry_days",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "points_min_redemption",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "points_per_brl",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "referral_invitee_percent",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "referral_points",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "require_opt_in",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "review_long_text_min_length",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "review_rating_only_points",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "review_with_long_text_points",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "review_with_photo_and_long_text_points",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "review_with_photo_points",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "review_with_text_points",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "win_back_after_days",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "win_back_percent",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "win_back_valid_days",
                table: "loyalty_programs");

            migrationBuilder.DropColumn(
                name: "currency",
                table: "loyalty_entries");

            migrationBuilder.DropColumn(
                name: "last_activity_at",
                table: "loyalty_accounts");

            migrationBuilder.DropColumn(
                name: "name",
                table: "loyalty_accounts");

            migrationBuilder.DropColumn(
                name: "points_balance",
                table: "loyalty_accounts");
        }
    }
}
