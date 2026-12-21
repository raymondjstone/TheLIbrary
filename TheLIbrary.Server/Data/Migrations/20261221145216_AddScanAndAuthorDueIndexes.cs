using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheLIbrary.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddScanAndAuthorDueIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_BookContentScans_AuthorId_Reviewed",
                table: "BookContentScans",
                columns: new[] { "AuthorId", "Reviewed" });

            migrationBuilder.CreateIndex(
                name: "IX_BookContentScans_FullPath",
                table: "BookContentScans",
                column: "FullPath");

            migrationBuilder.CreateIndex(
                name: "IX_BookContentScans_Isbn",
                table: "BookContentScans",
                column: "Isbn");

            migrationBuilder.CreateIndex(
                name: "IX_Authors_Status_NextFetchAt",
                table: "Authors",
                columns: new[] { "Status", "NextFetchAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_BookContentScans_AuthorId_Reviewed",
                table: "BookContentScans");

            migrationBuilder.DropIndex(
                name: "IX_BookContentScans_FullPath",
                table: "BookContentScans");

            migrationBuilder.DropIndex(
                name: "IX_BookContentScans_Isbn",
                table: "BookContentScans");

            migrationBuilder.DropIndex(
                name: "IX_Authors_Status_NextFetchAt",
                table: "Authors");
        }
    }
}
