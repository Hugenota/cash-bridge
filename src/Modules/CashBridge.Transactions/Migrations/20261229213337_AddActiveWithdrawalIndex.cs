using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Transactions.Migrations
{
    /// <inheritdoc />
    internal partial class AddActiveWithdrawalIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_withdrawals_device_id",
                schema: "transactions",
                table: "withdrawals",
                column: "device_id",
                filter: "status IN ('AwaitingAuthorization', 'Authorized', 'Dispensing')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_withdrawals_device_id",
                schema: "transactions",
                table: "withdrawals");
        }
    }
}
