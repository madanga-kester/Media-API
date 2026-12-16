using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class FinishMediaRound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AspectRatio",
                table: "MediaAssets",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DefaultPosterStorageKey",
                table: "MediaAssets",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DominantColor",
                table: "MediaAssets",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HasAudio",
                table: "MediaAssets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "HlsMasterStorageKey",
                table: "MediaAssets",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Placeholder",
                table: "MediaAssets",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PosterKeysJson",
                table: "MediaAssets",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MediaProcessingSteps",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MediaAssetId = table.Column<Guid>(type: "uuid", nullable: false),
                    Step = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "text", nullable: true),
                    LockedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaProcessingSteps", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "UploadTokenUses",
                columns: table => new
                {
                    Jti = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UploadTokenUses", x => x.Jti);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MediaProcessingSteps_MediaAssetId_Step",
                table: "MediaProcessingSteps",
                columns: new[] { "MediaAssetId", "Step" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaProcessingSteps_Status_LockedUntil",
                table: "MediaProcessingSteps",
                columns: new[] { "Status", "LockedUntil" });

            migrationBuilder.CreateIndex(
                name: "IX_UploadTokenUses_ExpiresAt",
                table: "UploadTokenUses",
                column: "ExpiresAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MediaProcessingSteps");

            migrationBuilder.DropTable(
                name: "UploadTokenUses");

            migrationBuilder.DropColumn(
                name: "AspectRatio",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "DefaultPosterStorageKey",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "DominantColor",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "HasAudio",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "HlsMasterStorageKey",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "Placeholder",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "PosterKeysJson",
                table: "MediaAssets");
        }
    }
}
