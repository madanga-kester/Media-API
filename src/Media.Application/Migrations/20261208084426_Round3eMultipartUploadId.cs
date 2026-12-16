using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round3eMultipartUploadId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MultipartUploadId",
                table: "UploadSessions",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MultipartUploadId",
                table: "UploadSessions");
        }
    }
}
