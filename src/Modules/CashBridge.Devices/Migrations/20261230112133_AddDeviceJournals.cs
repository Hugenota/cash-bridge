using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Devices.Migrations
{
    /// <inheritdoc />
    internal partial class AddDeviceJournals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "retracted_minor_units",
                schema: "devices",
                table: "dispense_results",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "is_closed",
                schema: "devices",
                table: "dispense_commands",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "retracted_minor_units",
                schema: "devices",
                table: "dispense_commands",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "device_journals",
                schema: "devices",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    is_current = table.Column<bool>(type: "boolean", nullable: false),
                    key_id = table.Column<string>(type: "character varying(64)", nullable: false),
                    last_sequence = table.Column<long>(type: "bigint", nullable: false),
                    last_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    broken_from = table.Column<long>(type: "bigint", nullable: true),
                    break_reason = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    broken_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_device_journals", x => x.id);
                    table.ForeignKey(
                        name: "fk_device_journals_device_keys_key_id",
                        column: x => x.key_id,
                        principalSchema: "devices",
                        principalTable: "device_keys",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_device_journals_devices_device_id",
                        column: x => x.device_id,
                        principalSchema: "devices",
                        principalTable: "devices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "journal_entries",
                schema: "devices",
                columns: table => new
                {
                    journal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false),
                    type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    command_id = table.Column<Guid>(type: "uuid", nullable: true),
                    key_id = table.Column<string>(type: "character varying(64)", nullable: false),
                    entry = table.Column<byte[]>(type: "bytea", nullable: false),
                    signature = table.Column<byte[]>(type: "bytea", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_journal_entries", x => new { x.journal_id, x.sequence });
                    table.ForeignKey(
                        name: "fk_journal_entries_device_journals_journal_id",
                        column: x => x.journal_id,
                        principalSchema: "devices",
                        principalTable: "device_journals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_journal_entries_device_keys_key_id",
                        column: x => x.key_id,
                        principalSchema: "devices",
                        principalTable: "device_keys",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_device_journals_current",
                schema: "devices",
                table: "device_journals",
                column: "device_id",
                unique: true,
                filter: "is_current");

            migrationBuilder.CreateIndex(
                name: "ix_device_journals_device_id",
                schema: "devices",
                table: "device_journals",
                column: "device_id");

            migrationBuilder.CreateIndex(
                name: "ix_device_journals_key_id",
                schema: "devices",
                table: "device_journals",
                column: "key_id");

            migrationBuilder.CreateIndex(
                name: "ix_journal_entries_command_id",
                schema: "devices",
                table: "journal_entries",
                column: "command_id");

            migrationBuilder.CreateIndex(
                name: "ix_journal_entries_key_id",
                schema: "devices",
                table: "journal_entries",
                column: "key_id");

            // The entries are proofs as well, see ProtectDispenseResults.
            migrationBuilder.Sql("""
                CREATE FUNCTION devices.refuse_journal_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'journal_entries is append-only';
                END;
                $$;

                CREATE TRIGGER journal_entries_append_only
                BEFORE UPDATE OR DELETE OR TRUNCATE ON devices.journal_entries
                FOR EACH STATEMENT EXECUTE FUNCTION devices.refuse_journal_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "journal_entries",
                schema: "devices");

            migrationBuilder.Sql("DROP FUNCTION devices.refuse_journal_change();");

            migrationBuilder.DropTable(
                name: "device_journals",
                schema: "devices");

            migrationBuilder.DropColumn(
                name: "retracted_minor_units",
                schema: "devices",
                table: "dispense_results");

            migrationBuilder.DropColumn(
                name: "is_closed",
                schema: "devices",
                table: "dispense_commands");

            migrationBuilder.DropColumn(
                name: "retracted_minor_units",
                schema: "devices",
                table: "dispense_commands");
        }
    }
}
