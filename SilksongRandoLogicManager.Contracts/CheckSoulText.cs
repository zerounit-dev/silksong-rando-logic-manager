namespace SilksongRandoLogicManager.Contracts;

public static class CheckSoulText
{
    public static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public static bool WarnWhenUnset(string? locationType) => locationType is "enemy" or "miniboss";

    public static bool IsSceneEnemyTarget(string? locationType) => WarnWhenUnset(locationType) || locationType == "boss";
}
