using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Transactions.Migrations
{
    /// <inheritdoc />
    internal partial class AddWithdrawalLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "command_id",
                schema: "transactions",
                table: "withdrawals",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "dispensed_amount_currency",
                schema: "transactions",
                table: "withdrawals",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "dispensed_amount_minor_units",
                schema: "transactions",
                table: "withdrawals",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "history_length",
                schema: "transactions",
                table: "withdrawals",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "hold_reference",
                schema: "transactions",
                table: "withdrawals",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_provider_attempt_at",
                schema: "transactions",
                table: "withdrawals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "provider_attempts",
                schema: "transactions",
                table: "withdrawals",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "provider_operation_id",
                schema: "transactions",
                table: "withdrawals",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                schema: "transactions",
                table: "withdrawals",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            migrationBuilder.CreateTable(
                name: "transaction_events",
                schema: "transactions",
                columns: table => new
                {
                    withdrawal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    from_status = table.Column<string>(type: "text", nullable: false),
                    to_status = table.Column<string>(type: "text", nullable: false),
                    actor = table.Column<string>(type: "text", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: true),
                    amount_currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                    amount_minor_units = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_transaction_events", x => new { x.withdrawal_id, x.sequence });
                    table.ForeignKey(
                        name: "fk_transaction_events_withdrawals_withdrawal_id",
                        column: x => x.withdrawal_id,
                        principalSchema: "transactions",
                        principalTable: "withdrawals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_withdrawals_next_provider_attempt_at",
                schema: "transactions",
                table: "withdrawals",
                column: "next_provider_attempt_at",
                filter: "next_provider_attempt_at IS NOT NULL");

            // History is evidence, so even the application itself cannot change it.
            migrationBuilder.Sql("""
                CREATE FUNCTION transactions.refuse_history_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'transaction_events is append-only';
                END;
                $$;

                CREATE TRIGGER transaction_events_append_only
                BEFORE UPDATE OR DELETE OR TRUNCATE ON transactions.transaction_events
                FOR EACH STATEMENT EXECUTE FUNCTION transactions.refuse_history_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "transaction_events",
                schema: "transactions");

            migrationBuilder.Sql("DROP FUNCTION transactions.refuse_history_change();");

            migrationBuilder.DropIndex(
                name: "ix_withdrawals_next_provider_attempt_at",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "command_id",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "dispensed_amount_currency",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "dispensed_amount_minor_units",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "history_length",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "hold_reference",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "next_provider_attempt_at",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "provider_attempts",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "provider_operation_id",
                schema: "transactions",
                table: "withdrawals");

            migrationBuilder.DropColumn(
                name: "xmin",
                schema: "transactions",
                table: "withdrawals");
        }
    }
}
