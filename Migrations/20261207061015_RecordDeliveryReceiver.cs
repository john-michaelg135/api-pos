using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api_pos.Migrations
{
    /// <inheritdoc />
    public partial class RecordDeliveryReceiver : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LoggedByName",
                table: "StockTransfers",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LoggedByUserId",
                table: "StockTransfers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReceiptNotes",
                table: "StockTransfers",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReceivedByName",
                table: "StockTransfers",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReceivedByUserId",
                table: "StockTransfers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DiscrepancyReason",
                table: "StockTransferItems",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReceivedByName",
                table: "StockReceivings",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LoggedByName",
                table: "StockTransfers");

            migrationBuilder.DropColumn(
                name: "LoggedByUserId",
                table: "StockTransfers");

            migrationBuilder.DropColumn(
                name: "ReceiptNotes",
                table: "StockTransfers");

            migrationBuilder.DropColumn(
                name: "ReceivedByName",
                table: "StockTransfers");

            migrationBuilder.DropColumn(
                name: "ReceivedByUserId",
                table: "StockTransfers");

            migrationBuilder.DropColumn(
                name: "DiscrepancyReason",
                table: "StockTransferItems");

            migrationBuilder.DropColumn(
                name: "ReceivedByName",
                table: "StockReceivings");
        }
    }
}
