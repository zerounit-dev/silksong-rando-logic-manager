using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Silksong_Rando_Logic_Manager.Data.Migrations;

[DbContext(typeof(LogicDbContext))]
[Migration("20261208120000_RenameSpawnToStart")]
public sealed class RenameSpawnToStart : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            UPDATE "CheckLocations"
            SET "LocationType" = 'start'
            WHERE "LocationType" COLLATE BINARY = 'spawn';
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("The Start cutover is forward-only; restore a compatible pre-upgrade backup instead of downgrading.");

    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        AddRequirementExplanations.BuildFrozenModel(modelBuilder);
}
