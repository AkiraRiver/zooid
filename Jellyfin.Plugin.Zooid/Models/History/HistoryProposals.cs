using System.Collections.Generic;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// The states one server asks another to write for one offered user.
/// </summary>
public class HistoryProposals
{
    /// <summary>Gets or sets the offered user's ID on the server that is asked.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Gets or sets the proposed states, at most <see cref="HistoryQuery.MaxItems"/>.</summary>
    public List<HistoryProposal> Items { get; set; } = new();
}
