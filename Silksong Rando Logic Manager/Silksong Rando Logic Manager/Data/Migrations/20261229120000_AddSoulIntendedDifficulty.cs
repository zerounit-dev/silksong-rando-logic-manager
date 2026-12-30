using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Silksong_Rando_Logic_Manager.Data.Migrations;

[DbContext(typeof(LogicDbContext))]
[Migration("20261229120000_AddSoulIntendedDifficulty")]
public sealed class AddSoulIntendedDifficulty : Migration
{
    // An inline SQLite column constraint keeps both directions scoped to the
    // new column, without recreating the table or reseeding existing Souls.
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            ALTER TABLE "RequirementSouls" ADD COLUMN "IntendedDifficulty" INTEGER NOT NULL DEFAULT 0
                CONSTRAINT "CK_RequirementSouls_IntendedDifficulty" CHECK ("IntendedDifficulty" IN (0, 1, 2));
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""ALTER TABLE "RequirementSouls" DROP COLUMN "IntendedDifficulty";""");

    protected override void BuildTargetModel(ModelBuilder modelBuilder) => BuildFrozenModel(modelBuilder);

    internal static void BuildFrozenModel(ModelBuilder modelBuilder)
    {
        BakeAreaMap.BuildFrozenModel(modelBuilder);
        modelBuilder.Entity("Silksong_Rando_Logic_Manager.Data.RequirementSoul", entity =>
        {
            entity.Property<int>("IntendedDifficulty").ValueGeneratedOnAdd().HasColumnType("INTEGER").HasDefaultValue(0);
            entity.ToTable("RequirementSouls", table => table.HasCheckConstraint("CK_RequirementSouls_IntendedDifficulty", "\"IntendedDifficulty\" IN (0, 1, 2)"));
        });
    }
}
