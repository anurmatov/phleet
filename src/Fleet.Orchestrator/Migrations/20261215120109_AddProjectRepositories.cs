using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleet.Orchestrator.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectRepositories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "GitHubAppId",
                table: "repositories",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "GitHubInstallationId",
                table: "repositories",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "GitHubRepositoryId",
                table: "repositories",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "project_contexts",
                type: "varchar(500)",
                maxLength: 500,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "project_repositories",
                columns: table => new
                {
                    ProjectId = table.Column<int>(type: "int", nullable: false),
                    RepositoryId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_repositories", x => new { x.ProjectId, x.RepositoryId });
                    table.ForeignKey(
                        name: "FK_project_repositories_project_contexts_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "project_contexts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_project_repositories_repositories_RepositoryId",
                        column: x => x.RepositoryId,
                        principalTable: "repositories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_project_repositories_RepositoryId",
                table: "project_repositories",
                column: "RepositoryId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "project_repositories");

            migrationBuilder.DropColumn(
                name: "GitHubAppId",
                table: "repositories");

            migrationBuilder.DropColumn(
                name: "GitHubInstallationId",
                table: "repositories");

            migrationBuilder.DropColumn(
                name: "GitHubRepositoryId",
                table: "repositories");

            migrationBuilder.DropColumn(
                name: "Description",
                table: "project_contexts");
        }
    }
}
