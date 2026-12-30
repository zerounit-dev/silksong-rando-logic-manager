namespace Silksong_Rando_Logic_Manager.Data;

public sealed class FishingGroup
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string? OutputValue { get; set; }
    public string? Comment { get; set; }
    public int SortOrder { get; set; }
}
