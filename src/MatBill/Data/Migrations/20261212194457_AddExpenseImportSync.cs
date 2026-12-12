using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatBill.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddExpenseImportSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "ImportGoneDate",
                table: "Expense",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ImportVersion",
                table: "Expense",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ImportGoneDate",
                table: "Expense");

            migrationBuilder.DropColumn(
                name: "ImportVersion",
                table: "Expense");
        }
    }
}
