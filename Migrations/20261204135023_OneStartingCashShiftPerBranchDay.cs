using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class OneStartingCashShiftPerBranchDay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Issue #42: a branch shares one drawer a day, whoever is signed in. The old unique key also
            // held the staff id and name, so a second login could open a second float for the same drawer.
            // Two shifts for one branch and day are a Money Audit discrepancy that a person must settle
            // (see MONEY-AUDIT-SHARED-SHIFT.md), so stop here and name them rather than merge or drop a
            // counted drawer silently.
            migrationBuilder.Sql("""
                DO $$
                DECLARE duplicates text;
                BEGIN
                    SELECT string_agg(format('branch %s on %s: entries %s', "LocationId", "BusinessDate", ids), '; ')
                    INTO duplicates
                    FROM (
                        SELECT "LocationId", "BusinessDate", string_agg("Id"::text, ', ' ORDER BY "Id") AS ids
                        FROM public."StartingCashEntries"
                        GROUP BY "LocationId", "BusinessDate"
                        HAVING COUNT(*) > 1
                    ) d;
                    IF duplicates IS NOT NULL THEN
                        RAISE EXCEPTION 'More than one starting-cash shift for the same branch and business day (%). Review them as described in MONEY-AUDIT-SHARED-SHIFT.md before migrating.', duplicates;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropIndex(
                name: "IX_StartingCashEntries_AuthUserId_CashierName_LocationId_Busin~",
                table: "StartingCashEntries");

            migrationBuilder.DropIndex(
                name: "IX_StartingCashEntries_LocationId",
                table: "StartingCashEntries");

            migrationBuilder.CreateIndex(
                name: "IX_StartingCashEntries_LocationId_BusinessDate",
                table: "StartingCashEntries",
                columns: new[] { "LocationId", "BusinessDate" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StartingCashEntries_LocationId_BusinessDate",
                table: "StartingCashEntries");

            migrationBuilder.CreateIndex(
                name: "IX_StartingCashEntries_AuthUserId_CashierName_LocationId_Busin~",
                table: "StartingCashEntries",
                columns: new[] { "AuthUserId", "CashierName", "LocationId", "BusinessDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StartingCashEntries_LocationId",
                table: "StartingCashEntries",
                column: "LocationId");
        }
    }
}
