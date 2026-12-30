using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Silksong_Rando_Logic_Manager.Data.Migrations;

[DbContext(typeof(LogicDbContext))]
[Migration("20261229140000_AddFishingGroups")]
public sealed class AddFishingGroups : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE "CheckLocations" ADD COLUMN "FishingGroup" TEXT;""");
        AddCheckSoul.ReplaceUpdateTrigger(migrationBuilder, AddCheckSoul.ColumnsWithSoul + " FishingGroup");
        migrationBuilder.CreateTable("FishingGroups", columns: table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false),
            Name = table.Column<string>(type: "TEXT", nullable: false),
            SortOrder = table.Column<int>(type: "INTEGER", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_FishingGroups", x => x.Id));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("FishingGroups");
        AddCheckSoul.ReplaceUpdateTrigger(migrationBuilder, AddCheckSoul.ColumnsWithSoul);
        migrationBuilder.Sql("""ALTER TABLE "CheckLocations" DROP COLUMN "FishingGroup";""");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder) => BuildFrozenModel(modelBuilder);

    internal static void BuildFrozenModel(ModelBuilder modelBuilder)
    {
        AddCheckSoul.BuildFrozenModel(modelBuilder);
        modelBuilder.Entity("Silksong_Rando_Logic_Manager.Data.CheckLocation")
            .Property<string>("FishingGroup").HasColumnType("TEXT");
        modelBuilder.Entity("Silksong_Rando_Logic_Manager.Data.FishingGroup", row =>
        {
            row.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
            row.Property<string>("Name").IsRequired().HasColumnType("TEXT");
            row.Property<int>("SortOrder").HasColumnType("INTEGER");
            row.HasKey("Id");
            row.ToTable("FishingGroups");
        });
    }
}
