using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Sessions.Migrations
{
    /// <inheritdoc />
    internal partial class AddLastClaimIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_qr_sessions_device_id_created_at",
                schema: "sessions",
                table: "qr_sessions",
                columns: new[] { "device_id", "created_at" },
                filter: "status = 'Claimed'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_qr_sessions_device_id_created_at",
                schema: "sessions",
                table: "qr_sessions");
        }
    }
}
