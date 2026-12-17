using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ServerInfinite.Persistence;

#nullable disable

namespace ServerInfinite.Migrations;

// Operator card page: a lock flag, plus indexes for name and access-code lookup.
// Hand-written (no Designer file); the model snapshot was updated to match.
[DbContext(typeof(ServerDbContext))]
[Migration("20261217000000_AddOperatorCardLock")]
public partial class AddOperatorCardLock : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "OperatorLocked",
            table: "exvs2ob_card_profile",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
        migrationBuilder.CreateIndex(
            name: "IX_exvs2ob_card_profile_AccessCode",
            table: "exvs2ob_card_profile",
            column: "AccessCode");
        migrationBuilder.CreateIndex(
            name: "IX_exvs2ob_card_profile_UserName",
            table: "exvs2ob_card_profile",
            column: "UserName");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_exvs2ob_card_profile_UserName", table: "exvs2ob_card_profile");
        migrationBuilder.DropIndex(name: "IX_exvs2ob_card_profile_AccessCode", table: "exvs2ob_card_profile");
        migrationBuilder.DropColumn(name: "OperatorLocked", table: "exvs2ob_card_profile");
    }
}
