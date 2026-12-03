using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api_pos.Migrations
{
    /// <summary>
    /// Ticket #29: manager PINs move to salted hashes.
    ///
    /// The readable column is renamed rather than dropped, so every existing PIN (leading zeros
    /// included) stays attached to its row and AuthUserId until the startup backfill
    /// (<c>ManagerPinBackfill</c>) hashes it and clears it. Renaming also locks out older app
    /// instances: they still read and write "PinCode", which no longer exists, so they cannot store
    /// a readable PIN after this runs. The legacy column is dropped by a later migration, once the
    /// backfill reports every PIN hashed. No PIN values appear in this migration or its output.
    /// </summary>
    public partial class HashManagerPins : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "PinCode",
                table: "PosUserPins",
                newName: "LegacyPinCode");

            migrationBuilder.AlterColumn<string>(
                name: "LegacyPinCode",
                table: "PosUserPins",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(20)",
                oldMaxLength: 20);

            migrationBuilder.AddColumn<string>(
                name: "PinHash",
                table: "PosUserPins",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PosUserPins_HasCredential",
                table: "PosUserPins",
                sql: "\"PinHash\" IS NOT NULL OR \"LegacyPinCode\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PosUserPins_HasCredential",
                table: "PosUserPins");

            // A hash cannot be turned back into a PIN. Rows that only have a hash are removed;
            // the older app issues those managers a new PIN on their next reveal.
            migrationBuilder.Sql("DELETE FROM \"PosUserPins\" WHERE \"LegacyPinCode\" IS NULL;");

            migrationBuilder.DropColumn(
                name: "PinHash",
                table: "PosUserPins");

            migrationBuilder.AlterColumn<string>(
                name: "LegacyPinCode",
                table: "PosUserPins",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(20)",
                oldMaxLength: 20,
                oldNullable: true);

            migrationBuilder.RenameColumn(
                name: "LegacyPinCode",
                table: "PosUserPins",
                newName: "PinCode");
        }
    }
}
