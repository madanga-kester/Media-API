using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Media.Application.Migrations
{
    /// <inheritdoc />
    public partial class Round6Editing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DerivedFromMediaId",
                table: "MediaAssets",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "EditJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceMediaId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResultMediaId = table.Column<Guid>(type: "uuid", nullable: true),
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OwnerId = table.Column<string>(type: "text", nullable: true),
                    Preview = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ProgressPercent = table.Column<int>(type: "integer", nullable: false),
                    EditJson = table.Column<string>(type: "jsonb", nullable: false),
                    ErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LockedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReservedBytes = table.Column<long>(type: "bigint", nullable: false),
                    QuotaReserved = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EditJobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EditJobs_MediaAssets_ResultMediaId",
                        column: x => x.ResultMediaId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_EditJobs_MediaAssets_SourceMediaId",
                        column: x => x.SourceMediaId,
                        principalTable: "MediaAssets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EditJobs_ResultMediaId",
                table: "EditJobs",
                column: "ResultMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_EditJobs_SourceMediaId",
                table: "EditJobs",
                column: "SourceMediaId");

            migrationBuilder.CreateIndex(
                name: "IX_EditJobs_Status_LockedUntil",
                table: "EditJobs",
                columns: new[] { "Status", "LockedUntil" });

            migrationBuilder.CreateIndex(
                name: "IX_EditJobs_TenantId_Status_CreatedAt",
                table: "EditJobs",
                columns: new[] { "TenantId", "Status", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EditJobs");

            migrationBuilder.DropColumn(
                name: "DerivedFromMediaId",
                table: "MediaAssets");
        }
    }
}
