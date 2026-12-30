using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CashBridge.Devices.Migrations
{
    /// <inheritdoc />
    internal partial class ProtectDispenseResults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The signed results are proofs, so nobody may change them, not even with a query.
            migrationBuilder.Sql("""
                CREATE FUNCTION devices.refuse_result_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'dispense_results is append-only';
                END;
                $$;

                CREATE TRIGGER dispense_results_append_only
                BEFORE UPDATE OR DELETE OR TRUNCATE ON devices.dispense_results
                FOR EACH STATEMENT EXECUTE FUNCTION devices.refuse_result_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER dispense_results_append_only ON devices.dispense_results;
                DROP FUNCTION devices.refuse_result_change();
                """);
        }
    }
}
