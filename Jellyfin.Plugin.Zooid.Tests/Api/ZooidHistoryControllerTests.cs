using System;
using Jellyfin.Plugin.Zooid.Api;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.History;
using Jellyfin.Plugin.Zooid.Tests.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Api;

/// <summary>
/// The history routes must answer only a connection that is on, and only about users offered to it.
/// </summary>
public sealed class ZooidHistoryControllerTests : IDisposable
{
    private readonly ControllerTestHarness _harness = new();
    private readonly HistoryNode _node = new("/films");
    private readonly SourceServer _peer;

    /// <summary>
    /// Initializes a new instance of the <see cref="ZooidHistoryControllerTests"/> class.
    /// </summary>
    public ZooidHistoryControllerTests()
    {
        _peer = _harness.AddPeer();
        _node.Config.Configuration.Servers.Add(_peer);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _node.Dispose();
        _harness.Dispose();
    }

    /// <summary>
    /// A caller that is unknown, unsigned, or turned off is refused at every route.
    /// True: only a live connection can ask about history.
    /// False: a connection an admin turned off could still read it.
    /// </summary>
    /// <param name="signedBy">The server that signed the call, or null.</param>
    /// <param name="enabled">Whether the connection is on.</param>
    [Theory]
    [InlineData(null, true)]
    [InlineData("1f1f1f1f1f1f1f1f1f1f1f1f1f1f1f1f", true)]
    [InlineData(ControllerTestHarness.PeerId, false)]
    public void EveryRoute_CallerNotALiveConnection_Answers403(string? signedBy, bool enabled)
    {
        _peer.IsEnabled = enabled;
        var routes = Routes(signedBy);

        foreach (var result in new[] { routes.Users().Result, routes.Items(new HistoryQuery()).Result, routes.Apply(new HistoryProposals()).Result, routes.Changed() })
        {
            Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(result).StatusCode);
        }
    }

    /// <summary>
    /// An offered user is answered for, any other is answered 404, and a missing body 400.
    /// True: a caller cannot tell a private user from one that does not exist.
    /// False: a caller could read or probe for users.
    /// </summary>
    [Fact]
    public void Items_AnswersOnlyOfferedUsers()
    {
        var (offered, secret) = (_node.AddUser("ana"), _node.AddUser("secret"));
        _peer.HistoryUserIds.Add(offered.Id.ToString("N"));
        var routes = Routes(ControllerTestHarness.PeerId);

        Assert.IsType<OkObjectResult>(routes.Items(new HistoryQuery { UserId = offered.Id.ToString("N") }).Result);
        Assert.IsType<NotFoundObjectResult>(routes.Items(new HistoryQuery { UserId = secret.Id.ToString("N") }).Result);
        Assert.IsType<NotFoundObjectResult>(routes.Apply(new HistoryProposals { UserId = secret.Id.ToString("N") }).Result);
        Assert.IsType<NotFoundObjectResult>(routes.Items(new HistoryQuery { UserId = Guid.NewGuid().ToString("N") }).Result);
        Assert.IsType<BadRequestResult>(routes.Items(null!).Result);
        Assert.IsType<NoContentResult>(routes.Changed());
    }

    private ZooidHistoryController Routes(string? signedBy) => _harness.Signed(new ZooidHistoryController(_node.Offer, _node.Worker), signedBy);
}
