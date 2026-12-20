namespace MareSynchronos.Services.Models;

public class ChangelogEntry
{
    public string Version { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public Item[] Entries { get; set; } = [];

    public sealed record Item(string Text, string[]? SubBullets = null);
}
