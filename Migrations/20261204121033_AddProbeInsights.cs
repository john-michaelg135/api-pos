using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class AddProbeInsights : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProbeInsightDismissals",
                columns: table => new
                {
                    StaffId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    InsightKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    StaffName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Numbers = table.Column<string>(type: "jsonb", nullable: false),
                    DismissedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProbeInsightDismissals", x => new { x.StaffId, x.InsightKey });
                });

            migrationBuilder.CreateTable(
                name: "ProbeInsightRuns",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RunDay = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodDays = table.Column<int>(type: "integer", nullable: false),
                    ScopeLocationId = table.Column<int>(type: "integer", nullable: false),
                    PeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PeriodEnd = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EnoughData = table.Column<bool>(type: "boolean", nullable: false),
                    Orders = table.Column<int>(type: "integer", nullable: false),
                    Figures = table.Column<string>(type: "jsonb", nullable: false),
                    Insights = table.Column<string>(type: "jsonb", nullable: false),
                    Summary = table.Column<string>(type: "text", nullable: true),
                    SummaryConfidence = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    Model = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    SentText = table.Column<string>(type: "text", nullable: true),
                    SystemPrompt = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProbeInsightRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProbeUnusualDismissals",
                columns: table => new
                {
                    StaffId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    AlertKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Numbers = table.Column<string>(type: "jsonb", nullable: false),
                    DismissedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProbeUnusualDismissals", x => new { x.StaffId, x.AlertKey });
                });

            migrationBuilder.CreateTable(
                name: "ProbeUnusualExplanations",
                columns: table => new
                {
                    AlertKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Numbers = table.Column<string>(type: "jsonb", nullable: false),
                    Why = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    WhatToDo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    Model = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    SentText = table.Column<string>(type: "text", nullable: false),
                    SystemPrompt = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProbeUnusualExplanations", x => x.AlertKey);
                });

            migrationBuilder.CreateTable(
                name: "ProbeInsightFeedback",
                columns: table => new
                {
                    StaffId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    RunId = table.Column<long>(type: "bigint", nullable: false),
                    InsightKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    StaffName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Helpful = table.Column<bool>(type: "boolean", nullable: false),
                    AnsweredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProbeInsightFeedback", x => new { x.StaffId, x.RunId, x.InsightKey });
                    table.ForeignKey(
                        name: "FK_ProbeInsightFeedback_ProbeInsightRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ProbeInsightRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProbeInsightFeedback_RunId",
                table: "ProbeInsightFeedback",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_ProbeInsightRuns_PeriodDays_ScopeLocationId_RunDay",
                table: "ProbeInsightRuns",
                columns: new[] { "PeriodDays", "ScopeLocationId", "RunDay" });

            migrationBuilder.CreateIndex(
                name: "IX_ProbeInsightRuns_RunDay_PeriodDays_ScopeLocationId",
                table: "ProbeInsightRuns",
                columns: new[] { "RunDay", "PeriodDays", "ScopeLocationId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProbeInsightDismissals");

            migrationBuilder.DropTable(
                name: "ProbeInsightFeedback");

            migrationBuilder.DropTable(
                name: "ProbeUnusualDismissals");

            migrationBuilder.DropTable(
                name: "ProbeUnusualExplanations");

            migrationBuilder.DropTable(
                name: "ProbeInsightRuns");
        }
    }
}
