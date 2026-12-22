namespace Silksong_Rando_Logic_Manager.Services;

// One effective room's ordered choices from the current scalar preview. This
// does not hold incoming dispositions or reservations, which change on rematch.
public sealed class SceneWorkbenchTargets
{
    private readonly Choices exits, checks, enemies;

    public SceneWorkbenchTargets(SceneImportPreview preview, Guid? roomId, bool reserveFishing = false)
    {
        exits = new(preview.Transitions.Where(record => record.RoomId == roomId), enemy: false);
        var roomChecks = preview.Checks.Where(record => record.RoomId == roomId &&
            (!reserveFishing || record.LocationType != CheckLocationTypeCatalogue.Reelbugs && !SceneFishingSource.IsReserved(record.InGameId))).ToArray();
        checks = new(roomChecks.Where(record => SceneImportMatching.IsWorkbenchCheckTarget(record.LocationType, enemy: false)), enemy: false);
        enemies = new(roomChecks.Where(record => SceneImportMatching.IsWorkbenchCheckTarget(record.LocationType, enemy: true)), enemy: true);
    }

    public Choices For(SceneDumpClassification category) => category switch
    {
        SceneDumpClassification.Exit => exits,
        SceneDumpClassification.Check => checks,
        SceneDumpClassification.Enemy => enemies,
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    public sealed class Choices
    {
        private readonly Dictionary<Guid, SceneImportSelectableRecord> byId;
        private readonly Dictionary<string, SceneImportSelectableRecord[]> byGameId;

        internal Choices(IEnumerable<SceneImportSelectableRecord> records, bool enemy)
        {
            Records = records.ToArray();
            byId = Records.ToDictionary(record => record.Id);
            byGameId = Records.Where(record => !string.IsNullOrWhiteSpace(record.InGameId))
                .GroupBy(record => record.InGameId!.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            Options = Records.Select(record => new Option(record, record.Id.ToString(), MiddleId(record.InGameId, enemy))).ToArray();
        }

        public IReadOnlyList<SceneImportSelectableRecord> Records { get; }
        public IReadOnlyList<Option> Options { get; }
        public SceneImportSelectableRecord? Find(Guid? id) => id is { } key ? byId.GetValueOrDefault(key) : null;
        internal IReadOnlyList<SceneImportSelectableRecord> Exact(string? gameId) =>
            !string.IsNullOrWhiteSpace(gameId) && byGameId.TryGetValue(gameId.Trim(), out var matches) ? matches : [];
    }

    public readonly record struct Option(SceneImportSelectableRecord Record, string Value, string ShortId);
    public static string MiddleId(string? value, bool enemy) => value is null ? "-" : !enemy || value.Length <= 48 ? value : value[..23] + "…" + value[^23..];
}
