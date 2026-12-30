using Silksong_Rando_Logic_Manager.Services;

namespace SilksongRandoLogicManager.Contracts;

public sealed record FishingGroupName(Guid Id, string Name, int SortOrder, string? OutputValue, string? Comment);
public sealed record ApplyFishingGroup(Guid? Id, string Name, string OutputValue, string? Comment);

public static class FishingGroupText
{
    public static StringComparer NameComparer => StringComparer.OrdinalIgnoreCase;
    public static string? Normalize(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
    public static bool WarnWhenUnset(string? locationType) => locationType == CheckLocationTypeCatalogue.Reelbugs;
}
