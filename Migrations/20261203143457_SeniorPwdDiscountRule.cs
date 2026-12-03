using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class SeniorPwdDiscountRule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClientRequestId",
                table: "Orders",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SeniorPwdAllowanceUsed",
                table: "Orders",
                type: "numeric(12,2)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SeniorPwdDiscountAmount",
                table: "Orders",
                type: "numeric(12,2)",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SeniorPwdDiscountHundredths",
                table: "Orders",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SeniorPwdDiscountKind",
                table: "Orders",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SeniorPwdIdKey",
                table: "Orders",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SeniorPwdLimitInCentavos",
                table: "Orders",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SeniorPwdLimitPer",
                table: "Orders",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SeniorPwdPeriodStart",
                table: "Orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SeniorPwdReductionReason",
                table: "Orders",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SeniorPwdType",
                table: "Orders",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SeniorPwdDiscount",
                table: "OrderItems",
                type: "numeric(10,2)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SeniorPwdDiscountSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    DiscountKind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    DiscountHundredths = table.Column<long>(type: "bigint", nullable: false),
                    LimitInCentavos = table.Column<long>(type: "bigint", nullable: false),
                    LimitPer = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    ChangedById = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ChangedByName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    ChangedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SeniorPwdDiscountSettings", x => x.Id);
                    table.CheckConstraint("CK_SeniorPwdDiscountSettings_Amount", "\"DiscountHundredths\" > 0 AND \"DiscountHundredths\" <= 100000000 AND (\"DiscountKind\" <> 'percent' OR \"DiscountHundredths\" <= 10000)");
                    table.CheckConstraint("CK_SeniorPwdDiscountSettings_Kind", "\"DiscountKind\" IN ('percent', 'pesos')");
                    table.CheckConstraint("CK_SeniorPwdDiscountSettings_Limit", "\"LimitInCentavos\" > 0 AND \"LimitInCentavos\" <= 100000000 AND (\"DiscountKind\" <> 'pesos' OR \"DiscountHundredths\" <= \"LimitInCentavos\")");
                    table.CheckConstraint("CK_SeniorPwdDiscountSettings_Per", "\"LimitPer\" IN ('day', 'week', 'month')");
                    table.CheckConstraint("CK_SeniorPwdDiscountSettings_Singleton", "\"Id\" = 1");
                });

            migrationBuilder.InsertData(
                table: "SeniorPwdDiscountSettings",
                columns: new[] { "Id", "ChangedAt", "ChangedById", "ChangedByName", "DiscountHundredths", "DiscountKind", "LimitInCentavos", "LimitPer" },
                values: new object[] { 1, null, null, null, 500L, "percent", 12500L, "week" });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_ClientRequestId",
                table: "Orders",
                column: "ClientRequestId",
                unique: true,
                filter: "\"ClientRequestId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Orders_SeniorPwdIdKey_CreatedAt",
                table: "Orders",
                columns: new[] { "SeniorPwdIdKey", "CreatedAt" },
                filter: "\"SeniorPwdIdKey\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SeniorPwdDiscountSettings");

            migrationBuilder.DropIndex(
                name: "IX_Orders_ClientRequestId",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_SeniorPwdIdKey_CreatedAt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ClientRequestId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdAllowanceUsed",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdDiscountAmount",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdDiscountHundredths",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdDiscountKind",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdIdKey",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdLimitInCentavos",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdLimitPer",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdPeriodStart",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdReductionReason",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdType",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SeniorPwdDiscount",
                table: "OrderItems");
        }
    }
}
