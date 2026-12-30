using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Reconciliation.Migrations
{
    /// <inheritdoc />
    internal partial class CreateReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "reconciliation");

            migrationBuilder.CreateTable(
                name: "cases",
                schema: "reconciliation",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    transaction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    opened_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decision_id = table.Column<Guid>(type: "uuid", nullable: true),
                    journal_sequence = table.Column<long>(type: "bigint", nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false),
                    transaction_sequence = table.Column<int>(type: "integer", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                    amount_currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    amount_minor_units = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cases", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "idempotency_keys",
                schema: "reconciliation",
                columns: table => new
                {
                    client_id = table.Column<string>(type: "text", nullable: false),
                    key_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    request_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    status_code = table.Column<int>(type: "integer", nullable: false),
                    content_type = table.Column<string>(type: "text", nullable: true),
                    response_body = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_idempotency_keys", x => new { x.client_id, x.key_hash });
                });

            migrationBuilder.CreateTable(
                name: "inbox_messages",
                schema: "reconciliation",
                columns: table => new
                {
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    handler = table.Column<string>(type: "text", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inbox_messages", x => new { x.event_id, x.handler });
                });

            migrationBuilder.CreateTable(
                name: "outbox_messages",
                schema: "reconciliation",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_name = table.Column<string>(type: "text", nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_outbox_messages", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "case_evidence",
                schema: "reconciliation",
                columns: table => new
                {
                    case_id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    transaction_sequence = table.Column<int>(type: "integer", nullable: true),
                    detail = table.Column<string>(type: "text", nullable: true),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_case_evidence", x => new { x.case_id, x.number });
                    table.ForeignKey(
                        name: "fk_case_evidence_cases_case_id",
                        column: x => x.case_id,
                        principalSchema: "reconciliation",
                        principalTable: "cases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "proposals",
                schema: "reconciliation",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    case_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    justification = table.Column<string>(type: "text", nullable: false),
                    transaction_version = table.Column<int>(type: "integer", nullable: false),
                    author_id = table.Column<string>(type: "text", nullable: false),
                    author_name = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    ended_by_id = table.Column<string>(type: "text", nullable: true),
                    ended_by_name = table.Column<string>(type: "text", nullable: true),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    end_reason = table.Column<string>(type: "text", nullable: true),
                    dispensed_currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                    dispensed_minor_units = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_proposals", x => x.id);
                    table.CheckConstraint("ck_proposals_four_eyes", "status <> 'Approved' OR (ended_by_id IS NOT NULL AND ended_by_id <> author_id)");
                    table.ForeignKey(
                        name: "fk_proposals_cases_case_id",
                        column: x => x.case_id,
                        principalSchema: "reconciliation",
                        principalTable: "cases",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_cases_device_id",
                schema: "reconciliation",
                table: "cases",
                column: "device_id",
                filter: "status <> 'Closed'");

            migrationBuilder.CreateIndex(
                name: "ix_cases_status_opened_at",
                schema: "reconciliation",
                table: "cases",
                columns: new[] { "status", "opened_at" });

            migrationBuilder.CreateIndex(
                name: "ix_cases_transaction_id",
                schema: "reconciliation",
                table: "cases",
                column: "transaction_id",
                unique: true,
                filter: "status <> 'Closed'");

            migrationBuilder.CreateIndex(
                name: "ix_idempotency_keys_created_at",
                schema: "reconciliation",
                table: "idempotency_keys",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_next_attempt_at",
                schema: "reconciliation",
                table: "outbox_messages",
                column: "next_attempt_at",
                filter: "status = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "ix_proposals_case_id",
                schema: "reconciliation",
                table: "proposals",
                column: "case_id");

            migrationBuilder.Sql("""
                CREATE FUNCTION reconciliation.refuse_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% is append-only', TG_TABLE_NAME;
                END;
                $$;

                CREATE TRIGGER case_evidence_append_only
                BEFORE UPDATE OR DELETE OR TRUNCATE ON reconciliation.case_evidence
                FOR EACH STATEMENT EXECUTE FUNCTION reconciliation.refuse_change();

                CREATE TRIGGER proposals_never_deleted
                BEFORE DELETE OR TRUNCATE ON reconciliation.proposals
                FOR EACH STATEMENT EXECUTE FUNCTION reconciliation.refuse_change();

                -- Only the end of a proposal may be written, and an approval may only become outdated.
                CREATE FUNCTION reconciliation.protect_proposal() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF (NEW.id, NEW.case_id, NEW.kind, NEW.dispensed_minor_units, NEW.dispensed_currency, NEW.justification,
                            NEW.transaction_version, NEW.author_id, NEW.author_name, NEW.created_at)
                        IS DISTINCT FROM (OLD.id, OLD.case_id, OLD.kind, OLD.dispensed_minor_units, OLD.dispensed_currency,
                            OLD.justification, OLD.transaction_version, OLD.author_id, OLD.author_name, OLD.created_at)
                        OR NOT (OLD.status = 'Waiting' OR (OLD.status = 'Approved' AND NEW.status = 'Outdated'
                            AND (NEW.ended_by_id, NEW.ended_by_name, NEW.ended_at) IS NOT DISTINCT FROM (OLD.ended_by_id, OLD.ended_by_name, OLD.ended_at)))
                    THEN
                        RAISE EXCEPTION 'proposals is append-only';
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER proposals_protected
                BEFORE UPDATE ON reconciliation.proposals
                FOR EACH ROW EXECUTE FUNCTION reconciliation.protect_proposal();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "case_evidence",
                schema: "reconciliation");

            migrationBuilder.DropTable(
                name: "idempotency_keys",
                schema: "reconciliation");

            migrationBuilder.DropTable(
                name: "inbox_messages",
                schema: "reconciliation");

            migrationBuilder.DropTable(
                name: "outbox_messages",
                schema: "reconciliation");

            migrationBuilder.DropTable(
                name: "proposals",
                schema: "reconciliation");

            migrationBuilder.DropTable(
                name: "cases",
                schema: "reconciliation");

            migrationBuilder.Sql("DROP FUNCTION reconciliation.refuse_change(); DROP FUNCTION reconciliation.protect_proposal();");
        }
    }
}
