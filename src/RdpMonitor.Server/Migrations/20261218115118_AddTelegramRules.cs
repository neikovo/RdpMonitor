using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RdpMonitor.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddTelegramRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TelegramRules",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<Guid>(type: "TEXT", nullable: true),
                    EventType = table.Column<int>(type: "INTEGER", nullable: true),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramRules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TelegramRules_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TelegramRules_AgentId",
                table: "TelegramRules",
                column: "AgentId");

            // Keep what 1.4.0 sent: every event type that had "Sends Telegram" ticked and reached the old Telegram
            // priority threshold becomes a rule - for all servers, or (if some servers were switched off) for each
            // server that was on.
            const string typesThatSent = """
                SELECT EventType FROM EventTypeSettings
                WHERE TelegramEnabled = 1 AND Severity >= COALESCE(
                    (SELECT CASE Value WHEN 'Info' THEN 0 WHEN 'Low' THEN 1 WHEN 'Medium' THEN 2 WHEN 'High' THEN 3 WHEN 'Critical' THEN 4 END
                     FROM AppSettings WHERE Key = 'Telegram.MinSeverity'), 2)
                """;
            migrationBuilder.Sql($"""
                INSERT INTO TelegramRules (AgentId, EventType, Enabled)
                SELECT NULL, EventType, 1 FROM ({typesThatSent})
                WHERE NOT EXISTS (SELECT 1 FROM Agents WHERE TelegramEnabled = 0);
                """);
            migrationBuilder.Sql($"""
                INSERT INTO TelegramRules (AgentId, EventType, Enabled)
                SELECT a.Id, t.EventType, 1 FROM Agents a, ({typesThatSent}) t
                WHERE a.TelegramEnabled = 1 AND EXISTS (SELECT 1 FROM Agents WHERE TelegramEnabled = 0);
                """);
            migrationBuilder.Sql("DELETE FROM AppSettings WHERE Key = 'Telegram.MinSeverity';");

            migrationBuilder.DropColumn(
                name: "TelegramEnabled",
                table: "EventTypeSettings");

            migrationBuilder.DropColumn(
                name: "TelegramEnabled",
                table: "Agents");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TelegramRules");

            migrationBuilder.AddColumn<bool>(
                name: "TelegramEnabled",
                table: "EventTypeSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "TelegramEnabled",
                table: "Agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 0,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 1,
                column: "TelegramEnabled",
                value: true);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 2,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 3,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 4,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 5,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 6,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 7,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 8,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 9,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 10,
                column: "TelegramEnabled",
                value: false);

            migrationBuilder.UpdateData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 11,
                column: "TelegramEnabled",
                value: false);
        }
    }
}
