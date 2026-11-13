using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ServerInfinite.Persistence;

#nullable disable

namespace ServerInfinite.Migrations;

// exvs2-lobbies: store the Class Match grade reported in SaveVsmOnResult so PreLoadCard can return it.
// Hand-written (no Designer file); the model snapshot was updated to match.
[DbContext(typeof(ServerDbContext))]
[Migration("20261113000000_AddClassMatchGrade")]
public partial class AddClassMatchGrade : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<uint>(
            name: "Grade",
            table: "exvs2ob_battle_solo_class_record",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0u);

        migrationBuilder.AddColumn<uint>(
            name: "Grade",
            table: "exvs2ob_battle_team_class_record",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0u);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "Grade", table: "exvs2ob_battle_solo_class_record");
        migrationBuilder.DropColumn(name: "Grade", table: "exvs2ob_battle_team_class_record");
    }
}
