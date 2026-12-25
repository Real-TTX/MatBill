using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatBill.Data.Migrations
{
    /// <inheritdoc />
    public partial class BankImportDoubts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "BatchTotal",
                table: "BankTransaction",
                type: "numeric(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MaybeTwice",
                table: "BankTransaction",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BatchTotal",
                table: "BankTransaction");

            migrationBuilder.DropColumn(
                name: "MaybeTwice",
                table: "BankTransaction");
        }
    }
}
