using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KnowledgeBank.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectDocumentPositions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int[]>(
                name: "page-starts",
                table: "project-document-versions",
                type: "integer[]",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "end-char",
                table: "project-document-chunks",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "start-char",
                table: "project-document-chunks",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "page-starts",
                table: "project-document-versions");

            migrationBuilder.DropColumn(
                name: "end-char",
                table: "project-document-chunks");

            migrationBuilder.DropColumn(
                name: "start-char",
                table: "project-document-chunks");
        }
    }
}
