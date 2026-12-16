using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round4cFeatures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MediaPlaybackStats",
                columns: table => new
                {
                    MediaAssetId = table.Column<Guid>(type: "uuid", nullable: false),
                    Hour = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Plays = table.Column<int>(type: "integer", nullable: false),
                    WatchSeconds = table.Column<long>(type: "bigint", nullable: false),
                    Completes = table.Column<int>(type: "integer", nullable: false),
                    BufferingCount = table.Column<int>(type: "integer", nullable: false),
                    Errors = table.Column<int>(type: "integer", nullable: false),
                    CompletionSum = table.Column<double>(type: "double precision", nullable: false),
                    CompletionSamples = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaPlaybackStats", x => new { x.MediaAssetId, x.Hour });
                    table.ForeignKey(
                        name: "FK_MediaPlaybackStats_MediaAssets_MediaAssetId",
                        column: x => x.MediaAssetId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MediaPlaybackStats_Hour",
                table: "MediaPlaybackStats",
                column: "Hour");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MediaPlaybackStats");
        }
    }
}
