using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CashBridge.Devices.Migrations
{
    /// <inheritdoc />
    internal partial class AddDispenseCommands : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dispense_commands",
                schema: "devices",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    transaction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_deadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    claim_key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    dispensed_minor_units = table.Column<long>(type: "bigint", nullable: true),
                    amount_currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    amount_minor_units = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dispense_commands", x => x.id);
                    table.ForeignKey(
                        name: "fk_dispense_commands_devices_device_id",
                        column: x => x.device_id,
                        principalSchema: "devices",
                        principalTable: "devices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dispense_results",
                schema: "devices",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    command_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key_id = table.Column<string>(type: "character varying(64)", nullable: false),
                    entry = table.Column<byte[]>(type: "bytea", nullable: false),
                    signature = table.Column<byte[]>(type: "bytea", nullable: false),
                    is_binding = table.Column<bool>(type: "boolean", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    dispensed_currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    dispensed_minor_units = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dispense_results", x => x.id);
                    table.ForeignKey(
                        name: "fk_dispense_results_device_keys_key_id",
                        column: x => x.key_id,
                        principalSchema: "devices",
                        principalTable: "device_keys",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispense_results_dispense_commands_command_id",
                        column: x => x.command_id,
                        principalSchema: "devices",
                        principalTable: "dispense_commands",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_dispense_commands_device_id_claim_deadline",
                schema: "devices",
                table: "dispense_commands",
                columns: new[] { "device_id", "claim_deadline" },
                filter: "status = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "ix_dispense_results_binding",
                schema: "devices",
                table: "dispense_results",
                column: "command_id",
                unique: true,
                filter: "is_binding");

            migrationBuilder.CreateIndex(
                name: "ix_dispense_results_command_id",
                schema: "devices",
                table: "dispense_results",
                column: "command_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispense_results_key_id",
                schema: "devices",
                table: "dispense_results",
                column: "key_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dispense_results",
                schema: "devices");

            migrationBuilder.DropTable(
                name: "dispense_commands",
                schema: "devices");
        }
    }
}
