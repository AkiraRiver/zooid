using System.Collections.Generic;
using Jellyfin.Plugin.Zooid.Services.Links;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// A track inside the file has the same place on two servers whose own files number it differently.
/// </summary>
public sealed class LinkTracksTests
{
    /// <summary>
    /// A track's place on one server finds the same track on another, and a file beside the film has no place.
    /// True: both servers mean the same track.
    /// False: a subtitle in another language would be sent, or one the source does not have.
    /// </summary>
    [Fact]
    public void Place_NamesTheSameTrackOnBothServers()
    {
        var here = new List<MediaStream> { new() { Index = 0, IsExternal = true }, new() { Index = 1, Title = "video" }, new() { Index = 2, Title = "french" }, new() { Index = 3, IsExternal = true } };
        var there = new List<MediaStream> { new() { Index = 4, Title = "french" }, new() { Index = 0, Title = "video" }, new() { Index = 2, IsExternal = true } };

        var place = LinkTracks.PlaceOf(here, 2);

        Assert.Equal(1, place);
        Assert.Equal(4, LinkTracks.IndexAt(there, place!.Value));
        Assert.Null(LinkTracks.PlaceOf(here, 0));
        Assert.Null(LinkTracks.PlaceOf(here, 9));
        Assert.Null(LinkTracks.IndexAt(there, 2));
        Assert.Null(LinkTracks.IndexAt(there, -1));
    }
}
