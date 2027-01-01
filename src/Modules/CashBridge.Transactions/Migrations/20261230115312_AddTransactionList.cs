using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Transactions.Migrations
{
    /// <inheritdoc />
    internal partial class AddTransactionList : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_withdrawals_created_at_id",
                schema: "transactions",
                table: "withdrawals",
                columns: new[] { "created_at", "id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_withdrawals_created_at_id",
                schema: "transactions",
                table: "withdrawals");
        }
    }
}
