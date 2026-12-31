using System;
using System.Linq;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Tells which libraries here are Music libraries, the only ones a song can be linked into.
/// </summary>
public static class MusicLibraries
{
    /// <summary>Whether a library here is a Music library.</summary>
    /// <param name="libraries">Lists the libraries.</param>
    /// <param name="libraryId">The library's ID, or null.</param>
    /// <returns><c>true</c> when it is one, and <c>false</c> for any other type or an unknown library.</returns>
    public static bool Holds(ILibraryManager libraries, string? libraryId)
    {
        ArgumentNullException.ThrowIfNull(libraries);
        return Guid.TryParse(libraryId, out var id)
            && libraries.GetVirtualFolders()?.Any(f => Guid.TryParse(f.ItemId, out var folder) && folder == id && f.CollectionType == CollectionTypeOptions.music) == true;
    }
}
