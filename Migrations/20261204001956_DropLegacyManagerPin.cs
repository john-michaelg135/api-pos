using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api_pos.Migrations
{
    /// <summary>
    /// Ticket #29, final step: drops the readable <c>LegacyPinCode</c> column and makes the hash
    /// required. It refuses to run, and changes nothing, while any manager PIN is still unhashed or
    /// still has a readable copy. In that case deploy the release with <c>HashManagerPins</c> first
    /// and let its startup backfill finish. The error gives counts only, never PIN values.
    /// </summary>
    public partial class DropLegacyManagerPin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    unhashed integer;
                    readable integer;
                BEGIN
                    SELECT count(*) FILTER (WHERE "PinHash" IS NULL OR "PinHash" = ''),
                           count(*) FILTER (WHERE "LegacyPinCode" IS NOT NULL)
                      INTO unhashed, readable
                      FROM "PosUserPins";
                    IF unhashed > 0 OR readable > 0 THEN
                        RAISE EXCEPTION 'DropLegacyManagerPin: % manager PIN(s) without a hash and % still readable. Run the HashManagerPins release until its backfill reports every PIN hashed, then retry.', unhashed, readable;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_PosUserPins_HasCredential",
                table: "PosUserPins");

            migrationBuilder.DropColumn(
                name: "LegacyPinCode",
                table: "PosUserPins");

            migrationBuilder.AlterColumn<string>(
                name: "PinHash",
                table: "PosUserPins",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(256)",
                oldMaxLength: 256,
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restores the HashManagerPins schema. Readable PINs are gone for good and stay that way.
            migrationBuilder.AlterColumn<string>(
                name: "PinHash",
                table: "PosUserPins",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(256)",
                oldMaxLength: 256);

            migrationBuilder.AddColumn<string>(
                name: "LegacyPinCode",
                table: "PosUserPins",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PosUserPins_HasCredential",
                table: "PosUserPins",
                sql: "\"PinHash\" IS NOT NULL OR \"LegacyPinCode\" IS NOT NULL");
        }
    }
}
