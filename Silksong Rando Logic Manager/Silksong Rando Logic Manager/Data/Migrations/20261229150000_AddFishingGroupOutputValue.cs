using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Silksong_Rando_Logic_Manager.Data.Migrations;

[DbContext(typeof(LogicDbContext))]
[Migration("20261229150000_AddFishingGroupOutputValue")]
public sealed class AddFishingGroupOutputValue : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""ALTER TABLE "FishingGroups" ADD COLUMN "OutputValue" TEXT;""");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""ALTER TABLE "FishingGroups" DROP COLUMN "OutputValue";""");

    protected override void BuildTargetModel(ModelBuilder modelBuilder) => BuildFrozenModel(modelBuilder);

    internal static void BuildFrozenModel(ModelBuilder modelBuilder)
    {
        AddFishingGroups.BuildFrozenModel(modelBuilder);
        modelBuilder.Entity("Silksong_Rando_Logic_Manager.Data.FishingGroup")
            .Property<string>("OutputValue").HasColumnType("TEXT");
    }
}
