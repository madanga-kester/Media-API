using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class BusinessShowcases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MediaShowcases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BusinessId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Title = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    IsPublished = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaShowcases", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MediaShowcaseItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ShowcaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    MediaId = table.Column<Guid>(type: "uuid", nullable: false),
                    Caption = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SortOrder = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaShowcaseItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaShowcaseItems_MediaAssets_MediaId",
                        column: x => x.MediaId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_MediaShowcaseItems_MediaShowcases_ShowcaseId",
                        column: x => x.ShowcaseId,
                        principalTable: "MediaShowcases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MediaShowcaseItems_MediaId",
                table: "MediaShowcaseItems",
                column: "MediaId");

            migrationBuilder.CreateIndex(
                name: "IX_MediaShowcaseItems_ShowcaseId_MediaId",
                table: "MediaShowcaseItems",
                columns: new[] { "ShowcaseId", "MediaId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaShowcaseItems_ShowcaseId_SortOrder",
                table: "MediaShowcaseItems",
                columns: new[] { "ShowcaseId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaShowcases_BusinessId_TenantId",
                table: "MediaShowcases",
                columns: new[] { "BusinessId", "TenantId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MediaShowcaseItems");

            migrationBuilder.DropTable(
                name: "MediaShowcases");
        }
    }
}
