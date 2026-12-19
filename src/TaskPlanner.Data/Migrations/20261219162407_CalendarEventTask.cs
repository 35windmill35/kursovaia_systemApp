using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaskPlanner.Data.Migrations
{
    /// <inheritdoc />
    public partial class CalendarEventTask : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "task_id",
                table: "calendar_event",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_calendar_event_task_id",
                table: "calendar_event",
                column: "task_id");

            migrationBuilder.AddForeignKey(
                name: "fk_calendar_event_task_task_id",
                table: "calendar_event",
                column: "task_id",
                principalTable: "task",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_calendar_event_task_task_id",
                table: "calendar_event");

            migrationBuilder.DropIndex(
                name: "ix_calendar_event_task_id",
                table: "calendar_event");

            migrationBuilder.DropColumn(
                name: "task_id",
                table: "calendar_event");
        }
    }
}
