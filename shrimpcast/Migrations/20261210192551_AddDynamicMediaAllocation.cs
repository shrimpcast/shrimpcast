using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace shrimpcast.Migrations
{
    /// <inheritdoc />
    public partial class AddDynamicMediaAllocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsAuto",
                table: "PollOption",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "AutomaticModeMediaLanguage",
                table: "Configuration",
                type: "text",
                nullable: false,
                defaultValue: "en");

            migrationBuilder.AddColumn<bool>(
                name: "IsPollAutomaticMode",
                table: "Configuration",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "MinAutomaticModeVoteThreshold",
                table: "Configuration",
                type: "integer",
                nullable: false,
                defaultValue: 3);

            migrationBuilder.AddColumn<int>(
                name: "MinSizeForAutomaticEpisodeMB",
                table: "Configuration",
                type: "integer",
                nullable: false,
                defaultValue: 200);

            migrationBuilder.AddColumn<int>(
                name: "MinSizeForAutomaticMovieMB",
                table: "Configuration",
                type: "integer",
                nullable: false,
                defaultValue: 500);

            migrationBuilder.AddColumn<string>(
                name: "PlaceholderTitle",
                table: "Configuration",
                type: "text",
                nullable: false,
                defaultValue: "Automatic poll. Winner joins the queue");

            migrationBuilder.AddColumn<string>(
                name: "PollAutomaticModeStream",
                table: "Configuration",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "TorboxApiKey",
                table: "Configuration",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "TorrentClawApiKey",
                table: "Configuration",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "CachedRemoteMediaInfo",
                columns: table => new
                {
                    CachedRemoteMediaInfoId = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TMDBId = table.Column<int>(type: "integer", nullable: false),
                    IsShowEpisode = table.Column<bool>(type: "boolean", nullable: false),
                    SeasonNo = table.Column<int>(type: "integer", nullable: true),
                    EpisodeNo = table.Column<int>(type: "integer", nullable: true),
                    TMDBUrl = table.Column<string>(type: "text", nullable: false),
                    MediaUrl = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CachedRemoteMediaInfo", x => x.CachedRemoteMediaInfoId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CachedRemoteMediaInfo_MediaUrl",
                table: "CachedRemoteMediaInfo",
                column: "MediaUrl",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CachedRemoteMediaInfo");

            migrationBuilder.DropColumn(
                name: "IsAuto",
                table: "PollOption");

            migrationBuilder.DropColumn(
                name: "AutomaticModeMediaLanguage",
                table: "Configuration");

            migrationBuilder.DropColumn(
                name: "IsPollAutomaticMode",
                table: "Configuration");

            migrationBuilder.DropColumn(
                name: "MinAutomaticModeVoteThreshold",
                table: "Configuration");

            migrationBuilder.DropColumn(
                name: "MinSizeForAutomaticEpisodeMB",
                table: "Configuration");

            migrationBuilder.DropColumn(
                name: "MinSizeForAutomaticMovieMB",
                table: "Configuration");

            migrationBuilder.DropColumn(
                name: "PlaceholderTitle",
                table: "Configuration");

            migrationBuilder.DropColumn(
                name: "PollAutomaticModeStream",
                table: "Configuration");

            migrationBuilder.DropColumn(
                name: "TorboxApiKey",
                table: "Configuration");

            migrationBuilder.DropColumn(
                name: "TorrentClawApiKey",
                table: "Configuration");
        }
    }
}
