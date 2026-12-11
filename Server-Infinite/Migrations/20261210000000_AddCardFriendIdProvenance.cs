using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ServerInfinite.Persistence;

#nullable disable

namespace ServerInfinite.Migrations;

// Provenance of a Friend ID for shared-friends online enrollment (opt-in auto-approval): which card server id
// allocated the card, and when. Existing rows stay null, so they never count as gateway-issued.
// Hand-written (no Designer file); the model snapshot was updated to match.
[DbContext(typeof(ServerDbContext))]
[Migration("20261210000000_AddCardFriendIdProvenance")]
public partial class AddCardFriendIdProvenance : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "FriendIdIssuedUtc",
            table: "exvs2ob_card_profile",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "FriendIdIssuedServerId",
            table: "exvs2ob_card_profile",
            type: "INTEGER",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "FriendIdIssuedServerId", table: "exvs2ob_card_profile");
        migrationBuilder.DropColumn(name: "FriendIdIssuedUtc", table: "exvs2ob_card_profile");
    }
}
