using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Silksong_Rando_Logic_Manager.Data.Migrations;

[DbContext(typeof(LogicDbContext))]
[Migration("20261221120000_RenameFishingToReelbugs")]
public sealed class RenameFishingToReelbugs : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            UPDATE "CheckLocations"
            SET "LocationType" = 'reelbugs'
            WHERE "LocationType" COLLATE BINARY = 'fishing';
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("The Reelbugs cutover is forward-only; restore a compatible pre-upgrade backup instead of downgrading.");

    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        BakeAreaMap.BuildFrozenModel(modelBuilder);
}
