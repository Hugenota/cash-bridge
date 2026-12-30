using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Transactions.Migrations
{
    /// <inheritdoc />
    internal partial class AddDeadlines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_withdrawals_device_id",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "deadline_at",
                schema: "transactions",
                table: "withdrawals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reconciliation_reason",
                schema: "transactions",
                table: "withdrawals",
                type: "text",
                nullable: true);

            // Withdrawals that are running during the update get a deadline too. Otherwise they would never end.
            migrationBuilder.Sql("""
                UPDATE transactions.withdrawals SET deadline_at = CASE status
                    WHEN 'AwaitingAuthorization' THEN expires_at
                    WHEN 'Authorized' THEN coalesce(claim_deadline, now())
                    ELSE now() + interval '90 seconds' END
                WHERE status IN ('AwaitingAuthorization', 'Authorized', 'Dispensing');

                UPDATE transactions.withdrawals w SET reconciliation_reason = CASE (
                    SELECT e.name FROM transactions.transaction_events e
                    WHERE e.withdrawal_id = w.id AND e.to_status = 'ReconciliationRequired' AND e.from_status <> e.to_status
                    ORDER BY e.sequence DESC LIMIT 1)
                    WHEN 'provider_rejected' THEN 'ProviderRejected'
                    WHEN 'impossible_result' THEN 'ImpossibleResult'
                    ELSE 'ContradictoryResult' END
                WHERE status = 'ReconciliationRequired';
                """);

            migrationBuilder.CreateIndex(
                name: "ix_withdrawals_deadline_at",
                schema: "transactions",
                table: "withdrawals",
                column: "deadline_at",
                filter: "deadline_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_withdrawals_device_id",
                schema: "transactions",
                table: "withdrawals",
                column: "device_id",
                filter: "status IN ('AwaitingAuthorization', 'Authorized', 'Dispensing', 'DispenseUnknown')");

            migrationBuilder.CreateIndex(
                name: "ix_withdrawals_hold",
                schema: "transactions",
                table: "withdrawals",
                columns: new[] { "provider_id", "hold_reference" },
                unique: true,
                filter: "hold_reference IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_withdrawals_deadline_at",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropIndex(
                name: "ix_withdrawals_device_id",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropIndex(
                name: "ix_withdrawals_hold",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "deadline_at",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "reconciliation_reason",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.CreateIndex(
                name: "ix_withdrawals_device_id",
                schema: "transactions",
                table: "withdrawals",
                column: "device_id",
                filter: "status IN ('AwaitingAuthorization', 'Authorized', 'Dispensing')");
        }
    }
}
