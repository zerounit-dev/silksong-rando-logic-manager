using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Silksong_Rando_Logic_Manager.Data.Migrations;

[DbContext(typeof(LogicDbContext))]
[Migration("20261216120000_BakeAreaMap")]
public sealed class BakeAreaMap : Migration
{
    internal const string IdentityTable = "__AreaMapCutoverIdentities";
    private const string Prefix = "Silksong_Rando_Logic_Manager.Data.";

    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            CREATE TABLE "__AreaMapCutoverIdentities" ("Id" TEXT NOT NULL, "MapId" TEXT, "ZoneKey" TEXT);
            INSERT INTO "__AreaMapCutoverIdentities" ("Id") SELECT "Id" FROM "Maps";
            INSERT INTO "__AreaMapCutoverIdentities" ("Id","MapId","ZoneKey")
                SELECT "Id","MapId","InGameId" FROM "MapZones";
            UPDATE "RoomGroups" SET "ResolvedMapZoneId" = NULL WHERE "ResolvedMapZoneId" IS NOT NULL;
            DROP TABLE "MapChunks";
            DROP TABLE "MapScenes";
            DROP TABLE "MapOverlays";
            DROP TABLE "MapZones";
            DROP TABLE "Maps";

            CREATE TABLE "Maps" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Maps" PRIMARY KEY,
                "MapWidth" REAL NOT NULL, "MapHeight" REAL NOT NULL, "PixelsPerUnit" REAL NOT NULL);
            CREATE TABLE "MapZones" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_MapZones" PRIMARY KEY,
                "MapId" TEXT NOT NULL, "InGameId" TEXT COLLATE NOCASE NOT NULL,
                "NativeMinX" REAL, "NativeMinY" REAL, "NativeMaxX" REAL, "NativeMaxY" REAL,
                "DisplayMinX" REAL, "DisplayMinY" REAL, "DisplayMaxX" REAL, "DisplayMaxY" REAL,
                CONSTRAINT "FK_MapZones_Maps_MapId" FOREIGN KEY ("MapId") REFERENCES "Maps" ("Id") ON DELETE RESTRICT);
            CREATE UNIQUE INDEX "IX_MapZones_MapId_InGameId" ON "MapZones" ("MapId","InGameId");
            CREATE TABLE "MapPieces" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_MapPieces" PRIMARY KEY,
                "MapZoneId" TEXT NOT NULL, "InGameId" TEXT COLLATE BINARY NOT NULL, "PieceName" TEXT NOT NULL,
                "NativeMinX" REAL, "NativeMinY" REAL, "NativeMaxX" REAL, "NativeMaxY" REAL,
                "DisplayMinX" REAL, "DisplayMinY" REAL, "DisplayMaxX" REAL, "DisplayMaxY" REAL,
                "DisplayOutline" TEXT, "IsDisplayed" INTEGER NOT NULL, "DisplayZ" REAL,
                "RoomReferenceText" TEXT, "ResolvedRoomId" TEXT,
                CONSTRAINT "FK_MapPieces_MapZones_MapZoneId" FOREIGN KEY ("MapZoneId") REFERENCES "MapZones" ("Id") ON DELETE RESTRICT,
                CONSTRAINT "FK_MapPieces_Rooms_ResolvedRoomId" FOREIGN KEY ("ResolvedRoomId") REFERENCES "Rooms" ("Id") ON DELETE RESTRICT);
            CREATE UNIQUE INDEX "IX_MapPieces_InGameId" ON "MapPieces" ("InGameId");
            CREATE INDEX "IX_MapPieces_MapZoneId" ON "MapPieces" ("MapZoneId");
            CREATE INDEX "IX_MapPieces_ResolvedRoomId" ON "MapPieces" ("ResolvedRoomId");
            CREATE TABLE "MapArtwork" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_MapArtwork" PRIMARY KEY,
                "ImageSha256" TEXT NOT NULL,
                CONSTRAINT "FK_MapArtwork_Maps_Id" FOREIGN KEY ("Id") REFERENCES "Maps" ("Id") ON DELETE RESTRICT);
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("The baked map cutover is forward-only. Restore a compatible pre-upgrade backup to return to the predecessor.");

    protected override void BuildTargetModel(ModelBuilder modelBuilder) => BuildFrozenModel(modelBuilder);

    internal static void BuildFrozenModel(ModelBuilder modelBuilder)
    {
        AddRequirementExplanations.BuildFrozenModel(modelBuilder);
        foreach (var entity in new[] { "MapChunk", "MapScene", "MapOverlay", "MapZone", "Map" })
            modelBuilder.Ignore(Prefix + entity);

        var map = modelBuilder.Entity(Prefix + "Map");
        map.ToTable("Maps");
        map.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
        map.HasKey("Id");
        foreach (var name in new[] { "MapWidth", "MapHeight", "PixelsPerUnit" }) map.Property<double>(name).HasColumnType("REAL");

        var zone = modelBuilder.Entity(Prefix + "MapZone");
        zone.ToTable("MapZones");
        zone.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
        zone.HasKey("Id");
        zone.Property<Guid>("MapId").HasColumnType("TEXT");
        zone.Property<string>("InGameId").IsRequired().HasColumnType("TEXT").UseCollation("NOCASE");
        zone.HasIndex("MapId", "InGameId").IsUnique();
        zone.HasOne(Prefix + "Map", "Map").WithMany("Zones").HasForeignKey("MapId").OnDelete(DeleteBehavior.Restrict).IsRequired();

        var piece = modelBuilder.Entity(Prefix + "MapPiece");
        piece.ToTable("MapPieces");
        piece.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
        piece.HasKey("Id");
        piece.Property<Guid>("MapZoneId").HasColumnType("TEXT");
        piece.Property<Guid?>("ResolvedRoomId").HasColumnType("TEXT");
        piece.Property<string>("InGameId").IsRequired().HasColumnType("TEXT").UseCollation("BINARY");
        piece.Property<string>("PieceName").IsRequired().HasColumnType("TEXT");
        piece.Property<string>("RoomReferenceText").HasColumnType("TEXT");
        piece.Property<string>("DisplayOutline").HasColumnType("TEXT");
        piece.Property<bool>("IsDisplayed").HasColumnType("INTEGER");
        piece.Property<double?>("DisplayZ").HasColumnType("REAL");
        foreach (var name in new[] { "NativeMinX", "NativeMinY", "NativeMaxX", "NativeMaxY",
            "DisplayMinX", "DisplayMinY", "DisplayMaxX", "DisplayMaxY" })
        {
            zone.Property<double?>(name).HasColumnType("REAL");
            piece.Property<double?>(name).HasColumnType("REAL");
        }
        piece.HasIndex("InGameId").IsUnique();
        piece.HasIndex("MapZoneId");
        piece.HasIndex("ResolvedRoomId");
        piece.HasOne(Prefix + "MapZone", "MapZone").WithMany("Pieces").HasForeignKey("MapZoneId").OnDelete(DeleteBehavior.Restrict).IsRequired();
        piece.HasOne(Prefix + "Room", "ResolvedRoom").WithMany().HasForeignKey("ResolvedRoomId").OnDelete(DeleteBehavior.Restrict);
        var groups = modelBuilder.Entity(Prefix + "RoomGroup");
        groups.HasIndex("ResolvedMapZoneId");
        groups.HasOne(Prefix + "MapZone", "ResolvedMapZone").WithMany().HasForeignKey("ResolvedMapZoneId").OnDelete(DeleteBehavior.Restrict);

        var artwork = modelBuilder.Entity(Prefix + "MapArtwork");
        artwork.ToTable("MapArtwork");
        artwork.Property<Guid>("Id").ValueGeneratedNever().HasColumnType("TEXT");
        artwork.HasKey("Id");
        artwork.Property<string>("ImageSha256").IsRequired().HasColumnType("TEXT");
        artwork.HasOne(Prefix + "Map", null).WithOne().HasForeignKey(Prefix + "MapArtwork", "Id").OnDelete(DeleteBehavior.Restrict).IsRequired();
    }
}
