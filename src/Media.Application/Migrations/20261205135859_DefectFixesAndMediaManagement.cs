using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class DefectFixesAndMediaManagement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_TenantId_OwnerId",
                table: "MediaAssets");

            migrationBuilder.AddColumn<string>(
                name: "AltText",
                table: "MediaAssets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ContentHash",
                table: "MediaAssets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                table: "MediaAssets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDeleted",
                table: "MediaAssets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsPublic",
                table: "MediaAssets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "MediaAssets",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TagsJson",
                table: "MediaAssets",
                type: "jsonb",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "MediaAssets",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MediaAttachments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MediaAssetId = table.Column<Guid>(type: "uuid", nullable: false),
                    EntityType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EntityId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Role = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaAttachments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaAttachments_MediaAssets_MediaAssetId",
                        column: x => x.MediaAssetId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MediaAuditLogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<string>(type: "text", nullable: true),
                    TenantId = table.Column<string>(type: "text", nullable: true),
                    Action = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    MediaAssetId = table.Column<Guid>(type: "uuid", nullable: true),
                    DetailsJson = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaAuditLogs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OutboxEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EventType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PayloadJson = table.Column<string>(type: "text", nullable: false),
                    TenantId = table.Column<string>(type: "text", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Delivered = table.Column<bool>(type: "boolean", nullable: false),
                    DeadLetter = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OutboxEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StoreQuotas",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    MaxBytes = table.Column<long>(type: "bigint", nullable: false),
                    MaxFiles = table.Column<long>(type: "bigint", nullable: false),
                    UsedBytes = table.Column<long>(type: "bigint", nullable: false),
                    UsedFiles = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StoreQuotas", x => x.TenantId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_TenantId_ContentHash",
                table: "MediaAssets",
                columns: new[] { "TenantId", "ContentHash" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_TenantId_OwnerId_IsDeleted_CreatedAt",
                table: "MediaAssets",
                columns: new[] { "TenantId", "OwnerId", "IsDeleted", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAttachments_EntityType_EntityId_Role_SortOrder",
                table: "MediaAttachments",
                columns: new[] { "EntityType", "EntityId", "Role", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAttachments_MediaAssetId_EntityType_EntityId_Role",
                table: "MediaAttachments",
                columns: new[] { "MediaAssetId", "EntityType", "EntityId", "Role" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaAuditLogs_TenantId_CreatedAt",
                table: "MediaAuditLogs",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OutboxEvents_Delivered_DeadLetter_NextAttemptAt",
                table: "OutboxEvents",
                columns: new[] { "Delivered", "DeadLetter", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StoreQuotas_TenantId",
                table: "StoreQuotas",
                column: "TenantId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MediaAttachments");

            migrationBuilder.DropTable(
                name: "MediaAuditLogs");

            migrationBuilder.DropTable(
                name: "OutboxEvents");

            migrationBuilder.DropTable(
                name: "StoreQuotas");

            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_TenantId_ContentHash",
                table: "MediaAssets");

            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_TenantId_OwnerId_IsDeleted_CreatedAt",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "AltText",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "ContentHash",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "IsDeleted",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "IsPublic",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "SortOrder",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "TagsJson",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "Title",
                table: "MediaAssets");

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_TenantId_OwnerId",
                table: "MediaAssets",
                columns: new[] { "TenantId", "OwnerId" });
        }
    }
}
