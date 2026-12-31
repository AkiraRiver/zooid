using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.History;
using Jellyfin.Plugin.Zooid.Services.Catalog;
using Jellyfin.Plugin.Zooid.Services.Clients;
using Jellyfin.Plugin.Zooid.Services.Connections;
using Jellyfin.Plugin.Zooid.Services.History;
using Jellyfin.Plugin.Zooid.Services.Queue;
using Jellyfin.Plugin.Zooid.Utilities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Tests.Fakes;

/// <summary>
/// One server with users, films, and history, connected to another node through the real history routes' logic.
/// </summary>
public sealed class HistoryNode : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly QueueTestDatabase _database = new();
    private readonly Dictionary<(Guid User, Guid Item), UserItemData> _data = new();
    private readonly List<User> _users = new();
    private readonly List<BaseItem> _items = new();
    private readonly HashSet<Guid> _outside = new();
    private readonly CollectionFolder _library = new() { Id = Guid.NewGuid(), Name = "Films" };
    private HistoryNode? _peer;

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryNode"/> class.
    /// </summary>
    /// <param name="root">The folder its films sit in.</param>
    public HistoryNode(string root)
    {
        Root = root;
        Config.Configuration.EnableHistorySync = true;
        var (users, usersStub) = InterfaceStub.Create<IUserManager>();
        usersStub.Answer(nameof(IUserManager.GetUserById), a => _users.Find(u => u.Id == (Guid)a[0]!));
        usersStub.Answer(nameof(IUserManager.GetUsers), _ => _users);
        var (library, libraryStub) = InterfaceStub.Create<ILibraryManager>();
        libraryStub.Answer(nameof(ILibraryManager.GetItemById), a => _items.Find(i => i.Id == (Guid)a[0]!));
        libraryStub.Answer(nameof(ILibraryManager.GetItemList), a => a[0] is InternalItemsQuery q ? _items.Skip(q.StartIndex ?? 0).Take(q.Limit ?? 1000).Select(Loaded).ToList() : new List<BaseItem>());
        libraryStub.Answer(nameof(ILibraryManager.GetCollectionFolders), a => _outside.Contains(((BaseItem)a[0]!).Id) ? new List<Folder>() : new List<Folder> { _library });
        var (userData, userDataStub) = InterfaceStub.Create<IUserDataManager>();
        userDataStub.Answer(nameof(IUserDataManager.GetUserData), a => Copy(((User)a[0]!).Id, ((BaseItem)a[1]!).Id));
        userDataStub.Answer(nameof(IUserDataManager.GetUserDataBatch), a => ((IReadOnlyList<BaseItem>)a[0]!).ToDictionary(i => i.Id, i => Copy(((User)a[1]!).Id, i.Id)));
        userDataStub.Answer(nameof(IUserDataManager.SaveUserData), a =>
        {
            Save((User)a[0]!, (BaseItem)a[1]!, (UserItemData)a[2]!, (UserDataSaveReason)a[3]!);
            return null;
        });
        userDataStub.Answer("add_UserDataSaved", a =>
        {
            Saved += (EventHandler<UserDataSaveEventArgs>)a[0]!;
            return null;
        });
        userDataStub.Answer("remove_UserDataSaved", a =>
        {
            Saved -= (EventHandler<UserDataSaveEventArgs>)a[0]!;
            return null;
        });

        var (byPath, byPathStub) = InterfaceStub.Create<ILocalItems>();
        byPathStub.Answer(nameof(ILocalItems.FindByPath), a => _items.Find(i => i.Path == (string)a[0]!) is { } found ? Loaded(found) : null);
        Handler = new StubHandler(Answer);
        Store = new HistoryStore(_database.Provider, NullLogger<HistoryStore>.Instance);
        var guard = new ApplyGuard();
        History = new UserHistory(userData, Store, guard, new NoLinks(), Config);
        var catalog = new CatalogService(library, InterfaceStub.Create<IDtoService>().Proxy, users, Config);
        Offer = new HistoryOffer(Config, users, library, byPath, catalog, History, Store);
        var clients = new ControllerClientFactory(Handler);
        Sync = new HistorySync(Config, clients, users, library, byPath, catalog, History, Store, new ClockOffsets(), NullLogger<HistorySync>.Instance);
        Worker = new HistoryWorker(userData, Config, guard, Store, Sync, clients, NullLogger<HistoryWorker>.Instance);
    }

    private event EventHandler<UserDataSaveEventArgs>? Saved;

    /// <summary>Gets the folder its films sit in.</summary>
    public string Root { get; }

    /// <summary>Gets its settings.</summary>
    public FakeConfigManager Config { get; } = new();

    /// <summary>Gets its history store.</summary>
    public HistoryStore Store { get; }

    /// <summary>Gets its reads and writes of user state.</summary>
    public UserHistory History { get; }

    /// <summary>Gets what it answers connections.</summary>
    public HistoryOffer Offer { get; }

    /// <summary>Gets its sync.</summary>
    public HistorySync Sync { get; }

    /// <summary>Gets its live worker.</summary>
    public HistoryWorker Worker { get; }

    /// <summary>Gets the handler its calls go through.</summary>
    public StubHandler Handler { get; }

    /// <summary>Gets the path of every call it made, in order.</summary>
    public List<string> Called { get; } = new();

    /// <summary>Gets every body it sent and received.</summary>
    public List<string> Traffic { get; } = new();

    /// <summary>Gets or sets something to run just before the peer writes, for a change that lands in between.</summary>
    public Action? BeforeApply { get; set; }

    /// <summary>Gets the entry for the peer.</summary>
    public SourceServer Entry => Config.Configuration.Servers[0];

    /// <summary>
    /// Connects two nodes, each offering its library and mapping the other's.
    /// </summary>
    /// <param name="a">One node.</param>
    /// <param name="b">The other node.</param>
    public static void Connect(HistoryNode a, HistoryNode b)
    {
        a.Add(b, new string('b', 32));
        b.Add(a, new string('a', 32));
    }

    /// <summary>Adds a user.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The user.</returns>
    public User AddUser(string name)
    {
        var user = new User(name, "Default", "Default");
        _users.Add(user);
        return user;
    }

    /// <summary>Adds a film.</summary>
    /// <param name="name">Its file name.</param>
    /// <param name="offered">Whether it sits in the offered library.</param>
    /// <returns>The film.</returns>
    public BaseItem AddFilm(string name, bool offered = true)
    {
        var item = new Movie { Id = Guid.NewGuid(), Path = Root + "/" + name + ".mkv", Name = name };
        _items.Add(item);
        if (!offered)
        {
            _outside.Add(item.Id);
        }

        return item;
    }

    /// <summary>Offers a user to the peer.</summary>
    /// <param name="user">The user.</param>
    public void OfferUser(User user) => Entry.HistoryUserIds.Add(user.Id.ToString("N"));

    /// <summary>Matches a user the peer offers with one here.</summary>
    /// <param name="theirs">The peer's user.</param>
    /// <param name="mine">The user here.</param>
    public void Match(User theirs, User mine)
        => Entry.HistoryMatches.Add(new HistoryMatch { SourceUserId = theirs.Id.ToString("N"), SourceUserName = theirs.Username, LocalUserId = mine.Id.ToString("N") });

    /// <summary>Sets a user's state as Jellyfin would, which raises its event.</summary>
    /// <param name="user">The user.</param>
    /// <param name="item">The film.</param>
    /// <param name="state">The state.</param>
    /// <param name="reason">Why it was saved.</param>
    public void Set(User user, BaseItem item, HistoryState state, UserDataSaveReason reason = UserDataSaveReason.TogglePlayed)
        => Save(user, item, new UserItemData { Key = "k", Played = state.Played, PlayCount = state.PlayCount, PlaybackPositionTicks = state.PositionTicks, LastPlayedDate = state.LastPlayed, IsFavorite = state.Favorite == true }, reason);

    /// <summary>Forgets a film's state without an event, as a file Jellyfin added again.</summary>
    /// <param name="user">The user.</param>
    /// <param name="item">The film.</param>
    public void Lose(User user, BaseItem item) => _data.Remove((user.Id, item.Id));

    /// <summary>Reads a user's state.</summary>
    /// <param name="user">The user.</param>
    /// <param name="item">The film.</param>
    /// <returns>The state.</returns>
    public HistoryState Get(User user, BaseItem item) => History.Read(user, item);

    /// <inheritdoc />
    public void Dispose()
    {
        Worker.Dispose();
        Sync.Dispose();
        Handler.Dispose();
        _database.Dispose();
    }

    private void Add(HistoryNode peer, string id)
    {
        _peer = peer;
        Config.Configuration.Servers.Add(new SourceServer
        {
            Key = "to-" + id[0],
            Name = "Peer " + id[0],
            Url = "http://127.0.0.1:8096",
            Mode = ServerMode.Sync,
            Identity = new ConnectionIdentity { ServerId = id, Accepted = true },
            OfferedLibraryIds = { _library.Id.ToString("N") },
            LibraryMappings = { new LibraryMapping { SourceLibraryId = peer._library.Id.ToString("N"), SourceRootPath = peer.Root, LocalLibraryId = _library.Id.ToString("N"), LocalRootPath = Root } }
        });
    }

    // A list or path lookup in Jellyfin gives a new object for the item, and only the one GetItemById gives shows what is saved on it.
    private static BaseItem Loaded(BaseItem item) => new Movie { Id = item.Id, Path = item.Path, Name = item.Name };

    private UserItemData Copy(Guid user, Guid item)
        => _data.TryGetValue((user, item), out var d)
            ? new UserItemData { Key = d.Key, Played = d.Played, PlayCount = d.PlayCount, PlaybackPositionTicks = d.PlaybackPositionTicks, LastPlayedDate = d.LastPlayedDate, IsFavorite = d.IsFavorite }
            : new UserItemData { Key = "k" };

    private void Save(User user, BaseItem item, UserItemData data, UserDataSaveReason reason)
    {
        if (!_items.Exists(i => ReferenceEquals(i, item)))
        {
            throw new InvalidOperationException("Saved on an item Jellyfin does not hold.");
        }

        _data[(user.Id, item.Id)] = data;
        Saved?.Invoke(this, new UserDataSaveEventArgs { UserId = user.Id, Item = item, UserData = data, SaveReason = reason });
    }

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? string.Empty : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        Called.Add(path);
        Traffic.Add(body);
        var peer = _peer!;
        if (path == SourceServerClient.HistoryChangedPath)
        {
            peer.Worker.ReadSoon(peer.Entry.Key);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        if (path == SourceServerClient.HistoryApplyPath)
        {
            BeforeApply?.Invoke();
            BeforeApply = null;
        }

        object? answer = path switch
        {
            SourceServerClient.HistoryUsersPath => peer.Offer.Users(peer.Entry),
            SourceServerClient.HistoryItemsPath => peer.Offer.Read(peer.Entry, JsonSerializer.Deserialize<HistoryQuery>(body, Json)!),
            SourceServerClient.HistoryApplyPath => peer.Offer.Apply(peer.Entry, JsonSerializer.Deserialize<HistoryProposals>(body, Json)!),
            _ => throw new InvalidOperationException(path)
        };
        var text = JsonSerializer.Serialize(answer ?? new { Error = "That user is not offered." });
        Traffic.Add(text);
        return new HttpResponseMessage(answer is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")) };
    }
}
