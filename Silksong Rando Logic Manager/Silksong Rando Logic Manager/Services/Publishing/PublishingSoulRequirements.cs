using System.Text;

namespace Silksong_Rando_Logic_Manager.Services.Publishing;

internal static class PublishingSoulRequirements
{
    internal static bool AppliesTo(string locationType) => ChecksFriendlyName(locationType) || locationType is "boss" or "gauntlet";

    private static bool ChecksFriendlyName(string locationType) => locationType is "enemy" or "miniboss" or "spawner";

    internal static IEnumerable<PublishingDocuments.RuleIssue> FindIssues(PreparedGraphEvidence graph)
    {
        var byId = graph.Souls.ToDictionary(soul => soul.Id, soul => soul.Name);

        foreach (var room in graph.Rooms)
            for (var index = 0; index < room.Room.Locations.Count; index++)
            {
                var check = room.Room.Locations[index];
                if (!AppliesTo(check.LocationType)) continue;
                var id = room.LocationRecordIds[index];
                PublishingDocuments.RuleIssue Issue(string reason) =>
                    new(PublishingDocuments.RuleViolation.Soul, room.RoomRecordId, "location", id, reason);

                if (!graph.CheckSoulBindings.TryGetValue(id, out var bindings) || bindings.Count == 0)
                {
                    yield return Issue("No Soul requirement found.");
                    continue;
                }
                if (!ChecksFriendlyName(check.LocationType)) continue;

                foreach (var name in bindings.Select(binding => byId[binding])
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ThenBy(name => name, StringComparer.Ordinal)
                    .Distinct(StringComparer.Ordinal))
                    if (!ContainsWholeName(check.Name, name))
                        yield return Issue($"Friendly Name does not include ‘{name}’.");
            }
    }

    private static bool ContainsWholeName(string friendlyName, string name)
    {
        // Catalogue integrity has already required a nonblank Name.
        for (var start = 0; start <= friendlyName.Length - name.Length;)
        {
            var match = friendlyName.IndexOf(name, start, StringComparison.OrdinalIgnoreCase);
            if (match < 0) return false;
            var end = match + name.Length;
            Rune.DecodeLastFromUtf16(friendlyName.AsSpan(0, match), out var before, out _);
            if (!Rune.IsLetterOrDigit(before) &&
                (end == friendlyName.Length || !Rune.TryGetRuneAt(friendlyName, end, out var after) || !Rune.IsLetterOrDigit(after)))
                return true;
            start = match + 1;
        }
        return false;
    }
}
