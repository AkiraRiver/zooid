# History Syncing

History syncing keeps what a person watched, and where they stopped, in step between two servers. It works for one user on each server at a time, chosen by both admins. Nobody is synced until both have chosen.

## Choosing Users

Each server's admin decides about their own users only.

1. On both servers, turn on **Enable history sync** under **Settings > Synchronization > History**.
2. On the first server, open the connection to the second under **Connections**. Under **History > Offered users**, turn on each user that connection may sync, then select **Save**.
3. On the second server, open the connection to the first. **History > Matched users** lists the users it offers. Beside each one, pick who that person is here, then select **Save**.

![History settings](screenshots/settings/History.png)

Only one side needs to match. Which way history then travels follows the connection's [Direction](#direction). When both sides offer and match the same pair, the result is the same.

![History users on a connection](screenshots/settings/History%20Users.png)

**What each server sees.** The second server sees the name, ID, and history of the users the first one offers, and nothing about any other user. The first server is never told which user here one of its users was matched with. A request for a user who is not offered is refused, whatever ID it names.

**Stopping.** Turning a user off under **Offered users**, or setting a match to **Not synced**, stops the sync. History both servers already hold stays as it is.

## What Syncs

| Syncs | Stays on each server |
| :--- | :--- |
| The watched mark, the resume position, the play count, and the last played date | Ratings, and the audio and subtitle choices |
| Favorites, while **Sync favorites** is on for both servers | Favorites, while either server has it off |
| Movies, episodes, songs, and other files, as copies or as links | Marks on a series, a season, an album, or a collection. A series shows as watched from its episodes |

A file is matched by its path through the connection's [library mappings](Connections.md#library-mappings). The matching server needs a mapping for the library, and the offering server needs to offer it. A file in any other library is never read, named, or changed.

A connection's **Sync types** do not matter here. The connection needs to be **Enabled** on both servers.

## Direction

History follows the **Direction** each server set for the other, as content does. A server takes history only from a connection it set to **Pull** or **Sync**, and sends its own only to one it set to **Push** or **Sync**.

| Server that matched the user | Server that offers the user | History travels |
| :--- | :--- | :--- |
| **Sync** | **Sync** or **Pull** | Both ways |
| **Sync** | **Push** | To the server that matched |
| **Pull** | Any | To the server that matched |
| **Push** | **Sync** or **Pull** | To the server that offers |
| **Push** | **Push** | Nowhere. The **History** tool says why |

* **One way.** The server that takes history keeps a newer change its own user made, and takes the next one that is newer. Nothing its user does is sent.
* **Offering is enough to be read.** A server that offers a user can be read on the other's schedule even while its own side is **Pull**. Its changes then arrive with the schedule rather than live.
* **Changing the Direction.** The next sync compares everything again, so history from before the change is carried too.

## Which Change Wins

The server that matched the user remembers the state the two last agreed on for each file.

* **One side changed.** That change is carried over, so marking a film unwatched carries over too.
* **Both sides changed.** The newest change wins. When both mark the file watched and history travels both ways, the higher play count is kept.
* **The first sync.** The newest play wins, and a file one side never touched takes the other side's state.
* **A file added again.** Jellyfin forgets a file's history when the file leaves the library. A file that comes back gets its history from the other server where history travels to it, and never clears it there.

The newest change is judged by each server's clock, corrected by the difference the two measure when they talk.

## When It Runs

A change syncs within seconds of a play that stops, or of a mark made by hand, from a server that is set to **Push** or **Sync** to one that is set to **Pull** or **Sync**. A play in progress sends nothing until it stops. When the other server cannot be reached, the change waits and is tried again every 5 minutes.

**Sync history** compares everything every 6 hours. It is listed under **Dashboard > Scheduled Tasks** while history sync is on.

## The History Tool

![The History tool](screenshots/History.png)

The **History** tool shows while history sync is on. Its cards count the synced files, the watched ones, the ones in progress, and the matches that failed. A match that failed says why under the cards. The table lists each synced file with its user, connection, and the state both servers last held, and can be searched by title or filtered by user. **Sync** compares everything right away.

## Managers

A [manager](Connections.md#managing-a-server) cannot see or change these settings on a server it manages. Set them on each server itself.
