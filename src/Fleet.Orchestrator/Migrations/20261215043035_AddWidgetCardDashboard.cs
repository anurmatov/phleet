using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleet.Orchestrator.Migrations
{
    /// <inheritdoc />
    public partial class AddWidgetCardDashboard : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DashboardOrder",
                table: "widget_cards",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "PinnedOnDashboard",
                table: "widget_cards",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "RefreshAgent",
                table: "widget_cards",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "RefreshPrompt",
                table: "widget_cards",
                type: "varchar(500)",
                maxLength: 500,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DashboardOrder",
                table: "widget_cards");

            migrationBuilder.DropColumn(
                name: "PinnedOnDashboard",
                table: "widget_cards");

            migrationBuilder.DropColumn(
                name: "RefreshAgent",
                table: "widget_cards");

            migrationBuilder.DropColumn(
                name: "RefreshPrompt",
                table: "widget_cards");
        }
    }
}
