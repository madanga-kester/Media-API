using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round2eListingIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_TenantId_OwnerId_IsDeleted_CreatedAt",
                table: "MediaAssets");

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_TenantId_IsDeleted_CreatedAt",
                table: "MediaAssets",
                columns: new[] { "TenantId", "IsDeleted", "CreatedAt" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_TenantId_OwnerId_CreatedAt",
                table: "MediaAssets",
                columns: new[] { "TenantId", "OwnerId", "CreatedAt" },
                descending: new[] { false, false, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_TenantId_IsDeleted_CreatedAt",
                table: "MediaAssets");

            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_TenantId_OwnerId_CreatedAt",
                table: "MediaAssets");

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_TenantId_OwnerId_IsDeleted_CreatedAt",
                table: "MediaAssets",
                columns: new[] { "TenantId", "OwnerId", "IsDeleted", "CreatedAt" });
        }
    }
}
