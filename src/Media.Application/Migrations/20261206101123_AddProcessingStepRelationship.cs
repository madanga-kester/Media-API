using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class AddProcessingStepRelationship : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddForeignKey(
                name: "FK_MediaProcessingSteps_MediaAssets_MediaAssetId",
                table: "MediaProcessingSteps",
                column: "MediaAssetId",
                principalTable: "MediaAssets",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_MediaProcessingSteps_MediaAssets_MediaAssetId",
                table: "MediaProcessingSteps");
        }
    }
}
