using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GameApi.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGamesV2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GamesV2",
                columns: table => new
                {
                    GameId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Mode = table.Column<string>(type: "text", nullable: false),
                    Format = table.Column<string>(type: "text", nullable: true),
                    IsPrivate = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Winner = table.Column<short>(type: "smallint", nullable: true),
                    IsDraw = table.Column<bool>(type: "boolean", nullable: false),
                    EndReason = table.Column<string>(type: "text", nullable: true),
                    Days = table.Column<int>(type: "integer", nullable: false),
                    DurationMs = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Engine = table.Column<string>(type: "text", nullable: false),
                    ArchiveFormat = table.Column<string>(type: "text", nullable: false),
                    ArchiveKey = table.Column<string>(type: "text", nullable: false),
                    ArchiveSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    ArchiveSha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GamesV2", x => x.GameId);
                });

            migrationBuilder.CreateTable(
                name: "PlayerGamesV2",
                columns: table => new
                {
                    GameId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Seat = table.Column<short>(type: "smallint", nullable: false),
                    Team = table.Column<short>(type: "smallint", nullable: false),
                    ReunionUserId = table.Column<string>(type: "text", nullable: true),
                    Name = table.Column<string>(type: "text", nullable: true),
                    Bot = table.Column<string>(type: "text", nullable: true),
                    IsWinner = table.Column<bool>(type: "boolean", nullable: false),
                    Deck = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlayerGamesV2", x => new { x.GameId, x.Seat });
                    table.ForeignKey(
                        name: "FK_PlayerGamesV2_GamesV2_GameId",
                        column: x => x.GameId,
                        principalTable: "GamesV2",
                        principalColumn: "GameId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GamesV2_EndedAt",
                table: "GamesV2",
                column: "EndedAt");

            migrationBuilder.CreateIndex(
                name: "IX_GamesV2_ReceivedAt",
                table: "GamesV2",
                column: "ReceivedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PlayerGamesV2_ReunionUserId",
                table: "PlayerGamesV2",
                column: "ReunionUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlayerGamesV2");

            migrationBuilder.DropTable(
                name: "GamesV2");
        }
    }
}
