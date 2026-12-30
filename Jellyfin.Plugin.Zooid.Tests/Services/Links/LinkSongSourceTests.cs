using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Tests.Fakes;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// The source a linked song plays from is offered for linked songs alone, and never under the item's own ID.
/// </summary>
public sealed class LinkSongSourceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("zooid-song-source-").FullName;

    /// <inheritdoc />
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>
    /// The service refuses missing arguments.
    /// True: the mistake is named where it was made.
    /// False: a null would fail inside Jellyfin's playback.
    /// </summary>
    [Fact]
    public void Constructor_NullArguments_Throw()
    {
        var files = LinkTestFiles.Create(_dir);

        Assert.Throws<ArgumentNullException>(() => new LinkSongSource(null!, files));
        Assert.Throws<ArgumentNullException>(() => new LinkSongSource(new LinkFakeRegistry(), null!));
    }

    /// <summary>
    /// The ID is steady for an item, differs between items, and is not the item's own.
    /// True: the source the filter names is the one offered here, and never the .strm.
    /// False: Jellyfin would find no source, or find the .strm and send it.
    /// </summary>
    [Fact]
    public void IdFor_IsSteadyAndNeverTheItems()
    {
        var item = Guid.NewGuid();

        Assert.Equal(LinkSongSource.IdFor(item), LinkSongSource.IdFor(item));
        Assert.NotEqual(LinkSongSource.IdFor(item), LinkSongSource.IdFor(Guid.NewGuid()));
        Assert.NotEqual(item.ToString("N"), LinkSongSource.IdFor(item));
    }

    /// <summary>
    /// Nothing is offered for a film, an audiobook, a song that is a file, a .strm with no row, or a link that is not a song's.
    /// True: only a linked song gets an address.
    /// False: another item would be offered a link's address and secret.
    /// </summary>
    /// <param name="kind">What the item is.</param>
    [Theory]
    [InlineData("film")]
    [InlineData("audiobook")]
    [InlineData("file")]
    [InlineData("unknown")]
    [InlineData("not-a-song")]
    public async Task GetMediaSources_AnythingElse_OffersNothing(string kind)
    {
        var registry = new LinkFakeRegistry()
            .Add(new LinkEntry("/m/Song.strm", "/m/Song.flac", "aaaa", "a", 1))
            .Add(new LinkEntry("/m/Odd.strm", "/m/Odd.mkv", "bbbb", "a", 1));
        BaseItem item = kind switch
        {
            "film" => new Movie { Path = "/m/Song.strm" },
            "audiobook" => new AudioBook { Path = "/m/Song.strm" },
            "file" => new Audio { Path = "/m/Song.flac" },
            "unknown" => new Audio { Path = "/m/Other.strm" },
            _ => new Audio { Path = "/m/Odd.strm" }
        };

        var sources = await new LinkSongSource(registry, LinkTestFiles.Create(_dir)).GetMediaSources(item, CancellationToken.None);

        Assert.Empty(sources.ToList());
    }
}
