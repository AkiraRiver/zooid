using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Services.Configuration;
using Jellyfin.Plugin.Zooid.Services.History;
using Jellyfin.Plugin.Zooid.Utilities;
using MediaBrowser.Model.Tasks;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Tasks.History;

/// <summary>
/// Compares every file of every matched user with its connection, which catches what the live changes missed.
/// </summary>
public class SyncHistoryTask : PluginScheduledTask
{
    private readonly HistorySync _sync;
    private readonly IPluginConfigurationManager _config;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncHistoryTask"/> class.
    /// </summary>
    /// <param name="sync">Syncs the matches.</param>
    /// <param name="config">Says whether history sync is on.</param>
    public SyncHistoryTask(HistorySync sync, IPluginConfigurationManager config)
    {
        ArgumentNullException.ThrowIfNull(sync);
        ArgumentNullException.ThrowIfNull(config);
        _sync = sync;
        _config = config;
    }

    /// <inheritdoc />
    public override string Name => ServerWording.Get(TranslationKeys.TaskSyncHistory);

    /// <inheritdoc />
    public override string Key => "ZooidHistory";

    /// <inheritdoc />
    public override string Description => ServerWording.Get(TranslationKeys.TaskSyncHistoryDescription);

    /// <inheritdoc />
    public override string Category => ServerWording.Get(TranslationKeys.TaskCategoryZooid);

    /// <inheritdoc />
    public override bool IsHidden => !_config.Configuration.EnableHistorySync;

    /// <inheritdoc />
    public override async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (!_config.Configuration.EnableHistorySync)
        {
            progress.Report(100);
            return;
        }

        var failed = await _sync.RunAsync(true, null, progress, cancellationToken).ConfigureAwait(false);
        lock (ConfigurationSaveLock.Sync)
        {
            _config.Configuration.LastHistorySyncTime = DateTime.UtcNow;
            _config.SaveConfiguration();
        }

        progress.Report(100);
        if (failed > 0)
        {
            throw new InvalidOperationException(ServerWording.Format(failed == 1 ? TranslationKeys.HistoryMatchFailed : TranslationKeys.HistoryMatchesFailed, failed));
        }
    }

    /// <inheritdoc />
    public override IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[] { EveryInterval(TimeSpan.FromHours(6)) };
}
