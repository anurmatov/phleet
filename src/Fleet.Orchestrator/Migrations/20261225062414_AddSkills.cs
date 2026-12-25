using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleet.Orchestrator.Migrations
{
    /// <inheritdoc />
    public partial class AddSkills : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "skills",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    Name = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CurrentVersion = table.Column<int>(type: "int", nullable: false),
                    IsActive = table.Column<bool>(type: "tinyint(1)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_skills", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "agent_skills",
                columns: table => new
                {
                    AgentId = table.Column<int>(type: "int", nullable: false),
                    SkillId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_skills", x => new { x.AgentId, x.SkillId });
                    table.ForeignKey(
                        name: "FK_agent_skills_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_agent_skills_skills_SkillId",
                        column: x => x.SkillId,
                        principalTable: "skills",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "skill_versions",
                columns: table => new
                {
                    SkillId = table.Column<int>(type: "int", nullable: false),
                    VersionNumber = table.Column<int>(type: "int", nullable: false),
                    Description = table.Column<string>(type: "varchar(160)", maxLength: 160, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Content = table.Column<string>(type: "mediumtext", nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_skill_versions", x => new { x.SkillId, x.VersionNumber });
                    table.ForeignKey(
                        name: "FK_skill_versions_skills_SkillId",
                        column: x => x.SkillId,
                        principalTable: "skills",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_agent_skills_SkillId",
                table: "agent_skills",
                column: "SkillId");

            migrationBuilder.CreateIndex(
                name: "IX_skills_Name",
                table: "skills",
                column: "Name",
                unique: true);

            // Existing CTO templates are not reseeded. Only migrate agents with a CTO role
            // that already hold the enabled instruction-authoring grant.
            migrationBuilder.Sql("""
                INSERT INTO agent_tools (AgentId, ToolName, IsEnabled)
                SELECT a.Id, tools.ToolName, 1
                FROM agents a
                JOIN agent_tools permission ON permission.AgentId = a.Id
                    AND permission.ToolName = 'mcp__fleet-orchestrator__create_instruction'
                    AND permission.IsEnabled = 1
                CROSS JOIN (
                    SELECT 'mcp__fleet-orchestrator__list_skills' AS ToolName
                    UNION ALL SELECT 'mcp__fleet-orchestrator__get_skill'
                    UNION ALL SELECT 'mcp__fleet-orchestrator__create_skill'
                    UNION ALL SELECT 'mcp__fleet-orchestrator__update_skill'
                    UNION ALL SELECT 'mcp__fleet-orchestrator__rollback_skill'
                    UNION ALL SELECT 'mcp__fleet-orchestrator__delete_skill'
                    UNION ALL SELECT 'mcp__fleet-orchestrator__manage_agent_skills'
                ) tools
                WHERE a.Role IN ('co-cto', 'cto')
                    AND NOT EXISTS (
                        SELECT 1 FROM agent_tools existing
                        WHERE existing.AgentId = a.Id AND existing.ToolName = tools.ToolName
                    );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agent_skills");

            migrationBuilder.DropTable(
                name: "skill_versions");

            migrationBuilder.DropTable(
                name: "skills");
        }
    }
}
