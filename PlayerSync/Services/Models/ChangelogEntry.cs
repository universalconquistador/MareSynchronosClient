namespace MareSynchronos.Services.Models;

public class ChangelogEntry
{
    public string Version { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string[] Entries { get; set; } = [];
}