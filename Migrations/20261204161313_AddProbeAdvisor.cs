using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class AddProbeAdvisor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProbeAdvisorMessages",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StaffId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    StaffName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    LocationId = table.Column<int>(type: "integer", nullable: true),
                    Question = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    Intent = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    Tools = table.Column<string>(type: "jsonb", nullable: false),
                    Restock = table.Column<string>(type: "jsonb", nullable: false),
                    Answer = table.Column<string>(type: "text", nullable: true),
                    Model = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    OperationId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProbeAdvisorMessages", x => x.Id);
                    table.CheckConstraint("CK_ProbeAdvisorMessages_Status", "\"Status\" IN ('pending', 'answered')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProbeAdvisorMessages_OperationId",
                table: "ProbeAdvisorMessages",
                column: "OperationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProbeAdvisorMessages_StaffId_CreatedAt",
                table: "ProbeAdvisorMessages",
                columns: new[] { "StaffId", "CreatedAt" },
                descending: new[] { false, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProbeAdvisorMessages");
        }
    }
}
