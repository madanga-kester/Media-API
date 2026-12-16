using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round4aStorageAndModeration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                            name: "StorageIdentities",
                            columns: table => new
                            {
                                InstanceId = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                                ServiceName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                                Bucket = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                                EndpointHostHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                                LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                            },
                            constraints: table =>
                            {
                                table.PrimaryKey("PK_StorageIdentities", x => x.InstanceId);
                            });
            
                        migrationBuilder.CreateIndex(
                            name: "IX_StorageIdentities_LastSeenAt",
                            table: "StorageIdentities",
                            column: "LastSeenAt");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ModeratedAt",
                table: "MediaAssets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ModeratedBy",
                table: "MediaAssets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ModerationReason",
                table: "MediaAssets",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ModerationState",
                table: "MediaAssets",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "BlockedHashes",
                columns: table => new
                {
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AddedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AddedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BlockedHashes", x => x.Sha256);
                });

            migrationBuilder.CreateTable(
                name: "MediaModerationEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MediaAssetId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    FromState = table.Column<int>(type: "integer", nullable: true),
                    ToState = table.Column<int>(type: "integer", nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Actor = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaModerationEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaModerationEvents_MediaAssets_MediaAssetId",
                        column: x => x.MediaAssetId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_TenantId_ModerationState_CreatedAt",
                table: "MediaAssets",
                columns: new[] { "TenantId", "ModerationState", "CreatedAt" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_MediaModerationEvents_MediaAssetId_CreatedAt",
                table: "MediaModerationEvents",
                columns: new[] { "MediaAssetId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StorageIdentities");

            migrationBuilder.DropTable(
                name: "BlockedHashes");

            migrationBuilder.DropTable(
                name: "MediaModerationEvents");

            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_TenantId_ModerationState_CreatedAt",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "ModeratedAt",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "ModeratedBy",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "ModerationReason",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "ModerationState",
                table: "MediaAssets");
        }
    }
}
