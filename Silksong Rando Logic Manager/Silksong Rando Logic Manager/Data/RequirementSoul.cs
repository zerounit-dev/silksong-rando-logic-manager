using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Data;

public sealed class RequirementSoul
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Category { get; set; }
    public string OutputValue { get; set; } = string.Empty;
    public string Aliases { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public SoulIntendedDifficulty IntendedDifficulty { get; set; } = SoulIntendedDifficulty.NotAllowed;
}
