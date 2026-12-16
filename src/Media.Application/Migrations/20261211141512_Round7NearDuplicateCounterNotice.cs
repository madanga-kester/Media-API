using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round7NearDuplicateCounterNotice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ApplyWatermark",
                table: "UploadSessions",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "FocalX",
                table: "UploadSessions",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "FocalY",
                table: "UploadSessions",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PerceptualHash",
                table: "MediaAssets",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MediaCounterNotices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MediaAssetId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ClaimantReference = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Notes = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    SubmittedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaCounterNotices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaCounterNotices_MediaAssets_MediaAssetId",
                        column: x => x.MediaAssetId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_TenantId_PerceptualHash",
                table: "MediaAssets",
                columns: new[] { "TenantId", "PerceptualHash" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaCounterNotices_MediaAssetId_CreatedAt",
                table: "MediaCounterNotices",
                columns: new[] { "MediaAssetId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MediaCounterNotices");

            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_TenantId_PerceptualHash",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "ApplyWatermark",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "FocalX",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "FocalY",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "PerceptualHash",
                table: "MediaAssets");
        }
    }
}
