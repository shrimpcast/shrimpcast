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
            migrationBuilder.AddColumn<string>(
                name: "AutomaticModeMediaLanguage",
                table: "Configuration",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "IsPollAutomaticMode",
                table: "Configuration",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PollAutomaticModeStream",
                table: "Configuration",
                type: "text",
                nullable: true);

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
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CachedRemoteMediaInfo",
                columns: table => new
                {
                    CachedRemoteMediaInfoId = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TMDBId = table.Column<int>(type: "integer", nullable: false),
                    IsShowType = table.Column<bool>(type: "boolean", nullable: false),
                    SeasonNo = table.Column<int>(type: "integer", nullable: true),
                    EpisodeNo = table.Column<int>(type: "integer", nullable: true),
                    MediaUrl = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CachedRemoteMediaInfo", x => x.CachedRemoteMediaInfoId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CachedRemoteMediaInfo");

            migrationBuilder.DropColumn(
                name: "AutomaticModeMediaLanguage",
                table: "Configuration");

            migrationBuilder.DropColumn(
                name: "IsPollAutomaticMode",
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
