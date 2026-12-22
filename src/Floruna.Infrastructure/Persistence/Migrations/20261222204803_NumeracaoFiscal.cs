using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Floruna.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NumeracaoFiscal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "nfce_next_number",
                table: "fiscal_profiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "nfce_series",
                table: "fiscal_profiles",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "nfe_next_number",
                table: "fiscal_profiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "nfe_series",
                table: "fiscal_profiles",
                type: "integer",
                nullable: false,
                defaultValue: 1);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "nfce_next_number",
                table: "fiscal_profiles");

            migrationBuilder.DropColumn(
                name: "nfce_series",
                table: "fiscal_profiles");

            migrationBuilder.DropColumn(
                name: "nfe_next_number",
                table: "fiscal_profiles");

            migrationBuilder.DropColumn(
                name: "nfe_series",
                table: "fiscal_profiles");
        }
    }
}
