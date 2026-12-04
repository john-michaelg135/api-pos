using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class AddProbeAnomalyAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProbeAnomalyAlerts",
                columns: table => new
                {
                    AlertId = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DedupKey = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Risk = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    Segment = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    OrderNumber = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    OrderId = table.Column<int>(type: "integer", nullable: true),
                    RefundRequestId = table.Column<int>(type: "integer", nullable: true),
                    Aggregate = table.Column<bool>(type: "boolean", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: false),
                    Score = table.Column<double>(type: "double precision", nullable: false),
                    CashierId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CashierName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    LocationId = table.Column<int>(type: "integer", nullable: true),
                    LocationName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    OccurredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DetectedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    StatusChangedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    StatusChangedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    StatusChangedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Details = table.Column<string>(type: "jsonb", nullable: false),
                    Source = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    ModelArtifactId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProbeAnomalyAlerts", x => x.AlertId);
                    table.CheckConstraint("CK_ProbeAnomalyAlerts_Risk", "\"Risk\" IN ('Low', 'Medium', 'High')");
                    table.CheckConstraint("CK_ProbeAnomalyAlerts_Status", "\"Status\" IN ('New', 'Reviewed', 'Dismissed')");
                });

            migrationBuilder.CreateTable(
                name: "ProbeAnomalyScanStates",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Watermark = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HistoryScannedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HistoryModelArtifactId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    HistoryEngineVersion = table.Column<int>(type: "integer", nullable: false),
                    LastAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastSuccessAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ConsecutiveFailures = table.Column<int>(type: "integer", nullable: false),
                    ModelArtifactId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    ModelProblem = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProbeAnomalyScanStates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProbeAnomalyAlerts_DedupKey",
                table: "ProbeAnomalyAlerts",
                column: "DedupKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProbeAnomalyAlerts_LocationId_OccurredAt",
                table: "ProbeAnomalyAlerts",
                columns: new[] { "LocationId", "OccurredAt" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_ProbeAnomalyAlerts_OccurredAt",
                table: "ProbeAnomalyAlerts",
                column: "OccurredAt",
                descending: new bool[0]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProbeAnomalyAlerts");

            migrationBuilder.DropTable(
                name: "ProbeAnomalyScanStates");
        }
    }
}
