using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round14Integration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AltText",
                table: "UploadSessions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsPublic",
                table: "UploadSessions",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TagsJson",
                table: "UploadSessions",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "UploadSessions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsPending",
                table: "MediaAssets",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AltText",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "IsPublic",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "TagsJson",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "Title",
                table: "UploadSessions");

            migrationBuilder.DropColumn(
                name: "IsPending",
                table: "MediaAssets");
        }
    }
}
