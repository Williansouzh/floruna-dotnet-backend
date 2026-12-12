using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FiscalDoProduto : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "fiscal_cest",
                table: "products",
                type: "character varying(7)",
                maxLength: 7,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "fiscal_cfop",
                table: "products",
                type: "character varying(4)",
                maxLength: 4,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "fiscal_csosn",
                table: "products",
                type: "character varying(3)",
                maxLength: 3,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "fiscal_cst",
                table: "products",
                type: "character varying(3)",
                maxLength: 3,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "fiscal_ncm",
                table: "products",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "fiscal_origem",
                table: "products",
                type: "character varying(1)",
                maxLength: 1,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "fiscal_unidade",
                table: "products",
                type: "character varying(6)",
                maxLength: 6,
                nullable: false,
                defaultValue: "UN");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "fiscal_cest",
                table: "products");

            migrationBuilder.DropColumn(
                name: "fiscal_cfop",
                table: "products");

            migrationBuilder.DropColumn(
                name: "fiscal_csosn",
                table: "products");

            migrationBuilder.DropColumn(
                name: "fiscal_cst",
                table: "products");

            migrationBuilder.DropColumn(
                name: "fiscal_ncm",
                table: "products");

            migrationBuilder.DropColumn(
                name: "fiscal_origem",
                table: "products");

            migrationBuilder.DropColumn(
                name: "fiscal_unidade",
                table: "products");
        }
    }
}
