using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class ScheduledSalesSummary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CutoffAt",
                table: "SalesReportSubmissions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "GeneratedAt",
                table: "SalesReportSubmissions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastAttemptAt",
                table: "SalesReportSubmissions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ScheduledFor",
                table: "SalesReportSubmissions",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "SalesReportSubmissions",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Manual");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReportSubmissions_ScheduledFor",
                table: "SalesReportSubmissions",
                column: "ScheduledFor",
                unique: true,
                filter: "\"ScheduledFor\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SalesReportSubmissions_ScheduledFor",
                table: "SalesReportSubmissions");

            migrationBuilder.DropColumn(
                name: "CutoffAt",
                table: "SalesReportSubmissions");

            migrationBuilder.DropColumn(
                name: "GeneratedAt",
                table: "SalesReportSubmissions");

            migrationBuilder.DropColumn(
                name: "LastAttemptAt",
                table: "SalesReportSubmissions");

            migrationBuilder.DropColumn(
                name: "ScheduledFor",
                table: "SalesReportSubmissions");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "SalesReportSubmissions");
        }
    }
}
