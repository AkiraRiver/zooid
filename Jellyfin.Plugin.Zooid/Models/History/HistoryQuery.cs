using System.Collections.Generic;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// Asks for an offered user's history: the files at some paths, the changes after a point, or everything a page at a time.
/// </summary>
public class HistoryQuery
{
    /// <summary>The most files one page, one list of paths, or one apply may hold.</summary>
    public const int MaxItems = 500;

    /// <summary>Gets or sets the offered user's ID on the answering server.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Gets or sets the paths to answer, or null. Each file found is answered, even one nobody touched.</summary>
    public List<string>? Paths { get; set; }

    /// <summary>Gets or sets the number of the last change already read, or null to not ask for changes.</summary>
    public long? Since { get; set; }

    /// <summary>Gets or sets how many files to pass over when reading everything.</summary>
    public int StartIndex { get; set; }
}
