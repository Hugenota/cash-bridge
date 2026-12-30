using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Participants.Migrations
{
    /// <inheritdoc />
    internal partial class AddSignInAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "sign_in_attempts",
                schema: "participants",
                columns: table => new
                {
                    name_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    address = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    failures = table.Column<int>(type: "integer", nullable: false),
                    failures_end_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    known_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sign_in_attempts", x => new { x.name_hash, x.address });
                });

            migrationBuilder.CreateIndex(
                name: "ix_sign_in_attempts_failures_end_at",
                schema: "participants",
                table: "sign_in_attempts",
                column: "failures_end_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sign_in_attempts",
                schema: "participants");
        }
    }
}
