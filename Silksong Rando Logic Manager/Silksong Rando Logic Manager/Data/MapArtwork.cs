namespace Silksong_Rando_Logic_Manager.Data;

/// <summary>The current pair's activation evidence, committed with its geometry.</summary>
internal sealed class MapArtwork
{
    public Guid Id { get; set; }
    public string ImageSha256 { get; set; } = string.Empty;
}
