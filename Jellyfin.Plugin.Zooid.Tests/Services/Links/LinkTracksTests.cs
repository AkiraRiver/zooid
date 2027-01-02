using System.Collections.Generic;
using System.Linq;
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

    /// <summary>
    /// A subtitle file beside the film is found on the other server by its language, its kind, and its turn among those alike.
    /// True: the source burns in the subtitle the viewer picked.
    /// False: this server would transcode the film for it, or another language would be drawn.
    /// </summary>
    [Fact]
    public void Beside_FindsTheSameFileOnBothServers()
    {
        static MediaStream File(int index, string language, bool forced = false) => new() { Index = index, Type = MediaStreamType.Subtitle, IsExternal = true, Language = language, Codec = "subrip", IsForced = forced };
        var here = new List<MediaStream> { File(0, "eng"), File(1, "fre", true), File(2, "fre"), File(3, "fre"), new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "fre", Codec = "subrip" } };
        var there = new List<MediaStream> { File(7, "fre"), File(8, "fre"), File(9, "fre", true) };

        Assert.Equal(new int?[] { 9, 7, 8 }, new[] { 1, 2, 3 }.Select(index => LinkTracks.FindBeside(there, LinkTracks.NameBeside(here, index)!)).ToArray());
        Assert.Null(LinkTracks.FindBeside(there, LinkTracks.NameBeside(here, 0)!));
        Assert.Null(LinkTracks.NameBeside(here, 4));
        Assert.Null(LinkTracks.NameBeside(new[] { File(0, "<b>") }, 0));
        Assert.Null(LinkTracks.FindBeside(there, "1"));
    }
}
