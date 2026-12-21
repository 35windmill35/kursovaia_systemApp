using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaskPlanner.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFocusPeriod : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "focus_period",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    start_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    planned_end_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    end_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_early = table.Column<bool>(type: "boolean", nullable: false),
                    blocked_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_focus_period", x => x.id);
                    table.CheckConstraint("ck_focus_period_blocked", "blocked_count >= 0");
                    table.CheckConstraint("ck_focus_period_planned", "planned_end_at IS NULL OR planned_end_at > start_at");
                    table.CheckConstraint("ck_focus_period_range", "end_at IS NULL OR end_at > start_at");
                    table.ForeignKey(
                        name: "fk_focus_period_work_session_session_id",
                        column: x => x.session_id,
                        principalTable: "work_session",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_focus_period_session_id",
                table: "focus_period",
                column: "session_id");

            migrationBuilder.CreateIndex(
                name: "ix_focus_period_start_at",
                table: "focus_period",
                column: "start_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "focus_period");
        }
    }
}
