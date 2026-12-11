using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ProductVideos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_products_price_positive",
                table: "products");

            migrationBuilder.AddColumn<string>(
                name: "videos",
                table: "products",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_products_active_has_price",
                table: "products",
                sql: "price_cents > 0 OR is_active = false");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_products_active_has_price",
                table: "products");

            migrationBuilder.DropColumn(
                name: "videos",
                table: "products");

            migrationBuilder.AddCheckConstraint(
                name: "ck_products_price_positive",
                table: "products",
                sql: "price_cents > 0");
        }
    }
}
