using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Tests.Fakes;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// The source sends the subtitles and fonts inside its files through Jellyfin's own actions.
/// </summary>
public sealed class LinkTrackFilesTests
{
    private static readonly Guid Item = Guid.Parse("11111111111111111111111111111111");

    /// <summary>
    /// A subtitle is asked of Jellyfin under this server's index, with the part the player wants, and one that is not there is not sent.
    /// True: the player gets the lines it asked for, from the server that has the film on disk.
    /// False: the wrong subtitle would show, or the whole of it for every part.
    /// </summary>
    [Fact]
    public async Task SubtitleAsync_AsksJellyfinForThePart()
    {
        using var host = new HlsHost();
        var context = host.Request("?itemId=33333333333333333333333333333333&index=0");

        var sent = await host.Tracks.SubtitleAsync(context, Item, 2, "vtt", new SubtitlePart(10, 20, true, false), null);
        var missing = await host.Tracks.SubtitleAsync(host.Request(string.Empty), Item, 3, "vtt", new SubtitlePart(0, null, false, false), null);

        Assert.Equal((true, false), (sent, missing));
        Assert.Equal($"{Item:N}|{Item:N}|3|vtt|10|20|True|False", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    /// <summary>
    /// A font is asked of Jellyfin by its index.
    /// True: styled subtitles show in their own font.
    /// False: they would fall back to another, or wait for this film to be read elsewhere.
    /// </summary>
    [Fact]
    public async Task AttachmentAsync_AsksJellyfinForTheFont()
    {
        using var host = new HlsHost();
        var context = host.Request(string.Empty);

        Assert.True(await host.Tracks.AttachmentAsync(context, Item, 7, null));
        Assert.Equal($"{Item:N}|{Item:N}|7", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    /// <summary>
    /// Only a plain name is a format.
    /// True: nothing but a format reaches a path.
    /// False: a caller could write its own path into Jellyfin's request.
    /// </summary>
    /// <param name="format">The text.</param>
    /// <param name="expected">Whether it is a format.</param>
    [Theory]
    [InlineData("vtt", true)]
    [InlineData("pgssub", true)]
    [InlineData("../x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsFormat_TakesOnlyAName(string? format, bool expected) => Assert.Equal(expected, LinkTrackFiles.IsFormat(format));
}
