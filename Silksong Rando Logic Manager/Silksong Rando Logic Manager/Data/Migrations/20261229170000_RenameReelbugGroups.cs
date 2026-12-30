using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Silksong_Rando_Logic_Manager.Data.Migrations;

[DbContext(typeof(LogicDbContext))]
[Migration("20261229170000_RenameReelbugGroups")]
public sealed class RenameReelbugGroups : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE "FishingGroups" RENAME TO "ReelbugGroups";""");
        migrationBuilder.Sql("""ALTER TABLE "CheckLocations" RENAME COLUMN "FishingGroup" TO "ReelbugGroup";""");
        AddCheckSoul.ReplaceUpdateTrigger(migrationBuilder, AddCheckSoul.ColumnsWithSoul + " ReelbugGroup");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE "CheckLocations" RENAME COLUMN "ReelbugGroup" TO "FishingGroup";""");
        AddCheckSoul.ReplaceUpdateTrigger(migrationBuilder, AddCheckSoul.ColumnsWithSoul + " FishingGroup");
        migrationBuilder.Sql("""ALTER TABLE "ReelbugGroups" RENAME TO "FishingGroups";""");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder) => BuildFrozenModel(modelBuilder);

    internal static void BuildFrozenModel(ModelBuilder modelBuilder)
    {
        AddFishingGroupComment.BuildFrozenModel(modelBuilder);
        modelBuilder.Entity("Silksong_Rando_Logic_Manager.Data.CheckLocation")
            .Property<string>("FishingGroup").HasColumnName("ReelbugGroup");
        modelBuilder.Entity("Silksong_Rando_Logic_Manager.Data.FishingGroup", row =>
        {
            row.ToTable("ReelbugGroups");
            row.HasKey("Id").HasName("PK_FishingGroups");
        });
    }
}
