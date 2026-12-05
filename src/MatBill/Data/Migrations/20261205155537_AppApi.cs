using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatBill.Data.Migrations
{
    /// <inheritdoc />
    public partial class AppApi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AppId",
                table: "RecurringInvoice",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.AddColumn<Guid>(
                name: "AppId",
                table: "Quote",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.AddColumn<Guid>(
                name: "AppId",
                table: "Product",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.AddColumn<Guid>(
                name: "AppId",
                table: "Invoice",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.AddColumn<Guid>(
                name: "AppId",
                table: "Expense",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.AddColumn<Guid>(
                name: "AppId",
                table: "DeletedDocument",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AppId",
                table: "Customer",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.AddColumn<bool>(
                name: "CanUseApp",
                table: "ApiClient",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_RecurringInvoice_AppId",
                table: "RecurringInvoice",
                column: "AppId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RecurringInvoice_UpdateDate",
                table: "RecurringInvoice",
                column: "UpdateDate");

            migrationBuilder.CreateIndex(
                name: "IX_Quote_AppId",
                table: "Quote",
                column: "AppId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Quote_UpdateDate",
                table: "Quote",
                column: "UpdateDate");

            migrationBuilder.CreateIndex(
                name: "IX_Product_AppId",
                table: "Product",
                column: "AppId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Product_UpdateDate",
                table: "Product",
                column: "UpdateDate");

            migrationBuilder.CreateIndex(
                name: "IX_Invoice_AppId",
                table: "Invoice",
                column: "AppId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Invoice_UpdateDate",
                table: "Invoice",
                column: "UpdateDate");

            migrationBuilder.CreateIndex(
                name: "IX_Expense_AppId",
                table: "Expense",
                column: "AppId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Expense_UpdateDate",
                table: "Expense",
                column: "UpdateDate");

            migrationBuilder.CreateIndex(
                name: "IX_Customer_AppId",
                table: "Customer",
                column: "AppId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Customer_UpdateDate",
                table: "Customer",
                column: "UpdateDate");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RecurringInvoice_AppId",
                table: "RecurringInvoice");

            migrationBuilder.DropIndex(
                name: "IX_RecurringInvoice_UpdateDate",
                table: "RecurringInvoice");

            migrationBuilder.DropIndex(
                name: "IX_Quote_AppId",
                table: "Quote");

            migrationBuilder.DropIndex(
                name: "IX_Quote_UpdateDate",
                table: "Quote");

            migrationBuilder.DropIndex(
                name: "IX_Product_AppId",
                table: "Product");

            migrationBuilder.DropIndex(
                name: "IX_Product_UpdateDate",
                table: "Product");

            migrationBuilder.DropIndex(
                name: "IX_Invoice_AppId",
                table: "Invoice");

            migrationBuilder.DropIndex(
                name: "IX_Invoice_UpdateDate",
                table: "Invoice");

            migrationBuilder.DropIndex(
                name: "IX_Expense_AppId",
                table: "Expense");

            migrationBuilder.DropIndex(
                name: "IX_Expense_UpdateDate",
                table: "Expense");

            migrationBuilder.DropIndex(
                name: "IX_Customer_AppId",
                table: "Customer");

            migrationBuilder.DropIndex(
                name: "IX_Customer_UpdateDate",
                table: "Customer");

            migrationBuilder.DropColumn(
                name: "AppId",
                table: "RecurringInvoice");

            migrationBuilder.DropColumn(
                name: "AppId",
                table: "Quote");

            migrationBuilder.DropColumn(
                name: "AppId",
                table: "Product");

            migrationBuilder.DropColumn(
                name: "AppId",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "AppId",
                table: "Expense");

            migrationBuilder.DropColumn(
                name: "AppId",
                table: "DeletedDocument");

            migrationBuilder.DropColumn(
                name: "AppId",
                table: "Customer");

            migrationBuilder.DropColumn(
                name: "CanUseApp",
                table: "ApiClient");
        }
    }
}
