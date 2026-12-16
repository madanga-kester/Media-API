using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round4bFeatures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MediaExpiresAt",
                table: "UploadSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ExpiresAt",
                table: "MediaAssets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LeaseId",
                table: "ExportJobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LeaseUntil",
                table: "ExportJobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FailedKeyCount",
                table: "EraseJobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "FailedKeysJson",
                table: "EraseJobs",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LeaseId",
                table: "EraseJobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LeaseUntil",
                table: "EraseJobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_ExpiresAt",
                table: "MediaAssets",
                column: "ExpiresAt",
                filter: "\"ExpiresAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExportJobs_LeaseUntil_Status",
                table: "ExportJobs",
                columns: new[] { "LeaseUntil", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_EraseJobs_LeaseUntil_Status",
                table: "EraseJobs",
                columns: new[] { "LeaseUntil", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MediaAssets_ExpiresAt",
                table: "MediaAssets");

            migrationBuilder.DropIndex(
                name: "IX_ExportJobs_LeaseUntil_Status",
                table: "ExportJobs");

            migrationBuilder.DropIndex(
                name: "IX_EraseJobs_LeaseUntil_Status",
                table: "EraseJobs");

            migrationBuilder.DropColumn(
                name: "MediaExpiresAt",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "ExpiresAt",
                table: "MediaAssets");

            migrationBuilder.DropColumn(
                name: "LeaseId",
                table: "ExportJobs");

            migrationBuilder.DropColumn(
                name: "LeaseUntil",
                table: "ExportJobs");

            migrationBuilder.DropColumn(
                name: "FailedKeyCount",
                table: "EraseJobs");

            migrationBuilder.DropColumn(
                name: "FailedKeysJson",
                table: "EraseJobs");

            migrationBuilder.DropColumn(
                name: "LeaseId",
                table: "EraseJobs");

            migrationBuilder.DropColumn(
                name: "LeaseUntil",
                table: "EraseJobs");
        }
    }
}
