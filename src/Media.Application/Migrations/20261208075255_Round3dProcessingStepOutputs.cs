using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round3dProcessingStepOutputs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OutputsJson",
                table: "MediaProcessingSteps",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OutputsJson",
                table: "MediaProcessingSteps");
        }
    }
}
