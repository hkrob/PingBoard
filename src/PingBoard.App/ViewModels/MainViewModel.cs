using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PingBoard.Core;

namespace PingBoard.App.ViewModels;

public enum SortKey { Name, Status, Ip, Hostname, Rtt, Loss, LastOk, LastNok, Cumulative, Uptime }

/// <summary>
/// Owns the engine and projects it into the board.
/// <para>
/// The refresh model is the important part: probes complete on threadpool threads and mutate the
/// engine, while a single 4 Hz timer on the UI thread pulls snapshots. Nothing on a probe path
/// ever touches the dispatcher, so probe rate and render rate are fully independent.
/// </para>
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    /// <summary>Render rate. Fast enough to feel live, slow enough to cost nothing.</summary>
    private const int RefreshMs = 250;

    /// <summary>
    /// Refresh rate while the window is hidden in the tray or minimised. Only the tally behind the
    /// tray tooltip is kept current then — see <see cref="SetBoardVisible"/>.
    /// </summary>
    private const int HiddenRefreshMs = 1000;

    /// <summary>
    /// False while the window is in the tray or minimised, which for an always-on monitor is most
    /// of its life. Rebuilding every row's text, badges and column widths four times a second for
    /// a board nobody can see kept the UI thread alone at about 1.4 % of a core with forty targets;
    /// hidden, it now measures under 0.5 %.
    /// </summary>
    private bool _boardVisible = true;

    /// <summary>Counter flush interval. Never per probe — that would be continuous disk writes.</summary>
    private const int AutosaveMs = 60_000;

    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _refreshTimer;
    private readonly DispatcherQueueTimer _autosaveTimer;

    private ProbeScheduler _scheduler;
    private SystemWatcher? _watcher;
    private TransitionLog? _log;
    private OutageStore? _outages;
    private AlertDispatcher? _alerts;
    private Settings _settings;

    /// <summary>
    /// Alert configuration, or null when it could not be read.
    /// <para>
    /// Null is meaningful rather than merely absent: <see cref="ConfigStore.Save"/> treats it as
    /// "leave the [Alerts] section on disk alone". If a config fails to load and the user then
    /// edits a target, the resulting autosave must not replace their webhook and SMTP credentials
    /// with the empty defaults we fell back to.
    /// </para>
    /// </summary>
    private AlertSettings? _alertSettings;

    /// <summary>When the last weekly summary went, or when it was switched on. Null while it is off.</summary>
    private DateTimeOffset? _summarySent;
    /// <summary>
    /// Set when the config could not be read. The board is then empty because nothing was loaded,
    /// not because it is empty, and saving it would replace the real targets and thirty days of
    /// history with nothing. Every save is refused until a board has loaded.
    /// </summary>
    private bool _loadFailed;

    /// <summary>When the board was last put in order; see <see cref="RefreshStatusOrder"/>.</summary>
    private long _sortedAtTick;

    /// <summary>
    /// Held while a transition is added to the journal and its file, so the two agree. Transitions
    /// arrive on several threads at once, and a compaction between another's two steps lost or
    /// repeated that entry on disk.
    /// </summary>
    private readonly Lock _recordGate = new();

    private bool _countersDirty;
    private bool _disposed;

    public MainViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _settings = new Settings();
        _scheduler = new ProbeScheduler(_settings);

        _refreshTimer = dispatcher.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(RefreshMs);
        _refreshTimer.Tick += (_, _) => RefreshRows();

        _autosaveTimer = dispatcher.CreateTimer();
        _autosaveTimer.Interval = TimeSpan.FromMilliseconds(AutosaveMs);
        _autosaveTimer.Tick += (_, _) =>
        {
            SendSummaryIfDue();
            SaveCountersIfDirty();
            BackUpIfDue();
        };
    }

    /// <summary>
    /// Every row on the board, across all tabs. Persistence, counters and duplicate-name checks all
    /// work from this — filtering it to the selected tab would mean the next save wrote only the
    /// visible targets and silently deleted the rest.
    /// </summary>
    public ObservableCollection<TargetRow> Rows { get; } = [];

    /// <summary>The rows the board actually shows: those in the selected tab.</summary>
    public ObservableCollection<TargetRow> VisibleRows { get; } = [];

    public ObservableCollection<TabItem> Tabs { get; } = [];

    /// <summary>Tab definitions as they will be written back to the config.</summary>
    private List<TabConfig> _tabs = [];

    private string _selectedTab = TabConfig.DefaultName;

    /// <summary>
    /// The site registry: every physical location any target currently names, plus its
    /// abbreviation. No UI-facing wrapper the way tabs have <see cref="TabItem"/> — there is no
    /// visual strip for sites to appear in, only two board columns reading straight from a
    /// target's own <see cref="TargetConfig.Site"/> plus a lookup here for the abbreviation.
    /// </summary>
    private List<SiteConfig> _sites = [];

    /// <summary>Existing site names, for the target dialog's picker.</summary>
    public IReadOnlyList<SiteConfig> Sites => _sites;

    /// <summary>
    /// Free-text filter over name, IP and hostname.
    /// <para>
    /// A filter is a view over the board, never a change to it: filtered-out targets keep being
    /// probed, keep their counters, and still raise alerts. Anything else would turn a search box
    /// into a way to silently stop monitoring.
    /// </para>
    /// </summary>
    [ObservableProperty] public partial string FilterText { get; set; } = "";

    /// <summary>Status filter: 0 = all, 1 = problems only, 2 = OK only, 3 = paused/idle only.</summary>
    [ObservableProperty] public partial int StatusFilterIndex { get; set; }

    [ObservableProperty] public partial Visibility FilterActiveVisibility { get; private set; } = Visibility.Collapsed;

    partial void OnFilterTextChanged(string value) => RebuildVisibleRows();

    partial void OnStatusFilterIndexChanged(int value) => RebuildVisibleRows();

    /// <summary>True when this row passes the tab, text and status filters.</summary>
    private bool Passes(TargetRow row)
    {
        var tabConfig = _tabs.Find(t => string.Equals(t.Name, _selectedTab, StringComparison.OrdinalIgnoreCase));
        if (!BelongsToTab(row, tabConfig, _selectedTab)) return false;

        if (FilterText is { Length: > 0 } text)
        {
            var hit = row.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                      || row.Ip.Contains(text, StringComparison.OrdinalIgnoreCase)
                      || row.Hostname.Contains(text, StringComparison.OrdinalIgnoreCase);

            if (!hit) return false;
        }

        var status = row.Snapshot.Status;

        return StatusFilterIndex switch
        {
            // Degraded is a problem to someone looking for problems, even though it counts as up.
            // One behind a dead router is not working either, whoever is to blame.
            1 => status.IsFailure() || status is TargetStatus.Degraded or TargetStatus.Blocked,
            2 => status.IsHealthy(),
            3 => status is TargetStatus.Paused or TargetStatus.Suspended or TargetStatus.Unknown,
            _ => true,
        };
    }

    /// <summary>
    /// Whether a row shows on a given tab.
    /// <para>
    /// A tab with no tag or site filter set is a plain group: only its own members show, exactly
    /// as if tags and sites did not exist. The moment either filter is set, the tab stops being a
    /// membership list and becomes a saved view over the whole board — a "Critical" tab filtered
    /// to the <c>critical</c> tag shows every target carrying that tag, wherever its own
    /// <see cref="TargetConfig.Tab"/> actually points, not just the ones someone also remembered
    /// to move onto this tab by hand. That is a deliberate reversal of "filter narrows this tab's
    /// own membership" — a filtered tab is meant to answer "show me everything matching X",
    /// and restricting that to members-only defeats the point for anyone who tags things without
    /// also re-tabbing them.
    /// </para>
    /// </summary>
    private static bool BelongsToTab(TargetRow row, TabConfig? tabConfig, string tabName)
    {
        if (tabConfig is { } tc && (tc.SelectedTags.Count > 0 || tc.SelectedSites.Count > 0))
            return MatchesTagAndSiteFilter(row, tc);

        return string.Equals(TabConfig.Normalise(row.Target.Config.Tab), tabName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when a row satisfies both a tab's tag filter and its site filter — each is a
    /// no-op when empty, and the two are independent (a target must pass both when both are set).</summary>
    private static bool MatchesTagAndSiteFilter(TargetRow row, TabConfig tab)
    {
        if (tab.SelectedTags.Count > 0)
        {
            var tags = row.Target.Config.Tags;
            var matches = false;
            foreach (var tag in tab.SelectedTags)
                if (tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) { matches = true; break; }

            if (!matches) return false;
        }

        return tab.SelectedSites.Count == 0 ||
               tab.SelectedSites.Contains(row.Target.Config.Site, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The tab strip is hidden entirely until there is more than one group to choose.</summary>
    [ObservableProperty] public partial Visibility TabStripVisibility { get; private set; } = Visibility.Collapsed;

    [ObservableProperty] public partial string ConfigPath { get; private set; } = "";
    [ObservableProperty] public partial string StatusText { get; private set; } = "";

    /// <summary>
    /// Wall-clock time for the status bar. Updated from the existing refresh tick rather than a
    /// timer of its own — the setter is change-checked, so redundant ticks within the same second
    /// raise no notification and repaint nothing.
    /// </summary>
    [ObservableProperty] public partial string Clock { get; private set; } = "";
    /// <summary>Bell or crossed-out bell, from Segoe Fluent Icons. Driven by live mute state.</summary>
    [ObservableProperty] public partial string MuteGlyph { get; private set; } = "";

    [ObservableProperty] public partial string MuteTooltip { get; private set; } = "Mute desktop notifications";

    [ObservableProperty] public partial string BannerText { get; private set; } = "";
    [ObservableProperty] public partial bool BannerVisible { get; private set; }

    /// <summary>A board that did not load is an error with a way out, not a notice to dismiss.</summary>
    [ObservableProperty] public partial InfoBarSeverity BannerSeverity { get; private set; } = InfoBarSeverity.Warning;
    [ObservableProperty] public partial bool BannerClosable { get; private set; } = true;

    /// <summary>False when nothing the user adds or changes could be saved.</summary>
    [ObservableProperty] public partial bool BoardLoaded { get; private set; } = true;
    [ObservableProperty] public partial Visibility RetryVisibility { get; private set; } = Visibility.Collapsed;

    private void SetLoadFailed(bool failed)
    {
        // Cleared first, or the old message would be protected from being hidden.
        var was = _loadFailed;
        _loadFailed = failed;
        BannerSeverity = failed ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
        BannerClosable = !failed;
        BoardLoaded = !failed;
        RetryVisibility = failed ? Visibility.Visible : Visibility.Collapsed;
        if (was && !failed) HideBanner();
    }
    [ObservableProperty] public partial SortKey Sort { get; private set; } = SortKey.Name;
    [ObservableProperty] public partial bool SortDescending { get; private set; }

    public Settings Settings => _settings;
    public ColumnLayout Columns => ColumnLayout.Instance;

    /// <summary>Filename of the active config, for the caption. Full path lives in the tooltip.</summary>
    public string ConfigName => ConfigPath.Length == 0 ? "" : Path.GetFileName(ConfigPath);

    partial void OnConfigPathChanged(string value) => OnPropertyChanged(nameof(ConfigName));

    /// <summary>Raised on a target transition so the window can raise a toast.</summary>
    public event Action<StateTransition>? Transition;

    // ---------------------------------------------------------------- lifecycle

    /// <param name="alertsFrom">
    /// A board whose alert history comes along, for Save as. Copied once the old engine has stopped:
    /// before that an alert could still be sent, and would be sent again from the copy.
    /// </param>
    /// <param name="whileStopped">Runs once nothing is writing to the board's files any more.</param>
    public async Task LoadAsync(string configPath, string? alertsFrom = null, Action? whileStopped = null)
    {
        await StopEngineAsync().ConfigureAwait(true);
        whileStopped?.Invoke();

        if (alertsFrom is not null)
        {
            try { File.Copy(ConfigStore.AlertPathFor(alertsFrom), ConfigStore.AlertPathFor(configPath), overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* none kept, or not worth failing for */ }
        }

        ConfigPath = configPath;

        BoardConfig config;
        try
        {
            config = ConfigStore.Load(configPath);
            _alertSettings = config.Alerts;
            SetLoadFailed(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetLoadFailed(true);
            BannerText = $"Nothing is being monitored: {Path.GetFileName(configPath)} could not be read. "
                + $"Nothing will be saved over it. ({ex.Message})";
            BannerVisible = true;
            config = new BoardConfig(new Settings(), []);

            // Null, not the fallback defaults: a later autosave must preserve the alert section we
            // failed to read rather than overwrite it with blanks.
            _alertSettings = null;
        }

        _settings = config.Settings;

        var statePath = ConfigStore.StatePathFor(configPath);
        var counters = StateStore.Load(statePath);
        var history = StateStore.LoadHistory(statePath);
        var availability = StateStore.LoadAvailability(statePath);
        _summarySent = StateStore.LoadSummarySent(statePath);

        _scheduler = new ProbeScheduler(_settings);
        _scheduler.Transition += OnTransition;
        _scheduler.SuspendChanged += OnSuspendChanged;
        _scheduler.TraceCompleted += OnTraceCompleted;

        Rows.Clear();
        foreach (var targetConfig in config.Targets)
        {
            counters.TryGetValue(targetConfig.Name, out var saved);
            var target = new PingTarget(targetConfig, _settings, saved);

            // Restored before the row is built, so the sparkline and graph have something to draw
            // on the first frame rather than filling in over the next five minutes.
            if (history.TryGetValue(targetConfig.Name, out var samples)) target.RestoreHistory(samples);

            // Without this the 7- and 30-day figures would reset on every restart, which for a
            // number whose whole point is spanning weeks would make it meaningless.
            if (availability.TryGetValue(targetConfig.Name, out var log)) target.RestoreAvailability(log);

            _scheduler.AddTarget(target);
            Rows.Add(new TargetRow(target));
        }

        _log = _settings.LogEnabled ? new TransitionLog(ResolveLogPath()) : null;

        // Loaded before probing starts, so the outage window has the previous run's history the
        // first time it is opened rather than only after something new happens. This is also what
        // lets the "while you were away" banner span a restart: the journal it summarises used to
        // begin empty every launch, so an outage that happened while the app was closed left no
        // trace anywhere the user would ever see it.
        // Not for a board that failed to load: with no targets, every outage still running would be
        // written off as ended.
        _outages = _settings.OutageLogEnabled && !_loadFailed
            ? new OutageStore(ConfigStore.OutagePathFor(ConfigPath))
            : null;

        // Restored unconditionally — to nothing, when this board keeps no outage log. The journal
        // outlives the board it was filled by, so opening a second board with the log switched off
        // used to go on showing the first board's outages under the second one's name.
        Journal.Restore(_outages?.Load() ?? []);

        // Constructed unconditionally, even with every sink disabled: Enqueue is a cheap early
        // return in that case, and having the dispatcher already there means enabling a sink from
        // the settings dialog takes effect immediately instead of at the next config reload.
        _alerts = new AlertDispatcher(
            _alertSettings ?? new AlertSettings(),
            _loadFailed ? null : ConfigStore.AlertPathFor(ConfigPath));

        // Before the scheduler starts: tab state decides which targets are probed at all, and the
        // restored latches must be in place before the first result can be recorded — otherwise a
        // fast failure (a refused TCP connect, with FailuresBeforeDown=1) could announce a
        // still-down host a second time before its outage was re-armed.
        BuildTabs(config.Tabs);
        _sites = [.. config.Sites.Select(s => s.Clone())];

        // After BuildTabs, which is what decides whether each target is active.
        ResumeOpenOutages();

        _watcher = new SystemWatcher(_scheduler, _settings);
        _watcher.Start();

        _scheduler.Start();
        _refreshTimer.Start();
        _autosaveTimer.Start();

        ApplySort();
        RefreshRows();
        FitColumnsNow();
    }

    private string ResolveLogPath()
    {
        var configured = _settings.LogPath;
        if (Path.IsPathRooted(configured)) return configured;

        // A relative log path is resolved next to the config file, so a board you copy between
        // machines keeps its log alongside it.
        var dir = Path.GetDirectoryName(Path.GetFullPath(ConfigPath)) ?? AppPaths.DataDirectory;
        return Path.Combine(dir, configured);
    }

    private async Task StopEngineAsync()
    {
        _refreshTimer.Stop();
        _autosaveTimer.Stop();

        _watcher?.Dispose();
        _watcher = null;

        _scheduler.Transition -= OnTransition;
        _scheduler.SuspendChanged -= OnSuspendChanged;
        _scheduler.TraceCompleted -= OnTraceCompleted;
        await _scheduler.DisposeAsync().ConfigureAwait(true);

        // After the scheduler, so a transition raised during its drain is still queued, and the
        // dispatcher's own shutdown gets its brief window to flush it.
        if (_alerts is not null)
        {
            await _alerts.DisposeAsync().ConfigureAwait(true);
            _alerts = null;
        }

        _log?.Dispose();
        _log = null;

        // Nothing to flush: every transition was appended as it happened.
        _outages = null;
    }

    // ---------------------------------------------------------------- refresh

    /// <summary>
    /// Told by the window when the board goes out of sight or comes back. Hidden, the refresh
    /// drops to once a second and does only what the tray needs — the up/down tally, the alert
    /// health and the mute state behind its tooltip. Nothing about probing or alerting changes;
    /// this is purely the cost of drawing. Coming back refreshes everything at once, so the board
    /// is never shown stale.
    /// </summary>
    public void SetBoardVisible(bool visible)
    {
        if (_boardVisible == visible) return;
        _boardVisible = visible;

        _refreshTimer.Interval = TimeSpan.FromMilliseconds(visible ? RefreshMs : HiddenRefreshMs);

        if (visible && _refreshTimer.IsRunning)
        {
            RefreshRows();
            FitColumnsNow();
        }
    }

    private void RefreshRows()
    {
        if (_boardVisible)
        {
            foreach (var row in Rows) row.Refresh(_settings.CertWarnDays, row.Target.TimeoutMsFrom(_settings), _sites);
            RefreshOutageHistory();
        }

        var up = 0;
        var down = 0;
        var idle = 0;
        var degraded = 0;
        var blocked = 0;

        foreach (var row in Rows)
        {
            // Hidden, the row's snapshot is not being refreshed, so ask the engine directly.
            var status = _boardVisible ? row.Snapshot.Status : row.Target.Status;
            if (status == TargetStatus.Degraded) degraded++;
            if (status.IsOk()) up++;
            else if (status.IsFailure()) down++;
            else if (status == TargetStatus.Blocked) blocked++;
            else idle++;
        }

        Clock = DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture);

        // An alert sink that fails quietly is the worst state this app can be in: the board looks
        // healthy, and the user believes they will be told when it is not.
        var alertProblem = _alerts?.Outbox.Problem() is { } error
            ? " · ⚠ " + (error.Length > 60 ? error[..60] + "…" : error)
            : "";

        RefreshMuteState();

        if (_boardVisible)
        {
            RefreshTabs();
            RefreshStatusOrder();
            RefreshFilterMembership();
            FitColumnsIfDue();
        }

        // Shown for the same reason as the alert failure above: being muted is a state you must be
        // able to see, or you will trust a monitor that has been told to stay quiet.
        var muted = NotificationMute.Describe() is { } description ? " · 🔕 " + description : "";

        // A filter hides rows, so say so. Counts that silently describe a subset of the board are
        // how someone concludes everything is fine while looking at three of forty targets.
        var filtered = VisibleRows.Count != Rows.Count
            ? $" · showing {VisibleRows.Count} of {Rows.Count}"
            : "";

        // Labelled, not a bare percentage. Sitting beside "6 targets · 6 up · 0 down" an unlabelled
        // number reads as another statistic about the board rather than a display setting.
        var zoom = ColumnLayout.Instance.IsDefaultZoom
            ? ""
            : $" · zoom {ColumnLayout.Instance.ZoomLabel}";

        StatusText = _scheduler.IsSuspended
            ? $"Paused — {_scheduler.SuspendReason}"
            : $"{Rows.Count} targets · {up} up"
              + (degraded > 0 ? $" ({degraded} degraded)" : "")
              + $" · {down} down"
              + (blocked > 0 ? $" · {blocked} behind" : "")
              + (idle > 0 ? $" · {idle} idle" : "")
              + filtered
              + zoom
              + alertProblem
              + muted;

        // Re-sorting on a status-dependent key would make rows jump under the cursor at 4 Hz.
        // Sorting is applied on demand instead, when the user picks a column.
    }

    /// <summary>
    /// Recent transitions, so the window can report what happened while it was in the tray.
    /// </summary>
    public TransitionJournal Journal { get; } = new();

    /// <summary>Set from the transition thread when the journal gains an entry.</summary>
    private volatile bool _outageHistoryDirty = true;
    private long _outageHistoryAt;

    /// <summary>
    /// How often an expanded row's history is re-read with nothing new recorded: often enough for
    /// an ongoing outage's "so far" to move, rarely enough not to rebuild lists at the 4 Hz refresh.
    /// </summary>
    private const long OutageHistoryRefreshMs = 30_000;

    /// <summary>
    /// Pushes each expanded row its own outage history. Only expanded rows, and only when the
    /// journal changed, a row was just opened, or the periodic interval passed.
    /// </summary>
    private void RefreshOutageHistory()
    {
        var periodic = Environment.TickCount64 - _outageHistoryAt >= OutageHistoryRefreshMs;
        // Cleared before the journal is read, so a transition landing during this pass marks the
        // next one rather than being lost.
        var dirty = _outageHistoryDirty;
        if (dirty) _outageHistoryDirty = false;

        IReadOnlyList<Outage>? all = null;
        var now = DateTimeOffset.Now;

        foreach (var row in Rows)
        {
            if (!row.IsDetailOpen || !(dirty || periodic || row.OutagesStale)) continue;
            all ??= Journal.Outages(now);
            row.SetOutages(OutageHistory.ForTarget(all, row.Name), now);
        }

        if (dirty || periodic) _outageHistoryAt = Environment.TickCount64;
    }

    /// <summary>Recorded outages, newest first.</summary>
    public IReadOnlyList<Outage> Outages() => Journal.Outages(DateTimeOffset.Now);

    /// <summary>
    /// Forgets every recorded outage, on disk as well as in memory. The events CSV is deliberately
    /// left alone — it is the copy kept for evidence, and a button in the app should not be able to
    /// erase that.
    /// </summary>
    public void ClearOutages()
    {
        lock (_recordGate)
        {
            Journal.Clear();
            _outages?.Rewrite([]);
        }
        _outageHistoryDirty = true;
    }

    public string ExportOutages() => Export.Outages(Outages());

    public string ExportBoard() => Export.Board(_scheduler.Targets, DateTimeOffset.Now);

    public string ExportHistory() => Export.History(_scheduler.Targets);

    public string ExportHourly() => Export.Hourly(_scheduler.Targets, DateTimeOffset.Now);

    private void OnTransition(StateTransition transition)
    {
        _countersDirty = true;
        _log?.Write(transition);

        lock (_recordGate)
        {
            Journal.Add(transition);

            // Appended one line at a time rather than rewritten, so a power cut costs the last
            // transition instead of the whole file. Compaction happens when the file has grown past
            // twice what the journal can hold, which on a healthy board is never.
            if (_outages is { } store)
            {
                store.Append(transition);
                // SnapshotForPersist, not Snapshot: compaction must keep the open outages the ring has
                // already evicted, or the file loses on disk exactly what the pinned set protects in
                // memory.
                if (store.NeedsCompaction) store.Rewrite(Journal.SnapshotForPersist());
            }
        }

        _outageHistoryDirty = true;

        // Queued, not sent, and deliberately from this threadpool thread rather than the
        // dispatcher: an unreachable SMTP server blocks for its full TCP timeout, and putting that
        // on the UI thread would freeze the board every time the network it monitors goes down.
        _alerts?.Enqueue(transition, AddressOf(transition.TargetName));

        // Arrives on a threadpool thread; the toast and any UI work must hop to the dispatcher.
        _dispatcher.TryEnqueue(() => Transition?.Invoke(transition));
    }

    /// <summary>
    /// The address currently being probed for a target, for the alert payload.
    /// <para>
    /// Read from the scheduler rather than from <see cref="Rows"/>: this runs on a threadpool
    /// thread, and <see cref="ObservableCollection{T}"/> is not safe to touch off the UI thread.
    /// <see cref="ProbeScheduler.Targets"/> hands back a snapshot taken under its own lock.
    /// </para>
    /// </summary>
    private string AddressOf(string targetName)
    {
        foreach (var target in _scheduler.Targets)
            if (string.Equals(target.Config.Name, targetName, StringComparison.OrdinalIgnoreCase))
                return target.Snapshot().DisplayIp;

        return "";
    }

    /// <summary>
    /// A failure trace has finished. Arrives seconds after the transition that caused it, on a
    /// threadpool thread; the row already holds the result, so this only has to persist it.
    /// </summary>
    private void OnTraceCompleted(TraceResult trace) => _log?.WriteTrace(trace);

    private void OnSuspendChanged(bool suspended, string reason) =>
        _dispatcher.TryEnqueue(() =>
        {
            if (suspended)
            {
                ShowBanner($"Probing paused — {reason}. Counters are frozen.");
                return;
            }

            HideBanner();

            // The network is back, or the machine woke: what could not be sent probably can be now.
            _alerts?.Outbox.RetryNow();
        });

    /// <summary>
    /// Syncs the mute button to actual state. Called from the refresh tick as well as on click,
    /// so a timed mute that lapses on its own is reflected without any user action.
    /// </summary>
    public void RefreshMuteState()
    {
        var muted = NotificationMute.IsMuted;

        // RingerSilent / Ringer.
        MuteGlyph = muted ? "" : "";
        MuteTooltip = NotificationMute.Describe() ?? "Mute desktop notifications";
    }

    /// <summary>
    /// Runs a trace for one row on request. Returns null when the target has no resolved address.
    /// </summary>
    public Task<TraceResult?> TraceNowAsync(TargetRow row) => _scheduler.TraceNowAsync(row.Target);

    // ---------------------------------------------------------------- tabs

    /// <summary>Rebuilds the tab strip from the loaded configuration.</summary>
    private void BuildTabs(IReadOnlyList<TabConfig> tabs)
    {
        _tabs = tabs.Count > 0 ? [.. tabs.Select(t => t.Clone())] : [new TabConfig()];

        Tabs.Clear();
        foreach (var tab in _tabs)
            Tabs.Add(new TabItem(tab.Name)
            {
                IsEnabled = tab.Enabled,
                IsMuted = tab.Muted,
                HasFilter = tab.SelectedTags.Count > 0 || tab.SelectedSites.Count > 0,
            });

        if (!_tabs.Any(t => string.Equals(t.Name, _selectedTab, StringComparison.OrdinalIgnoreCase)))
            _selectedTab = _tabs[0].Name;

        // Establishes the initial tab context for column choices even before the user clicks
        // anything — SelectTab only fires on a later, different click, and the tab shown first
        // needs its own choices loaded (or the shared starting point) from the moment it appears.
        ColumnLayout.Instance.SwitchToTab(_selectedTab);

        ApplyTabStateToTargets();
        RebuildVisibleRows();
    }

    /// <summary>
    /// Pushes each tab's enabled state onto its targets. This is the only thing tab state does to
    /// the engine — nothing anywhere asks which tab is <em>selected</em>, because a background tab
    /// must keep being probed. A tab you are not looking at is exactly where an outage hides.
    /// </summary>
    private void ApplyTabStateToTargets()
    {
        foreach (var row in Rows)
        {
            var name = TabConfig.Normalise(row.Target.Config.Tab);
            var tab = _tabs.Find(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

            row.Target.TabEnabled = tab?.Enabled ?? true;
            row.Target.TabMuted = tab?.Muted ?? false;
        }
    }

    /// <summary>
    /// Raised either side of a change to <see cref="VisibleRows"/>, so the view can carry its
    /// selection across: a ListView deselects a row that is moved, exactly as if it were removed.
    /// </summary>
    public event Action? RowsRearranging;

    /// <inheritdoc cref="RowsRearranging"/>
    public event Action? RowsRearranged;

    private void RebuildVisibleRows()
    {
        // Changed in place, never cleared: clearing lost the selection and the scroll position, so
        // editing or pausing a host half-way down a long board jumped back to the top.
        var wanted = Rows.Where(Passes).ToList();
        var keep = wanted.ToHashSet();
        var rearranged = !wanted.SequenceEqual(VisibleRows);
        if (rearranged) RowsRearranging?.Invoke();

        for (var i = VisibleRows.Count - 1; i >= 0; i--)
            if (!keep.Contains(VisibleRows[i])) VisibleRows.RemoveAt(i);

        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < VisibleRows.Count && ReferenceEquals(VisibleRows[i], wanted[i])) continue;

            var current = VisibleRows.IndexOf(wanted[i]);
            if (current < 0) VisibleRows.Insert(i, wanted[i]);
            else VisibleRows.Move(current, i);
        }

        if (rearranged) RowsRearranged?.Invoke();

        TabStripVisibility = Tabs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        FilterActiveVisibility = FilterText.Length > 0 || StatusFilterIndex != 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// Re-applies the filters if — and only if — membership actually changed.
    /// <para>
    /// A status filter is live: rows join and leave it as targets fail and recover. But rebuilding
    /// the collection every tick would drop the user's selection and scroll position four times a
    /// second, so the set is compared first and the list is only touched when it really differs.
    /// </para>
    /// </summary>
    private void RefreshFilterMembership()
    {
        if (StatusFilterIndex == 0) return;      // only a status filter can change under us

        var changed = false;
        var index = 0;

        foreach (var row in Rows)
        {
            if (!Passes(row)) continue;

            if (index >= VisibleRows.Count || !ReferenceEquals(VisibleRows[index], row))
            {
                changed = true;
                break;
            }

            index++;
        }

        if (changed || index != VisibleRows.Count) RebuildVisibleRows();
    }

    /// <summary>The tab currently on screen, so a new target defaults to where the user is looking.</summary>
    public string SelectedTabName => _selectedTab;

    public void SelectTab(TabItem tab)
    {
        if (string.Equals(_selectedTab, tab.Name, StringComparison.OrdinalIgnoreCase)) return;

        _selectedTab = tab.Name;

        // Loads this tab's own column choices, capturing the one being left behind first — see
        // ColumnLayout.SwitchToTab.
        ColumnLayout.Instance.SwitchToTab(tab.Name);

        RebuildVisibleRows();
    }

    /// <summary>Switches a whole group of targets on or off, and persists the choice.</summary>
    public void SetTabEnabled(TabItem tab, bool enabled)
    {
        tab.IsEnabled = enabled;

        var config = _tabs.Find(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase));
        if (config is not null) config.Enabled = enabled;

        var wereActive = Rows.Where(r => r.Target.IsActive).ToList();
        ApplyTabStateToTargets();
        CloseOutagesForDeactivated(wereActive);

        SaveConfig();
    }

    /// <summary>
    /// Silences a group's alerts while it carries on being probed, and persists the choice.
    /// <para>
    /// Deliberately not the same as disabling it. Muting keeps the data, the history and the
    /// statistics and withholds only the interruption; switching the tab off would stop the probes
    /// and throw away the record of what those hosts did while you were not being told.
    /// </para>
    /// </summary>
    public void SetTabMuted(TabItem tab, bool muted)
    {
        tab.IsMuted = muted;

        var config = _tabs.Find(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase));
        if (config is not null) config.Muted = muted;

        ApplyTabStateToTargets();
        SaveConfig();
    }

    /// <summary>The tags a tab's filter is currently set to, for the filter picker to pre-check.</summary>
    public IReadOnlyList<string> GetTabTags(TabItem tab) =>
        _tabs.Find(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase))?.SelectedTags ?? [];

    /// <summary>
    /// Sets a tab's tag filter and persists the choice — see <see cref="TabConfig.SelectedTags"/>
    /// for what a non-empty filter does to what the tab shows. An empty list clears it.
    /// </summary>
    public void SetTabTags(TabItem tab, IReadOnlyList<string> tags)
    {
        var config = _tabs.Find(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase));
        if (config is not null) config.SelectedTags = [.. tags];

        tab.HasFilter = tags.Count > 0 || GetTabSites(tab).Count > 0;

        RebuildVisibleRows();
        SaveConfig();
    }

    /// <summary>The sites a tab's filter is currently set to, for the filter picker to pre-check.</summary>
    public IReadOnlyList<string> GetTabSites(TabItem tab) =>
        _tabs.Find(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase))?.SelectedSites ?? [];

    /// <summary>
    /// Sets a tab's site filter and persists the choice, independent of the tag filter — see
    /// <see cref="TabConfig.SelectedSites"/>. An empty list clears it.
    /// </summary>
    public void SetTabSites(TabItem tab, IReadOnlyList<string> sites)
    {
        var config = _tabs.Find(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase));
        if (config is not null) config.SelectedSites = [.. sites];

        tab.HasFilter = sites.Count > 0 || GetTabTags(tab).Count > 0;

        RebuildVisibleRows();
        SaveConfig();
    }

    /// <summary>
    /// Every tag currently in use across all targets, for the tag-filter picker — deduplicated
    /// case-insensitively but keeping the first spelling seen, same as <c>ConfigStore.ParseTags</c>,
    /// then sorted for a stable, scannable list.
    /// </summary>
    public IReadOnlyList<string> AllKnownTags
    {
        get
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();

            foreach (var row in Rows)
                foreach (var tag in row.Target.Config.Tags)
                    if (seen.Add(tag))
                        result.Add(tag);

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }
    }

    /// <summary>
    /// Creates a new, empty tab and selects it — the one way to start a tab before any target
    /// points at it, for the "+" on the tab strip. Every other path (<see cref="EnsureTab"/>) only
    /// ever creates a tab as a side effect of a target naming one. Returns why it could not be
    /// done, or null on success.
    /// </summary>
    public string? CreateTab(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return "Enter a name.";

        if (_tabs.Any(t => string.Equals(t.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
            return $"A tab named “{trimmed}” already exists.";

        _tabs.Add(new TabConfig { Name = trimmed, Order = _tabs.Count });
        var newTab = new TabItem(trimmed);
        Tabs.Add(newTab);

        SelectTab(newTab);
        RefreshTabs();
        SaveConfig();
        return null;
    }

    /// <summary>
    /// Moves a tab one place left (<paramref name="delta"/> -1) or right (+1) in the strip, and
    /// persists the new order. A no-op at either end rather than wrapping — nudging the leftmost
    /// tab left should do nothing, not silently jump it to the far right.
    /// <para>
    /// Reordering <see cref="Tabs"/> is enough on its own to move the tab visually; <see cref="_tabs"/>
    /// is reordered too only so <see cref="SaveConfig"/> persists positions that match what is on
    /// screen — <c>ConfigStore.WriteTabs</c> derives each tab's stored <see cref="TabConfig.Order"/>
    /// from list position at save time rather than trusting a stale value carried in the object.
    /// </para>
    /// </summary>
    public void MoveTab(TabItem tab, int delta)
    {
        var uiIndex = Tabs.IndexOf(tab);
        var newUiIndex = uiIndex + delta;
        if (uiIndex < 0 || newUiIndex < 0 || newUiIndex >= Tabs.Count) return;

        Tabs.Move(uiIndex, newUiIndex);

        var configIndex = _tabs.FindIndex(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase));
        if (configIndex >= 0)
        {
            var config = _tabs[configIndex];
            _tabs.RemoveAt(configIndex);
            _tabs.Insert(configIndex + delta, config);
        }

        SaveConfig();
    }

    /// <summary>
    /// Renames a tab and repoints every target that belonged to it, or returns why it could not be
    /// done. Null means it succeeded.
    /// <para>
    /// A tab is identified to callers by the <see cref="TabItem"/> they already have rather than by
    /// name, so the rename dialog cannot race a name that changed under it between opening and
    /// confirming.
    /// </para>
    /// </summary>
    public string? RenameTab(TabItem tab, string newName)
    {
        var trimmed = newName.Trim();
        if (trimmed.Length == 0) return "Enter a name.";

        // TabConfig.Normalise hard-codes "General" as where an ungrouped target lands. Renaming
        // this specific tab away would not make it disappear — the next target left with a blank
        // Tab value would simply resurrect an empty one under the old name, while the hosts that
        // used to be there now sit under a name nothing defaults to. Refusing is simpler and more
        // honest than a rename that quietly does not do what it says.
        if (tab.IsDefaultTab)
            return "The General tab can't be renamed — it's where ungrouped targets are kept.";

        // Typing the same name back (or only changing its case, which nothing else here treats as
        // meaningfully different) is not an error — it is closing the dialog having decided not to
        // change anything.
        if (string.Equals(trimmed, tab.Name, StringComparison.Ordinal)) return null;

        var collision = _tabs.Any(t =>
            !string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.Name, trimmed, StringComparison.OrdinalIgnoreCase));

        if (collision) return $"A tab named “{trimmed}” already exists.";

        var config = _tabs.Find(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase));
        if (config is not null) config.Name = trimmed;

        var oldName = tab.Name;
        tab.Name = trimmed;

        RepointTargets(oldName, trimmed);
        ColumnLayout.Instance.RenameTab(oldName, trimmed);

        if (string.Equals(_selectedTab, oldName, StringComparison.OrdinalIgnoreCase))
            _selectedTab = trimmed;

        RefreshTabs();
        RebuildVisibleRows();
        SaveConfig();
        return null;
    }

    /// <summary>
    /// Deletes a tab, moving every target that belonged to it back to General rather than deleting
    /// them along with it — losing a grouping is not the same as losing the hosts in it, and a
    /// "delete tab" action must never be a surprise way to stop monitoring something. Returns why it
    /// could not be done, or null on success.
    /// </summary>
    public string? DeleteTab(TabItem tab)
    {
        if (tab.IsDefaultTab)
            return "The General tab can't be deleted — it's where ungrouped targets are kept.";

        var config = _tabs.Find(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase));
        if (config is not null) _tabs.Remove(config);
        Tabs.Remove(tab);

        // The board may have no General tab: every host can have been filed under a tab of its own.
        // Its hosts were then moved to a tab that was not in the strip, and with one other tab left
        // the strip hid itself, so that tab's hosts could not be reached either.
        if (_tabs.Count == 0 || Rows.Any(r => string.Equals(
                TabConfig.Normalise(r.Target.Config.Tab), tab.Name, StringComparison.OrdinalIgnoreCase)))
        {
            EnsureTab(TabConfig.DefaultName);
        }

        RepointTargets(tab.Name, "");
        ColumnLayout.Instance.DeleteTab(tab.Name, TabConfig.DefaultName);

        if (string.Equals(_selectedTab, tab.Name, StringComparison.OrdinalIgnoreCase))
        {
            _selectedTab = _tabs.Any(t => string.Equals(t.Name, TabConfig.DefaultName, StringComparison.OrdinalIgnoreCase))
                ? TabConfig.DefaultName : _tabs[0].Name;
            ColumnLayout.Instance.SwitchToTab(_selectedTab);
        }

        // Rows land in General, which may itself be switched off.
        var wereActive = Rows.Where(r => r.Target.IsActive).ToList();
        ApplyTabStateToTargets();
        CloseOutagesForDeactivated(wereActive);

        RefreshTabs();
        RebuildVisibleRows();
        SaveConfig();
        return null;
    }

    /// <summary>
    /// Moves every target in <paramref name="fromTab"/> onto <paramref name="toTab"/>, via each
    /// target's own <see cref="PingTarget.UpdateConfig"/> rather than the view model's public
    /// <see cref="UpdateTarget"/> — that path calls <see cref="EnsureTab"/> and saves once per
    /// target, both wrong here: no new tab is being introduced, and this can move many targets at
    /// once, which must persist as one write rather than one per target.
    /// </summary>
    private void RepointTargets(string fromTab, string toTab)
    {
        foreach (var row in Rows)
        {
            if (!string.Equals(TabConfig.Normalise(row.Target.Config.Tab), fromTab, StringComparison.OrdinalIgnoreCase))
                continue;

            var updated = row.Target.Config.Clone();
            updated.Tab = toTab;
            row.Target.UpdateConfig(updated);
            row.Refresh(_settings.CertWarnDays, row.Target.TimeoutMsFrom(_settings), _sites);
        }
    }

    /// <summary>
    /// Refreshes each tab's tally. Called from the render tick, like everything else.
    /// <para>
    /// Uses <see cref="BelongsToTab"/> rather than raw <see cref="TargetConfig.Tab"/> membership,
    /// so a filtered tab's badge counts what it actually shows — a "Critical" tab pulling in
    /// tagged targets from elsewhere on the board should say so on its own label, not report 0
    /// while quietly showing several.
    /// </para>
    /// </summary>
    private void RefreshTabs()
    {
        foreach (var tab in Tabs)
        {
            var total = 0;
            var down = 0;
            var config = _tabs.Find(t => string.Equals(t.Name, tab.Name, StringComparison.OrdinalIgnoreCase));

            foreach (var row in Rows)
            {
                if (!BelongsToTab(row, config, tab.Name)) continue;

                total++;
                if (row.Snapshot.Status.IsFailure()) down++;
            }

            tab.Update(total, down, string.Equals(tab.Name, _selectedTab, StringComparison.OrdinalIgnoreCase));
        }
    }

    // ---------------------------------------------------------------- column auto-fit

    private readonly ColumnFitter _fitter = new();
    private long _nextFitTick;

    /// <summary>
    /// How often the fit is recomputed. Measuring every row on every 4 Hz tick would be wasted
    /// work, and — more to the point — columns that re-measure continuously twitch as the latency
    /// digits change. Two seconds tracks a genuine change in shape without the board moving under
    /// the cursor.
    /// </summary>
    private const int FitIntervalMs = 2000;

    /// <summary>Recomputes column widths now, ignoring the throttle. Used after a structural change.</summary>
    public void FitColumnsNow()
    {
        if (!ColumnLayout.Instance.AutoFit) return;

        _nextFitTick = Environment.TickCount64 + FitIntervalMs;

        var layout = ColumnLayout.Instance;
        ColumnLayout.Instance.ApplyFit(_fitter.Measure(Rows, layout.CellFontSize, layout.HeaderFontSize, BoardFont));
    }

    private void FitColumnsIfDue()
    {
        if (!ColumnLayout.Instance.AutoFit) return;

        var now = Environment.TickCount64;
        if (now < _nextFitTick) return;

        _nextFitTick = now + FitIntervalMs;

        var layout = ColumnLayout.Instance;
        layout.ApplyFit(_fitter.Measure(Rows, layout.CellFontSize, layout.HeaderFontSize, BoardFont));
    }

    /// <summary>
    /// Face the board is currently rendered in, so measurement matches what is drawn. Null means
    /// the inherited default; the Matrix theme swaps it for a monospaced family.
    /// </summary>
    public Microsoft.UI.Xaml.Media.FontFamily? BoardFont { get; set; }

    /// <summary>Asks every row to re-resolve its status brush after a palette change.</summary>
    public void RefreshStatusBrushes()
    {
        foreach (var row in Rows) row.RefreshStatusBrush();
    }

    public void ShowBanner(string text) => ShowBanner(text, InfoBarSeverity.Warning);

    public void ShowBanner(string text, InfoBarSeverity severity)
    {
        // Nothing else matters as much as a board that is not being monitored.
        if (_loadFailed) return;

        BannerSeverity = severity;
        BannerText = text;
        BannerVisible = true;
    }

    public void HideBanner()
    {
        if (_loadFailed) return;

        BannerVisible = false;
        BannerText = "";
    }

    // ---------------------------------------------------------------- sorting

    public void SortBy(SortKey key)
    {
        if (Sort == key) SortDescending = !SortDescending;
        else { Sort = key; SortDescending = false; }

        ApplySort();
    }

    /// <summary>
    /// Keeps a board sorted by status in order as hosts fail and recover. Sorted only when asked,
    /// it went stale: a host that had gone down stayed below healthy ones until the heading was
    /// clicked again. Limited to once every few seconds so a flapping host does not make rows jump,
    /// and held while the pointer is moving over the board, or a click lands on the wrong host.
    /// </summary>
    private void RefreshStatusOrder()
    {
        if (Sort != SortKey.Status || Environment.TickCount64 - _sortedAtTick < 3000) return;

        for (var i = 1; i < Rows.Count; i++)
        {
            var step = Rows[i].Snapshot.Status.SortRank() - Rows[i - 1].Snapshot.Status.SortRank();
            if (SortDescending ? step <= 0 : step >= 0) continue;
            if (IsPopupOpen?.Invoke() != true) ApplySort();
            return;
        }
    }

    /// <summary>
    /// Set by the view: true while a menu, a drop-down or a dialog is open. Moving a row closes any
    /// drop-down in it, before the user has chosen.
    /// </summary>
    public Func<bool>? IsPopupOpen { get; set; }

    /// <summary>Someone is aiming at a row: leave the order alone for the next few seconds.</summary>
    public void HoldStatusOrder() => _sortedAtTick = Environment.TickCount64;

    private void ApplySort()
    {
        _sortedAtTick = Environment.TickCount64;
        var ordered = Rows.ToList();

        Comparison<TargetRow> compare = Sort switch
        {
            SortKey.Status => (a, b) => Rank(a).CompareTo(Rank(b)),
            SortKey.Ip => (a, b) => CompareIp(a.Snapshot.DisplayIp, b.Snapshot.DisplayIp),
            SortKey.Hostname => (a, b) => string.Compare(a.Hostname, b.Hostname, StringComparison.OrdinalIgnoreCase),
            SortKey.Rtt => (a, b) => a.Snapshot.LastRttMs.CompareTo(b.Snapshot.LastRttMs),
            SortKey.Loss => (a, b) => a.Snapshot.Stats.LossPercent.CompareTo(b.Snapshot.Stats.LossPercent),
            SortKey.LastOk => (a, b) => Nullable.Compare(a.Snapshot.LastOk, b.Snapshot.LastOk),
            SortKey.LastNok => (a, b) => Nullable.Compare(a.Snapshot.LastNok, b.Snapshot.LastNok),
            SortKey.Cumulative => (a, b) => a.Snapshot.NokCount.CompareTo(b.Snapshot.NokCount),
            SortKey.Uptime => (a, b) => a.Target.Counters.UptimePercent.CompareTo(b.Target.Counters.UptimePercent),
            _ => (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
        };

        // By name among equals, so a board that re-sorts itself does not shuffle them.
        ordered.Sort((a, b) => compare(a, b) is var order && order != 0
            ? order
            : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        if (SortDescending) ordered.Reverse();

        // Move rather than clear-and-refill, which would lose the scroll position and rebuild
        // every container.
        for (var target = 0; target < ordered.Count; target++)
        {
            var current = Rows.IndexOf(ordered[target]);
            if (current != target) Rows.Move(current, target);
        }

        // The visible list takes its order from Rows, so it has to follow a re-sort.
        RebuildVisibleRows();

        // Sorting by status puts what is broken at the top, which is the only ordering that
        // matters when something is wrong.
        static int Rank(TargetRow row) => row.Snapshot.Status.SortRank();
    }

    /// <summary>Orders addresses numerically, so .9 sorts before .10 rather than after it.</summary>
    private static int CompareIp(string a, string b)
    {
        var okA = System.Net.IPAddress.TryParse(a, out var ipA);
        var okB = System.Net.IPAddress.TryParse(b, out var ipB);

        if (!okA || !okB) return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);

        var bytesA = ipA!.GetAddressBytes();
        var bytesB = ipB!.GetAddressBytes();
        if (bytesA.Length != bytesB.Length) return bytesA.Length.CompareTo(bytesB.Length);

        for (var i = 0; i < bytesA.Length; i++)
            if (bytesA[i] != bytesB[i])
                return bytesA[i].CompareTo(bytesB[i]);

        return 0;
    }

    // ---------------------------------------------------------------- mutation

    public bool NameExists(string name, TargetRow? except = null) =>
        Rows.Any(r => r != except && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    public void AddTarget(TargetConfig config)
    {
        // A target added into a tab that does not exist yet brings that tab into being, so the new
        // host is reachable rather than orphaned behind a tab nobody can select.
        EnsureTab(config.Tab);
        UpsertSite(config.Site, null);

        var target = new PingTarget(config, _settings);
        _scheduler.AddTarget(target);
        Rows.Add(new TargetRow(target));

        ApplyTabStateToTargets();
        SaveConfig();
        ApplySort();
    }

    /// <summary>
    /// Adds several targets at once, skipping any whose name or address is already on the board.
    /// <para>
    /// One save and one re-sort at the end rather than per target: adding a catalogue category is
    /// forty writes of the config file otherwise, each one rewriting the whole thing.
    /// </para>
    /// </summary>
    /// <returns>How many were actually added, so the caller can say what happened.</returns>
    public int AddTargets(IEnumerable<TargetConfig> configs)
    {
        var added = 0;

        foreach (var config in configs)
        {
            if (NameExists(config.Name)) continue;
            if (Rows.Any(r => string.Equals(r.Target.Config.Address, config.Address, StringComparison.OrdinalIgnoreCase)))
                continue;

            EnsureTab(config.Tab);
            UpsertSite(config.Site, null);

            var target = new PingTarget(config, _settings);
            _scheduler.AddTarget(target);
            Rows.Add(new TargetRow(target));
            added++;
        }

        if (added == 0) return 0;

        ApplyTabStateToTargets();
        SaveConfig();
        ApplySort();
        FitColumnsNow();

        return added;
    }

    /// <summary>Adds a tab for <paramref name="name"/> if the board does not have one already.</summary>
    private void EnsureTab(string? name)
    {
        var normalised = TabConfig.Normalise(name);
        if (_tabs.Any(t => string.Equals(t.Name, normalised, StringComparison.OrdinalIgnoreCase))) return;

        _tabs.Add(new TabConfig { Name = normalised, Order = _tabs.Count });
        Tabs.Add(new TabItem(normalised));
    }

    /// <summary>
    /// Registers a site if the board does not have one already, and updates its abbreviation when
    /// the caller supplies one.
    /// <para>
    /// Unlike <see cref="EnsureTab"/>, a blank name is a no-op rather than falling back to a default
    /// — "no site" is a normal, common state with nothing to ensure. And unlike Tab, this can also
    /// <em>update</em> an existing entry: <paramref name="abbreviation"/> is null from every caller
    /// that only knows a target's site by name (mirroring EnsureTab's bare registration, so a site
    /// always has a registry entry the moment anything names it, whichever path added the target)
    /// and non-null only from the target dialog, which is the one place a user actually sets or
    /// changes what a site abbreviates to. Whatever the dialog sends replaces the stored value
    /// outright — no hidden "leave it alone if blank" — matching how every other field here works:
    /// what you see in the box when you save is what gets stored.
    /// </para>
    /// </summary>
    private void UpsertSite(string? name, string? abbreviation)
    {
        var trimmedName = name?.Trim() ?? "";
        if (trimmedName.Length == 0) return;

        var existing = _sites.Find(s => string.Equals(s.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (abbreviation is not null) existing.Abbreviation = abbreviation.Trim();
            return;
        }

        _sites.Add(new SiteConfig { Name = trimmedName, Abbreviation = abbreviation?.Trim() ?? "" });
    }

    /// <summary>
    /// Sets a site's abbreviation directly, for the target dialog to call alongside saving a target
    /// — see <see cref="UpsertSite"/> for the exact contract.
    /// </summary>
    public void SetSiteAbbreviation(string? siteName, string? abbreviation) => UpsertSite(siteName, abbreviation);

    public void UpdateTarget(TargetRow row, TargetConfig config)
    {
        EnsureTab(config.Tab);
        UpsertSite(config.Site, null);

        var oldName = row.Target.Config.Name;
        var wasActive = row.Target.IsActive;

        row.Target.UpdateConfig(config);
        row.Refresh(_settings.CertWarnDays, row.Target.TimeoutMsFrom(_settings), _sites);

        ApplyTabStateToTargets();

        // A renamed host is the same host: its history, and an outage still running, go with it.
        if (!string.Equals(oldName, config.Name, StringComparison.Ordinal))
        {
            RenameOutages(oldName, config.Name);
            RepointBehind(oldName, config.Name);
        }

        _scheduler.RelinkDependencies();

        // Paused, or moved into a switched-off tab: no probe will ever record a recovery, so an open
        // outage is closed now.
        if (wasActive && !row.Target.IsActive) CloseOutagesFor(config.Name);

        SaveConfig();
        ApplySort();
    }

    /// <summary>
    /// Carries outages that were open when the previous run ended into this one: a target still
    /// being watched gets its latch back, so its next good reply closes the outage and a reply
    /// that is still failing does not announce it again; one that is gone or inactive has the
    /// outage ended, since nothing will ever record its recovery. See
    /// <see cref="PingTarget.RestoreOpenOutage"/>.
    /// </summary>
    private void ResumeOpenOutages()
    {
        var now = DateTimeOffset.Now;

        // From a backup: how those ended is not known, only that they were running when it was made.
        // Resumed, the first reply would announce a recovery "after five days".
        if (_restoredFrom is { } taken)
        {
            _restoredFrom = null;
            foreach (var open in Journal.OpenOutages()) CloseOutagesFor(open.TargetName, taken);
        }

        foreach (var open in Journal.OpenOutages())
        {
            var target = Rows.FirstOrDefault(r => string.Equals(
                r.Target.Config.Name, open.TargetName, StringComparison.OrdinalIgnoreCase))?.Target;

            if (target is { IsActive: true }) target.RestoreOpenOutage(open.Kind, open.When, now);
            else CloseOutagesFor(open.TargetName);
        }
    }

    /// <summary>
    /// Ends any outage still open for a target the board is about to stop watching, in memory and
    /// in the outage file — see <see cref="TransitionJournal.CloseOpen"/>.
    /// </summary>
    private void CloseOutagesFor(string targetName, DateTimeOffset? endedAt = null)
    {
        _alerts?.Forget(targetName);

        lock (_recordGate)
        {
            var closing = Journal.CloseOpen(targetName, endedAt ?? DateTimeOffset.Now);
            if (_outages is not null)
                foreach (var transition in closing) _outages.Append(transition);
        }

        _outageHistoryDirty = true;
    }

    private void RenameOutages(string from, string to)
    {
        _alerts?.Rename(from, to);

        lock (_recordGate)
        {
            Journal.Rename(from, to);
            _outages?.Rewrite(Journal.SnapshotForPersist());
        }

        _outageHistoryDirty = true;
    }

    /// <summary>
    /// Joins the outage file again after the log was switched off and back on.
    /// <para>
    /// Neither side is complete: the file misses whatever happened while the log was off, and a
    /// board started with it off has never read the file. Appending to the file as it stood left a
    /// host that had recovered in between open for good, and the next launch announced a recovery
    /// that was days old. Anything still open that its target is not actually in is ended here.
    /// </para>
    /// </summary>
    private OutageStore RejoinOutageLog()
    {
        var store = new OutageStore(ConfigStore.OutagePathFor(ConfigPath));

        lock (_recordGate)
        {
            Journal.Restore(TransitionJournal.Merge(store.Load(), Journal.SnapshotForPersist()));

            foreach (var open in Journal.OpenOutages())
            {
                var row = Rows.FirstOrDefault(r => string.Equals(r.Name, open.TargetName, StringComparison.OrdinalIgnoreCase));
                if (row?.Target.HasAnnounced(open.Kind) != true) Journal.CloseOpen(open.TargetName, DateTimeOffset.Now, open.Kind);
            }

            store.Rewrite(Journal.SnapshotForPersist());
        }

        _outageHistoryDirty = true;
        return store;
    }

    /// <summary>Closes outages for every target that was being probed and no longer is.</summary>
    private void CloseOutagesForDeactivated(IEnumerable<TargetRow> wereActive)
    {
        foreach (var row in wereActive)
            if (!row.Target.IsActive)
                CloseOutagesFor(row.Name);
    }

    public void RemoveTarget(TargetRow row)
    {
        Rows.Remove(row);
        VisibleRows.Remove(row);
        _scheduler.RemoveTarget(row.Target);

        // After the target is retired, so a probe still in flight cannot open an outage behind this.
        CloseOutagesFor(row.Name);

        // Nothing is behind a target that is gone. Left alone, the name would quietly take effect
        // again if another target were ever given it.
        RepointBehind(row.Name, "");
        _scheduler.RelinkDependencies();
        SaveConfig();
    }

    /// <summary>Follows a target's new name in everything behind it.</summary>
    private void RepointBehind(string from, string to)
    {
        foreach (var row in Rows)
        {
            if (!string.Equals(row.Target.Config.Behind, from, StringComparison.OrdinalIgnoreCase)) continue;
            var config = row.Target.Config.Clone();
            config.Behind = to;
            row.Target.UpdateConfig(config);
        }
    }

    /// <summary>Puts targets behind another one, or behind nothing when the name is empty.</summary>
    public void SetBehind(IReadOnlyList<TargetRow> rows, string behind)
    {
        foreach (var row in rows)
        {
            var config = row.Target.Config.Clone();
            config.Behind = behind;
            row.Target.UpdateConfig(config);
        }

        _scheduler.RelinkDependencies();
        SaveConfig();
    }

    /// <summary>
    /// Pauses or resumes, rather than toggling, so a menu acting on a mixed selection leaves every
    /// row in the state its label promised.
    /// </summary>
    public void SetPaused(TargetRow row, bool paused)
    {
        if (row.Target.Config.Enabled == !paused) return;
        TogglePaused(row);
    }

    public void TogglePaused(TargetRow row)
    {
        var config = row.Target.Config.Clone();
        config.Enabled = !config.Enabled;
        UpdateTarget(row, config);
    }

    public void ResetStats(TargetRow? row = null)
    {
        // A reset clears each target's "already announced" latches, so any outage still open for
        // it is ended first — otherwise nothing would ever record its recovery, and a host still
        // down would be announced a second time.
        TargetRow[] reset = row is not null ? [row] : [.. Rows];
        foreach (var r in reset)
        {
            CloseOutagesFor(r.Target.Config.Name);
            r.Target.ResetStats();
        }

        _countersDirty = true;
        SaveCountersIfDirty();
        RefreshRows();
    }

    public void ApplySettings(Settings settings)
    {
        settings.Validate();
        _settings = settings;
        _scheduler.ApplySettings(settings);
        _watcher?.ApplySettings(settings);

        _log?.Dispose();
        _log = settings.LogEnabled ? new TransitionLog(ResolveLogPath()) : null;

        _outages = settings.OutageLogEnabled ? _outages ?? RejoinOutageLog() : null;

        SaveConfig();
    }

    /// <summary>Alert configuration for the settings dialog to edit.</summary>
    public AlertSettings AlertSettings => (_alertSettings ??= new AlertSettings()).Clone();

    public void ApplyAlertSettings(AlertSettings alerts)
    {
        alerts.Validate();
        _alertSettings = alerts;
        _alerts?.ApplySettings(alerts);
        SaveConfig();
    }

    /// <summary>
    /// Sends one alert now and reports what happened, for a Test button. Returns null on success.
    /// </summary>
    public Task<string?> SendTestAlertAsync(AlertSettings alerts, CancellationToken ct) =>
        _alerts?.SendTestAsync(alerts, ct) ?? Task.FromResult<string?>("the engine is not running");

    /// <summary>Sends a weekly summary now, for the button in the settings. Returns null on success.</summary>
    public Task<string?> SendSummaryNowAsync(AlertSettings alerts, CancellationToken ct) =>
        _alerts?.SendTestAsync(alerts, ct, BuildSummary(DateTimeOffset.Now))
        ?? Task.FromResult<string?>("the engine is not running");

    private AlertPayload BuildSummary(DateTimeOffset now)
    {
        // The journal holds a fixed number of transitions, and only this run's without the outage log.
        var kept = Journal.Snapshot();
        var partial = _outages is null
            || (kept.Count >= TransitionJournal.Capacity && kept[0].When > now.AddDays(-7));

        return WeeklySummary.Build(
            Rows.Select(r => (r.Target.Config.Name, r.Target.Availability)).ToList(), Journal.Outages(now), partial, now);
    }

    private void SendSummaryIfDue()
    {
        if (_loadFailed || _alerts is null) return;

        var now = DateTimeOffset.Now;
        if (_alertSettings is not { WeeklySummary: true, AnyEnabled: true } alerts)
        {
            _summarySent = null;
            return;
        }

        // Just switched on: the first one goes at the next time chosen, not at once for one gone by.
        if (_summarySent is not { } last)
        {
            _summarySent = WeeklySummary.SwitchedOn(now);
            SaveCounters();
            return;
        }

        if (!WeeklySummary.IsDue(last, now, alerts.WeeklySummaryDay, alerts.WeeklySummaryHour)) return;

        _alerts.EnqueueSummary(BuildSummary(now));
        _summarySent = now;
        SaveCounters();
    }

    /// <summary>Every webhook and email alert on record, newest first.</summary>
    public IReadOnlyList<AlertRecord> AlertHistory() => _alerts?.Outbox.Snapshot() ?? [];

    /// <summary>Changes whenever <see cref="AlertHistory"/> does.</summary>
    public int AlertHistoryVersion => _alerts?.Outbox.Version ?? 0;

    public DateTimeOffset? NextAlertTry(AlertChannel channel) => _alerts?.Outbox.NextTry(channel);

    public bool AnyAlertSink => _alertSettings?.AnyEnabled == true;

    public void RetryAlerts() => _alerts?.Outbox.RetryNow(failedToo: true);

    public void ClearAlertHistory() => _alerts?.Outbox.ClearFinished();

    // ---------------------------------------------------------------- persistence

    public void SaveConfig()
    {
        if (ConfigPath.Length == 0) return;

        // The banner is already saying so, and stays until a board loads.
        if (_loadFailed) return;

        try
        {
            ConfigStore.Save(
                ConfigPath, _settings, Rows.Select(r => r.Target.Config), _alertSettings, _tabs, _sites);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowBanner($"Could not save config — {ex.Message}");
        }
    }

    /// <summary>
    /// Writes the whole board to a new file and switches to it: settings, targets, alert sinks,
    /// tabs and sites, with the counters, history and outage log carried alongside.
    /// <para>
    /// This used to pass only settings and targets, and <see cref="ConfigStore.Save"/> reads null
    /// as "keep whatever the destination file already has" — which for a new file is nothing. So
    /// "Save config as" quietly produced a board with alerting switched off, every tab reset to
    /// enabled and unmuted in alphabetical order, tag and site filters gone, and site
    /// abbreviations blank; the copy then became the active board.
    /// </para>
    /// </summary>
    public async Task SaveConfigAsAsync(string path)
    {
        ConfigStore.Save(path, _settings, Rows.Select(r => r.Target.Config), _alertSettings, _tabs, _sites);
        StateStore.Save(ConfigStore.StatePathFor(path), Rows.Select(r => r.Target), _summarySent);

        if (_settings.OutageLogEnabled)
            new OutageStore(ConfigStore.OutagePathFor(path)).Rewrite(Journal.SnapshotForPersist());

        SaveCounters();

        var from = Path.GetFullPath(ConfigPath);
        await LoadAsync(path, string.Equals(from, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ? null : from);
    }

    private void SaveCountersIfDirty()
    {
        // Counters change on every probe but are only worth writing periodically. Skipping the
        // write when nothing has transitioned keeps an idle board completely silent on disk.
        //
        // Read from the engine rather than the rows' snapshots, which are not refreshed while the
        // window is hidden — a board started minimized would otherwise look forever empty here.
        if (!_countersDirty && !Rows.Any(r => r.Target.Counters.Total > 0)) return;
        SaveCounters();
    }

    public void SaveCounters()
    {
        if (ConfigPath.Length == 0 || _loadFailed) return;

        try
        {
            StateStore.Save(ConfigStore.StatePathFor(ConfigPath), Rows.Select(r => r.Target), _summarySent);
            _countersDirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowBanner($"Could not save counters — {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- backups

    /// <summary>When the backup being loaded was made. Null at any other time.</summary>
    private DateTimeOffset? _restoredFrom;

    /// <summary>The board and day last found to have a backup, so the folder is not read every minute.</summary>
    private (string Path, DateTime Day) _backedUp;
    private DateTime _nextBackupTry;

    public IReadOnlyList<BackupInfo> Backups() => BoardBackup.List(ConfigPath);

    public async Task BackUpNowAsync()
    {
        if (_loadFailed) throw new IOException("the board has not been loaded.");
        SaveCounters();
        var (path, files) = (ConfigPath, BoardBackup.Read(ConfigPath));
        await Task.Run(() => BoardBackup.Write(path, files, BackupKind.Manual, DateTime.Now));
    }

    /// <summary>The daily copy: once a day, a minute or so after the first chance.</summary>
    private async void BackUpIfDue()
    {
        var now = DateTime.Now;
        if (_loadFailed || ConfigPath.Length == 0 || now < _nextBackupTry || _backedUp == (ConfigPath, now.Date)) return;

        var path = ConfigPath;
        _nextBackupTry = now.AddMinutes(5);      // also keeps a slow one from being started twice

        try
        {
            if (BoardBackup.IsDue(path, now))
            {
                var files = BoardBackup.Read(path);
                await Task.Run(() => BoardBackup.Write(path, files, BackupKind.Daily, now));
            }

            _backedUp = (path, now.Date);
            _nextBackupTry = default;
        }
        catch (Exception ex)
        {
            // Every few hours: a folder that cannot be written to is worth knowing about, not nagging.
            _nextBackupTry = now.AddHours(6);
            if (ex is not (IOException or UnauthorizedAccessException)) CrashLog.Write(ex);
            ShowBanner($"Could not make today's backup — {ex.Message}");
        }
    }

    /// <summary>
    /// Replaces the board with a backup of it, after making one of the board as it is. Throws, with
    /// the board as it was, when either cannot be done.
    /// </summary>
    public async Task RestoreBackupAsync(BackupInfo backup)
    {
        var contents = BoardBackup.Open(backup.Path);

        // One that would not load is copied too, whatever is in it. One that is gone cannot be.
        SaveCounters();
        if (File.Exists(ConfigPath))
            BoardBackup.Write(ConfigPath, BoardBackup.Read(ConfigPath), BackupKind.BeforeRestore, DateTime.Now);

        var summarySent = _summarySent;
        Exception? failure = null;

        await LoadAsync(ConfigPath, whileStopped: () =>
        {
            try
            {
                BoardBackup.Restore(ConfigPath, contents);
                _restoredFrom = new DateTimeOffset(backup.Taken);
            }
            catch (Exception ex) { failure = ex; }      // and the board as it was is loaded again
        });

        // Not the backup's: this week's summary would be sent a second time.
        if (summarySent is not null) _summarySent = summarySent;

        if (failure is not null) throw new IOException(failure.Message, failure);
        SaveCounters();
    }

    /// <summary>
    /// The board as CSV.
    /// <para>
    /// Now a thin wrapper over <see cref="Export.Board"/>, which writes the same rows plus the
    /// columns this had grown to omit — tab, probe kind, jitter, the rolling availability figures
    /// and certificate expiry. The hand-rolled version here predated all of them and had quietly
    /// become an export of the board as it looked several versions ago.
    /// </para>
    /// </summary>
    public string ToCsv() => ExportBoard();

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        SaveCounters();
        await StopEngineAsync().ConfigureAwait(false);
    }
}
