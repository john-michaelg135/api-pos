using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class AllowMultipleEmployeesPerLocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowMultipleEmployees",
                table: "Locations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Bazaars start with the option on. Other branches keep every assignment they have: roles live in
            // the Enterprise Portal, so a branch with more than one employee is started with the option on
            // rather than guessing which roster is within the one-per-role limit. A general manager can turn
            // it off afterwards; that is refused while two employees share a role (issue #72).
            migrationBuilder.Sql("""
                UPDATE public."Locations" l
                SET "AllowMultipleEmployees" = TRUE
                WHERE LOWER(TRIM(l."LocationType")) = 'bazaar'
                   OR (SELECT COUNT(*) FROM public."PosUserLocations" ul WHERE ul."LocationId" = l."LocationId") > 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowMultipleEmployees",
                table: "Locations");
        }
    }
}
