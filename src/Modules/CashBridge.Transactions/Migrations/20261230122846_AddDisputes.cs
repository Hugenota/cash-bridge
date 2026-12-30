using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Transactions.Migrations
{
    /// <inheritdoc />
    internal partial class AddDisputes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "decision_id",
                schema: "transactions",
                table: "withdrawals",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "is_result_known",
                schema: "transactions",
                table: "withdrawals",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "retracted_amount_currency",
                schema: "transactions",
                table: "withdrawals",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "retracted_amount_minor_units",
                schema: "transactions",
                table: "withdrawals",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "settled_sequence",
                schema: "transactions",
                table: "withdrawals",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "journal_sequence",
                schema: "transactions",
                table: "transaction_events",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "retracted_currency",
                schema: "transactions",
                table: "transaction_events",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "retracted_minor_units",
                schema: "transactions",
                table: "transaction_events",
                type: "bigint",
                nullable: true);

            // What was unclear before this version needs a person as well, so it is announced now.
            migrationBuilder.Sql("""
                UPDATE transactions.withdrawals w SET reconciliation_reason = CASE (
                    SELECT e.from_status FROM transactions.transaction_events e
                    WHERE e.withdrawal_id = w.id AND e.name = 'provider_rejected'
                    ORDER BY e.sequence DESC LIMIT 1)
                    WHEN 'Capturing' THEN 'CaptureRejected' ELSE 'ReleaseRejected' END
                WHERE reconciliation_reason = 'ProviderRejected';

                UPDATE transactions.withdrawals w SET is_result_known = true
                WHERE dispensed_amount_minor_units IS NOT NULL OR EXISTS (
                    SELECT 1 FROM transactions.transaction_events e WHERE e.withdrawal_id = w.id AND e.name = 'contradictory_result');

                -- A late first result has answered the question about the missing report.
                UPDATE transactions.withdrawals w SET settled_sequence = answer.sequence
                FROM transactions.transaction_events answer
                WHERE answer.withdrawal_id = w.id AND answer.name = 'dispensed' AND EXISTS (
                    SELECT 1 FROM transactions.transaction_events e
                    WHERE e.withdrawal_id = w.id AND e.name = 'report_not_found' AND e.sequence < answer.sequence);

                INSERT INTO transactions.outbox_messages (id, event_name, payload, occurred_at, next_attempt_at, status, attempts)
                SELECT gen_random_uuid(), 'transactions.withdrawal_disputed',
                    jsonb_build_object(
                        'transactionId', e.withdrawal_id,
                        'sequence', e.sequence,
                        'reason', CASE e.name
                            WHEN 'report_not_found' THEN 'ReportMissing'
                            WHEN 'impossible_result' THEN 'ImpossibleResult'
                            WHEN 'provider_rejected' THEN CASE e.from_status WHEN 'Capturing' THEN 'CaptureRejected' ELSE 'ReleaseRejected' END
                            ELSE 'ContradictoryResult' END,
                        'occurredAt', e.occurred_at),
                    now(), now(), 'Pending', 0
                FROM transactions.transaction_events e
                JOIN transactions.withdrawals w ON w.id = e.withdrawal_id
                WHERE e.sequence > w.settled_sequence
                    AND e.name IN ('report_not_found', 'impossible_result', 'provider_rejected', 'contradictory_result');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // An older version does not know these names.
            migrationBuilder.Sql("""
                DELETE FROM transactions.outbox_messages
                WHERE event_name IN ('transactions.withdrawal_disputed', 'transactions.dispute_settled');

                UPDATE transactions.withdrawals SET reconciliation_reason = 'ProviderRejected'
                WHERE reconciliation_reason IN ('CaptureRejected', 'ReleaseRejected');
                """);

            migrationBuilder.DropColumn(
                name: "decision_id",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "is_result_known",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "retracted_amount_currency",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "retracted_amount_minor_units",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "settled_sequence",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "journal_sequence",
                schema: "transactions",
                table: "transaction_events");

            migrationBuilder.DropColumn(
                name: "retracted_currency",
                schema: "transactions",
                table: "transaction_events");

            migrationBuilder.DropColumn(
                name: "retracted_minor_units",
                schema: "transactions",
                table: "transaction_events");
        }
    }
}
