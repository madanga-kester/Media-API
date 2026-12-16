using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round7CollectionsRestrictions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ApplyWatermark",
                table: "MediaAssets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "BlockedCountriesJson",
                table: "MediaAssets",
                type: "jsonb",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<double>(
                name: "FocalX",
                table: "MediaAssets",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "FocalY",
                table: "MediaAssets",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsAiGenerated",
                table: "MediaAssets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Label",
                table: "MediaAssets",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MinViewerAge",
                table: "MediaAssets",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MediaCollections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    CoverMediaId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedBy = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaCollections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaCollections_MediaCollections_ParentId",
                        column: x => x.ParentId,
                        principalTable: "MediaCollections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MediaCollectionItems",
                columns: table => new
                {
                    CollectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    MediaId = table.Column<Guid>(type: "uuid", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaCollectionItems", x => new { x.CollectionId, x.MediaId });
                    table.ForeignKey(
                        name: "FK_MediaCollectionItems_MediaAssets_MediaId",
                        column: x => x.MediaId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_MediaCollectionItems_MediaCollections_CollectionId",
                        column: x => x.CollectionId,
                        principalTable: "MediaCollections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_TenantId_MinViewerAge",
                table: "MediaAssets",
                columns: new[] { "TenantId", "MinViewerAge" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaCollectionItems_CollectionId_SortOrder",
                table: "MediaCollectionItems",
                columns: new[] { "CollectionId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaCollectionItems_MediaId",
                table: "MediaCollectionItems",
                column: "MediaId");

            migrationBuilder.CreateIndex(
                name: "IX_MediaCollections_ParentId",
                table: "MediaCollections",
                column: "ParentId");

            migrationBuilder.CreateIndex(
                name: "IX_MediaCollections_TenantId_ParentId_SortOrder",
                table: "MediaCollections",
                columns: new[] { "TenantId", "ParentId", "SortOrder" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MediaCollectionItems");

            migrationBuilder.DropTable(
                name: "MediaCollections");

            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_TenantId_MinViewerAge",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "ApplyWatermark",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "BlockedCountriesJson",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "FocalX",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "FocalY",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "IsAiGenerated",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "Label",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "MinViewerAge",
                table: "MediaAssets");
        }
    }
}
