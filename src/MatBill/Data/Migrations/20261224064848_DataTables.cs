using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatBill.Data.Migrations
{
    /// <inheritdoc />
    public partial class DataTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Scope",
                table: "DeviceLink",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "App");

            migrationBuilder.AddColumn<long>(
                name: "AllowedByUserId",
                table: "ApiClient",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CanReadData",
                table: "ApiClient",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Scope",
                table: "DeviceLink");

            migrationBuilder.DropColumn(
                name: "AllowedByUserId",
                table: "ApiClient");

            migrationBuilder.DropColumn(
                name: "CanReadData",
                table: "ApiClient");
        }
    }
}
