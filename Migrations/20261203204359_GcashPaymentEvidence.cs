using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class GcashPaymentEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GcashPaymentEvidence",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OrderId = table.Column<int>(type: "integer", nullable: false),
                    PaymentId = table.Column<int>(type: "integer", nullable: false),
                    Stage = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(12,2)", nullable: false),
                    ReferenceNumber = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ReceiptFileId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ConfirmedBy = table.Column<int>(type: "integer", nullable: true),
                    ConfirmedByStaffId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ConfirmedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GcashPaymentEvidence", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GcashPaymentEvidence_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "OrderId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_GcashPaymentEvidence_Payments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "Payments",
                        principalColumn: "PaymentId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GcashPaymentEvidence_OrderId_Stage",
                table: "GcashPaymentEvidence",
                columns: new[] { "OrderId", "Stage" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GcashPaymentEvidence_PaymentId",
                table: "GcashPaymentEvidence",
                column: "PaymentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GcashPaymentEvidence_ReceiptFileId",
                table: "GcashPaymentEvidence",
                column: "ReceiptFileId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GcashPaymentEvidence_ReferenceNumber",
                table: "GcashPaymentEvidence",
                column: "ReferenceNumber",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GcashPaymentEvidence");
        }
    }
}
