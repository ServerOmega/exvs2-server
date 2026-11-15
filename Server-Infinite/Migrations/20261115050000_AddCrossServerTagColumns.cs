using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ServerInfinite.Persistence;

#nullable disable

namespace ServerInfinite.Migrations;

// exvs2-lobbies: store a cross-server partner's wire pilot id, display name, and shared tag code
// on exvs2ob_tag_team_data so LoadCard / the WebUI can list teams whose partner is not a local card.
// Hand-written (no Designer file); the model snapshot was updated to match.
[DbContext(typeof(ServerDbContext))]
[Migration("20261115050000_AddCrossServerTagColumns")]
public partial class AddCrossServerTagColumns : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "RemotePartnerName",
            table: "exvs2ob_tag_team_data",
            type: "TEXT",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<uint>(
            name: "RemotePartnerPilotId",
            table: "exvs2ob_tag_team_data",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0u);

        migrationBuilder.AddColumn<string>(
            name: "SharedTagCode",
            table: "exvs2ob_tag_team_data",
            type: "TEXT",
            nullable: false,
            defaultValue: "");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "RemotePartnerName", table: "exvs2ob_tag_team_data");
        migrationBuilder.DropColumn(name: "RemotePartnerPilotId", table: "exvs2ob_tag_team_data");
        migrationBuilder.DropColumn(name: "SharedTagCode", table: "exvs2ob_tag_team_data");
    }
}
