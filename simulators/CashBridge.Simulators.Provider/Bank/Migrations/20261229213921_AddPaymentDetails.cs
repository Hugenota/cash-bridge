using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Simulators.Provider.Bank.Migrations
{
    /// <inheritdoc />
    internal partial class AddPaymentDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CheckedAt",
                table: "Payments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeclineReason",
                table: "Payments",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CheckedAt",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "DeclineReason",
                table: "Payments");
        }
    }
}
