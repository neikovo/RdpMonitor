using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace RdpMonitor.Server.Migrations
{
    /// <inheritdoc />
    public partial class AgentTamperEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "OfflineAlerted",
                table: "Agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.InsertData(
                table: "EventTypeSettings",
                columns: new[] { "EventType", "EmailEnabled", "Severity" },
                values: new object[,]
                {
                    { 12, true, 4 },
                    { 13, true, 3 },
                    { 14, false, 1 },
                    { 15, true, 2 },
                    { 16, true, 3 },
                    { 17, true, 3 },
                    { 18, true, 2 }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 12);

            migrationBuilder.DeleteData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 13);

            migrationBuilder.DeleteData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 14);

            migrationBuilder.DeleteData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 15);

            migrationBuilder.DeleteData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 16);

            migrationBuilder.DeleteData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 17);

            migrationBuilder.DeleteData(
                table: "EventTypeSettings",
                keyColumn: "EventType",
                keyValue: 18);

            migrationBuilder.DropColumn(
                name: "OfflineAlerted",
                table: "Agents");
        }
    }
}
