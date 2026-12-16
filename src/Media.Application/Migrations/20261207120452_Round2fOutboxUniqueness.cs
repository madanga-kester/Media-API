using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round2fOutboxUniqueness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_OutboxEvents_EventType_TenantId_PayloadJson",
                table: "OutboxEvents",
                columns: new[] { "EventType", "TenantId", "PayloadJson" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxEvents_EventType_TenantId_PayloadJson",
                table: "OutboxEvents");
        }
    }
}
