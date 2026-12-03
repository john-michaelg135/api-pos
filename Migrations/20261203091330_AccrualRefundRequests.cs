using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class AccrualRefundRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DecidedAt",
                table: "RefundRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "RefundAmount",
                table: "RefundRequests",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateIndex(
                name: "IX_RefundRequests_CreatedAt",
                table: "RefundRequests",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_RefundRequests_DecidedAt",
                table: "RefundRequests",
                column: "DecidedAt");

            // Existing requests: the amount owed is the unit price paid for that line × quantity
            // (the figure reports used to work out on the fly).
            migrationBuilder.Sql("""
                UPDATE "RefundRequests" r
                SET "RefundAmount" = ROUND(r."QuantityToReturn" * COALESCE((
                    SELECT i."UnitPrice"
                    FROM "OrderItems" i
                    WHERE i."OrderId" = r."OrderId" AND i."VariationId" = r."VariationId"
                    ORDER BY i."ItemId"
                    LIMIT 1), 0), 2);
                """);

            // Decided requests: approvals at their approval time. Rejections made from the order
            // screen never set ApprovedAt, so their last update is when they were rejected.
            migrationBuilder.Sql("""
                UPDATE "RefundRequests"
                SET "DecidedAt" = COALESCE("ApprovedAt", "UpdatedAt")
                WHERE "Status" IN ('Approved', 'Rejected') AND "DecidedAt" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RefundRequests_CreatedAt",
                table: "RefundRequests");

            migrationBuilder.DropIndex(
                name: "IX_RefundRequests_DecidedAt",
                table: "RefundRequests");

            migrationBuilder.DropColumn(
                name: "DecidedAt",
                table: "RefundRequests");

            migrationBuilder.DropColumn(
                name: "RefundAmount",
                table: "RefundRequests");
        }
    }
}
