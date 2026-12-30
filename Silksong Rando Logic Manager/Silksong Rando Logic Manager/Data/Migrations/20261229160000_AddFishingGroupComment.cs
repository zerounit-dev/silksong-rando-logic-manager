using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Silksong_Rando_Logic_Manager.Data.Migrations;

[DbContext(typeof(LogicDbContext))]
[Migration("20261229160000_AddFishingGroupComment")]
public sealed class AddFishingGroupComment : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""ALTER TABLE "FishingGroups" ADD COLUMN "Comment" TEXT;""");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""ALTER TABLE "FishingGroups" DROP COLUMN "Comment";""");

    protected override void BuildTargetModel(ModelBuilder modelBuilder) => BuildFrozenModel(modelBuilder);

    internal static void BuildFrozenModel(ModelBuilder modelBuilder)
    {
        AddFishingGroupOutputValue.BuildFrozenModel(modelBuilder);
        modelBuilder.Entity("Silksong_Rando_Logic_Manager.Data.FishingGroup")
            .Property<string>("Comment").HasColumnType("TEXT");
    }
}
