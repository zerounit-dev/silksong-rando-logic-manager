using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Silksong_Rando_Logic_Manager.Data.Migrations;

[DbContext(typeof(LogicDbContext))]
[Migration("20261229130000_AddCheckSoul")]
public sealed class AddCheckSoul : Migration
{
    private const string ExistingColumns = "Id CreatedUtc UpdatedUtc IsArchived ArchivedUtc RoomId FriendlyName InGameId InGamePositionX InGamePositionY InGamePositionZ AnnotationSceneUnitX AnnotationSceneUnitY LocalPositionX LocalPositionY LocalPositionZ SubroomReferenceText Requirements RequirementsParseSucceeded Notes LocationType EnableAnnotation ResolvedSubroomId SortOrder IsTodo IsVerified";
    internal const string ColumnsWithSoul = ExistingColumns + " Soul";
    private const string Wall = "(621355968000000000 + CAST(strftime('%s','now') AS INTEGER)*10000000 + CAST(substr(strftime('%f','now'),4,3) AS INTEGER)*10000)";
    private const string Maximum = "3155378975999999999";
    private const string Advance = $"CASE WHEN typeof(CacheFlagUtc) != 'integer' OR CacheFlagUtc NOT BETWEEN 0 AND {Maximum} OR CacheFlagUtc = {Maximum} OR typeof({Wall}) != 'integer' OR {Wall} NOT BETWEEN 1 AND {Maximum} THEN RAISE(ABORT, 'Room freshness overflow or invalid clock') ELSE max(CacheFlagUtc + 1, {Wall}) END";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE "CheckLocations" ADD COLUMN "Soul" TEXT;""");
        ReplaceUpdateTrigger(migrationBuilder, ColumnsWithSoul);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ReplaceUpdateTrigger(migrationBuilder, ExistingColumns);
        migrationBuilder.Sql("""ALTER TABLE "CheckLocations" DROP COLUMN "Soul";""");
    }

    internal static void ReplaceUpdateTrigger(MigrationBuilder migrationBuilder, string columns)
    {
        var changed = string.Join(" OR ", columns.Split(' ').Select(column =>
            $"(typeof(OLD.\"{column}\") != typeof(NEW.\"{column}\") OR OLD.\"{column}\" COLLATE BINARY IS NOT NEW.\"{column}\" COLLATE BINARY)"));
        migrationBuilder.Sql("DROP TRIGGER CF_CheckLocations_Update;");
        migrationBuilder.Sql($"CREATE TRIGGER CF_CheckLocations_Update AFTER UPDATE ON \"CheckLocations\" WHEN {changed} BEGIN UPDATE Rooms SET CacheFlagUtc = {Advance} WHERE Id IN (OLD.\"RoomId\", NEW.\"RoomId\"); END;");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder) => BuildFrozenModel(modelBuilder);

    internal static void BuildFrozenModel(ModelBuilder modelBuilder)
    {
        AddSoulIntendedDifficulty.BuildFrozenModel(modelBuilder);
        modelBuilder.Entity("Silksong_Rando_Logic_Manager.Data.CheckLocation")
            .Property<string>("Soul").HasColumnType("TEXT");
    }
}
