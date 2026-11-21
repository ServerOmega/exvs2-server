using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ServerInfinite.Persistence;

#nullable disable

namespace ServerInfinite.Migrations;

// exvs2-lobbies: last-write-wins timestamp for cross-server team cosmetics pulled from /tag.
// Hand-written (no Designer file); the model snapshot was updated to match.
[DbContext(typeof(ServerDbContext))]
[Migration("20261115060000_AddTagTeamSettingsUpdatedUtc")]
public partial class AddTagTeamSettingsUpdatedUtc : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "SettingsUpdatedUtc",
            table: "exvs2ob_tag_team_data",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "SettingsUpdatedUtc", table: "exvs2ob_tag_team_data");
    }
}
