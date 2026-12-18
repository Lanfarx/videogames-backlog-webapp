using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VideoGamesBacklogBackend.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPersonalQueryCompositeIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Games_UserId",
                table: "Games");

            migrationBuilder.DropIndex(
                name: "IX_Activities_UserId",
                table: "Activities");

            migrationBuilder.CreateIndex(
                name: "IX_Games_UserId_NormalizedTitle",
                table: "Games",
                columns: new[] { "UserId", "NormalizedTitle" });

            migrationBuilder.CreateIndex(
                name: "IX_Games_UserId_SteamAppId",
                table: "Games",
                columns: new[] { "UserId", "SteamAppId" });

            migrationBuilder.CreateIndex(
                name: "IX_Activities_UserId_GameId_Timestamp",
                table: "Activities",
                columns: new[] { "UserId", "GameId", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_Activities_UserId_Timestamp",
                table: "Activities",
                columns: new[] { "UserId", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_Activities_UserId_Type_Timestamp",
                table: "Activities",
                columns: new[] { "UserId", "Type", "Timestamp" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Games_UserId_NormalizedTitle",
                table: "Games");

            migrationBuilder.DropIndex(
                name: "IX_Games_UserId_SteamAppId",
                table: "Games");

            migrationBuilder.DropIndex(
                name: "IX_Activities_UserId_GameId_Timestamp",
                table: "Activities");

            migrationBuilder.DropIndex(
                name: "IX_Activities_UserId_Timestamp",
                table: "Activities");

            migrationBuilder.DropIndex(
                name: "IX_Activities_UserId_Type_Timestamp",
                table: "Activities");

            migrationBuilder.CreateIndex(
                name: "IX_Games_UserId",
                table: "Games",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Activities_UserId",
                table: "Activities",
                column: "UserId");
        }
    }
}
