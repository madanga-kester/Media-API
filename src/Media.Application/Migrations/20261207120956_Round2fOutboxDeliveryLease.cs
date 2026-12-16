using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round2fOutboxDeliveryLease : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxEvents_Delivered_DeadLetter_NextAttemptAt",
                table: "OutboxEvents");

            migrationBuilder.AddColumn<bool>(
                name: "DeliveryClaimed",
                table: "OutboxEvents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_OutboxEvents_Delivered_DeadLetter_NextAttemptAt_DeliveryCla~",
                table: "OutboxEvents",
                columns: new[] { "Delivered", "DeadLetter", "NextAttemptAt", "DeliveryClaimed" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxEvents_Delivered_DeadLetter_NextAttemptAt_DeliveryCla~",
                table: "OutboxEvents");

            migrationBuilder.DropColumn(
                name: "DeliveryClaimed",
                table: "OutboxEvents");

            migrationBuilder.CreateIndex(
                name: "IX_OutboxEvents_Delivered_DeadLetter_NextAttemptAt",
                table: "OutboxEvents",
                columns: new[] { "Delivered", "DeadLetter", "NextAttemptAt" });
        }
    }
}
