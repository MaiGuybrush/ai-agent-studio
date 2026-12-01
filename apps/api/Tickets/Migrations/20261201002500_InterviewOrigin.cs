using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiAgentStudio.Api.Tickets.Migrations
{
    /// <inheritdoc />
    public partial class InterviewOrigin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Origin",
                table: "interview",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true,
                defaultValue: "Initial");

            migrationBuilder.Sql("UPDATE interview SET \"Origin\" = 'Reopen' WHERE \"ReopenReason\" IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Origin",
                table: "interview");
        }
    }
}
