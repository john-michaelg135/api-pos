using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class ManageSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ManageAccessGrants",
                columns: table => new
                {
                    PortalUserId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    StaffName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Subtabs = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    GrantedById = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    GrantedByName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManageAccessGrants", x => x.PortalUserId);
                });

            migrationBuilder.CreateTable(
                name: "PosSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    InstitutionalMinWeightKg = table.Column<int>(type: "integer", nullable: true),
                    LowStockThreshold = table.Column<int>(type: "integer", nullable: true),
                    ReportDays = table.Column<int>(type: "integer", nullable: false, defaultValue: 127),
                    ReportScheduleEvaluatedThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    ChangedById = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ChangedByName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    ChangedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PosSettings", x => x.Id);
                    table.CheckConstraint("CK_PosSettings_InstitutionalMin", "\"InstitutionalMinWeightKg\" IS NULL OR (\"InstitutionalMinWeightKg\" >= 1 AND \"InstitutionalMinWeightKg\" <= 10000)");
                    table.CheckConstraint("CK_PosSettings_LowStock", "\"LowStockThreshold\" IS NULL OR (\"LowStockThreshold\" >= 0 AND \"LowStockThreshold\" <= 100000)");
                    table.CheckConstraint("CK_PosSettings_ReportDays", "\"ReportDays\" >= 0 AND \"ReportDays\" <= 127");
                    table.CheckConstraint("CK_PosSettings_Singleton", "\"Id\" = 1");
                });

            migrationBuilder.CreateTable(
                name: "ReportScheduleChanges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ActorId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ActorName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    ActorRole = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    ChangedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PreviousDays = table.Column<int>(type: "integer", nullable: false),
                    NewDays = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportScheduleChanges", x => x.Id);
                });

            migrationBuilder.InsertData(
                table: "PosSettings",
                columns: new[] { "Id", "ChangedAt", "ChangedById", "ChangedByName", "InstitutionalMinWeightKg", "LowStockThreshold", "ReportDays", "ReportScheduleEvaluatedThrough" },
                values: new object[] { 1, null, null, null, null, null, 127, null });

            migrationBuilder.CreateIndex(
                name: "IX_ReportScheduleChanges_ChangedAt",
                table: "ReportScheduleChanges",
                column: "ChangedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ManageAccessGrants");

            migrationBuilder.DropTable(
                name: "PosSettings");

            migrationBuilder.DropTable(
                name: "ReportScheduleChanges");
        }
    }
}
