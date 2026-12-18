using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RdpMonitor.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddTelegram : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "TelegramEnabled",
                table: "EventTypeSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "TelegramSent",
                table: "Events",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "TelegramEnabled",
                table: "Agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: true); // existing agents start with Telegram on; it is switched off per agent on the dashboard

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

            // An existing installation keeps its choices: Telegram starts on for the event types that already send e-mail.
            migrationBuilder.Sql("UPDATE EventTypeSettings SET TelegramEnabled = EmailEnabled;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TelegramEnabled",
                table: "EventTypeSettings");

            migrationBuilder.DropColumn(
                name: "TelegramSent",
                table: "Events");

            migrationBuilder.DropColumn(
                name: "TelegramEnabled",
                table: "Agents");
        }
    }
}
