namespace Silksong_Rando_Logic_Manager.Services;

// Transient workbench evidence. The game-map size corroborates the active-scene
// measurement; it is not another proposal and cannot change verified dump size.
public sealed record SceneDumpBoundsCandidate(SceneUnitSize Maxima, string? DumpSceneName, string? ActiveSceneName,
    string? SelectedMapSceneName, string? PreferredMapSceneName, string? MapMatchStatus,
    SceneUnitSize? CorroboratingSize, bool? GameSizeMarkedValid);

public sealed class SceneWorkbenchBounds(SceneImportRoom? room, SceneDumpBoundsCandidate? candidate)
{
    public SceneBoundsObservation Original { get; } = new(room?.SceneMinX ?? 0, room?.SceneMinY ?? 0, room?.SceneMaxX, room?.SceneMaxY);
    public bool CanInitialize => Original is { MaxX: null, MaxY: null };
    public bool Partial => (Original.MaxX is null) != (Original.MaxY is null);
    public bool CanEditReplacement => candidate is not null &&
        SceneBounds.HasUsableScales(Original.MaxX, Original.MaxY) && !IsEqual(candidate.Maxima);
    public bool CanSelectNew => candidate is not null && (CanEditReplacement ||
        (CanInitialize || IsEqual(candidate.Maxima)) && Fits(candidate.Maxima.Width, candidate.Maxima.Height));

    public bool Fits(double? maxX, double? maxY) => SceneBounds.HasUsableScales(maxX, maxY) &&
        SceneBounds.TryGetSize(Original.MinX, Original.MinY, maxX, maxY, out _, out _);

    public bool IsEqual(SceneUnitSize maxima) => Original.MaxX == maxima.Width && Original.MaxY == maxima.Height;

    public bool Differs(double? maxX, double? maxY) =>
        (Original.MaxX != maxX || Original.MaxY != maxY) && Fits(maxX, maxY) &&
        SceneBounds.TryGetSize(Original.MinX, Original.MinY, Original.MaxX, Original.MaxY, out _, out _);
}
