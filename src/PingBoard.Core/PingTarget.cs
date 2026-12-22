using System.Net;

namespace PingBoard.Core;

/// <summary>Per-target configuration as it appears in a <c>[Target:name]</c> section.</summary>
public sealed class TargetConfig
{
    /// <summary>Section name. Unique, and used as the stable key for persisted counters.</summary>
    public string Name { get; set; } = "";

    /// <summary>Exactly what the user typed: a literal IP or a hostname.</summary>
    public string Address { get; set; } = "";

    public ProbeKind Probe { get; set; } = ProbeKind.Icmp;
    public int Port { get; set; } = 443;
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Tab this target belongs to. Empty means the default group, and is written out as nothing at
    /// all, so a config that never used tabs stays exactly as it was.
    /// </summary>
    public string Tab { get; set; } = "";

    /// <summary>
    /// Physical site this target belongs to, or empty for none — see <see cref="SiteConfig"/> for
    /// why this is a separate axis from <see cref="Tab"/> rather than a kind of it. Unlike Tab,
    /// empty here means "not tied to a site" rather than falling back to a default group; most
    /// targets have no site worth naming, and there is nothing for them to fall back to.
    /// </summary>
    public string Site { get; set; } = "";

    /// <summary>
    /// Free-form labels, any number of them — unlike <see cref="Tab"/> and <see cref="Site"/>,
    /// which are each exactly one value per target by construction. A tab can filter itself down to
    /// targets carrying a given tag (<see cref="TabConfig.SelectedTags"/>); nothing else reads this
    /// list, so a tag with no tab watching for it costs nothing and needs no cleanup.
    /// </summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>Request path for HTTP probes. Ignored by ICMP and TCP.</summary>
    public string Path { get; set; } = "/";

    /// <summary>
    /// Scheduled quiet hours, e.g. <c>Sat 22:00-02:00</c>. Probing continues; new alerts do not
    /// fire, though the recovery of an outage announced before the window opened still does.
    /// See <see cref="MaintenanceSchedule"/>.
    /// </summary>
    public string Maintenance { get; set; } = "";

    /// <summary>
    /// Name of the target this one is reached through, such as its router. Empty for none. While that
    /// one is down this one reads <see cref="TargetStatus.Blocked"/> rather than down.
    /// </summary>
    public string Behind { get; set; } = "";

    /// <summary>
    /// Status code an HTTP probe must see, or null to accept any 2xx/3xx. Worth setting when a
    /// URL legitimately redirects and you want to know if it ever stops.
    /// </summary>
    public int? ExpectStatus { get; set; }

    // Null means "inherit from [Settings]".
    public int? IntervalMs { get; set; }
    public int? TimeoutMs { get; set; }
    public int? PayloadBytes { get; set; }
    public int? Ttl { get; set; }

    /// <summary>
    /// Average round-trip time above which this target is shown as degraded, or null to inherit.
    /// <para>
    /// This is the override that matters most of the whole set, because the global default is off
    /// and has to be: "too slow" is a statement about one link. Sixty milliseconds is a broken LAN
    /// and a very good path to Frankfurt.
    /// </para>
    /// </summary>
    public int? DegradedLatencyMs { get; set; }

    /// <summary>Loss percentage above which this target is shown as degraded, or null to inherit.</summary>
    public double? DegradedLossPercent { get; set; }

    /// <summary>
    /// Consecutive failures before this target is declared down. Overrides the global setting.
    /// <para>
    /// Worth having per target because the number only means anything relative to that target's
    /// interval, which is itself per target: three failures at a 5 s interval is fifteen seconds
    /// of silence, but at 1 s it is three. A flaky WAN link and a LAN switch need different
    /// answers, and a single global value cannot serve both.
    /// </para>
    /// </summary>
    public int? FailuresBeforeDown { get; set; }

    public TargetConfig Clone() => (TargetConfig)MemberwiseClone();
}

/// <summary>Counters that survive a restart, persisted to the sidecar state file.</summary>
public sealed class TargetCounters
{
    public long OkCount { get; set; }
    public long NokCount { get; set; }
    public DateTimeOffset? LastOk { get; set; }
    public DateTimeOffset? LastNok { get; set; }

    public long Total => OkCount + NokCount;

    /// <summary>Lifetime availability. Informative, but the rolling window is the actionable one.</summary>
    public double UptimePercent => Total == 0 ? 0 : 100d * OkCount / Total;
}

/// <summary>
/// An immutable snapshot of a target's state, produced under lock and handed to the UI thread.
/// The UI never touches live state directly — it renders snapshots taken at 4 Hz.
/// </summary>
public readonly record struct TargetSnapshot(
    string Name,
    string Address,
    string DisplayIp,
    string DisplayHostname,
    ProbeKind Probe,
    int Port,
    bool Enabled,
    TargetStatus Status,
    System.Net.NetworkInformation.IPStatus IcmpStatus,
    int LastRttMs,
    DateTimeOffset? LastOk,
    DateTimeOffset? LastNok,
    long OkCount,
    long NokCount,
    int ConsecutiveFailures,
    RollingStats Stats,
    TimeSpan? DownFor,
    CertificateInfo? Certificate = null);

/// <summary>
/// One monitored host: its configuration, its live probe state, and its history ring.
/// <para>
/// All mutable state is guarded by <see cref="_gate"/>. Probes mutate it from threadpool threads;
/// the UI reads it via <see cref="Snapshot"/>.
/// </para>
/// </summary>
public sealed class PingTarget : IDisposable
{
    private readonly Lock _gate = new();

    /// <summary>
    /// Not readonly only so <see cref="ResizeHistory"/> can swap it. Readers outside the gate
    /// (<see cref="RecentHistory"/>, <see cref="HistorySnapshot"/>) take the reference once and use
    /// that buffer, which is internally locked, so a swap mid-read costs nothing but staleness.
    /// </summary>
    private RingBuffer _history;
    private IProbe _probe;

    // Set to 1 while a probe is outstanding. Guards against the failure mode where a dead host
    // with a 4s timeout on a 2s interval accumulates probes until handles run out.
    private int _inFlight;

    private TargetStatus _status = TargetStatus.Unknown;
    private System.Net.NetworkInformation.IPStatus _icmpStatus = System.Net.NetworkInformation.IPStatus.Unknown;
    private int _lastRttMs = ProbeResult.NoRtt;
    private int _consecutiveFailures;
    private long? _downSinceTick;

    /// <summary>
    /// True once the down transition has been raised for the current outage. This is what makes
    /// "fire exactly once" hold, rather than testing the streak for exact equality with the
    /// threshold: the threshold can be lowered mid-outage from the settings dialog, and a streak
    /// that has already passed the new value would then never equal it — no down notification
    /// would fire, yet the recovery one still would.
    /// </summary>
    private bool _downFired;

    /// <summary>
    /// Mirrors <see cref="_downFired"/> for the soft state: set once on entering degraded so the
    /// notification fires on the crossing rather than on every slow probe thereafter.
    /// </summary>
    private bool _degradedFired;

    private long? _degradedSinceTick;

    /// <summary>
    /// Probes recorded since this process started, as opposed to those restored from the previous
    /// run's history file.
    /// <para>
    /// The degraded assessment reads a window of recent samples, and after a restart that window is
    /// full of samples from a run that may have ended a week ago. Judging on those means a target
    /// can be declared degraded on startup because of how it behaved last Tuesday — and, worse,
    /// alert about it. The displayed statistics are expected to span restarts and still do; only
    /// the live judgement waits for evidence from this run.
    /// </para>
    /// </summary>
    private int _samplesThisRun;
    private IPAddress? _resolved;
    private string? _reverseName;

    /// <summary>Last TLS certificate seen for an HTTPS target.</summary>
    private CertificateInfo? _certificate;

    /// <summary>
    /// Monotonic tick at which the certificate may be read again; null means "now". Stored as the
    /// next due time rather than the last check so a failed read can ask to be retried sooner
    /// without the scheduler having to remember anything about it.
    /// </summary>
    private long? _certNextTick;

    /// <summary>Set once the expiry warning has been raised, so it fires on the crossing only.</summary>
    private bool _certWarned;

    /// <summary>Most recent path trace, captured when this target was last declared down.</summary>
    private TraceResult? _lastTrace;

    private MaintenanceSchedule _maintenance = MaintenanceSchedule.None;

    /// <summary>Availability over hours and days, as opposed to the last few minutes.</summary>
    public AvailabilityLog Availability { get; private set; } = new();

    /// <summary>True when the target is inside a scheduled maintenance window right now.</summary>
    public bool InMaintenance(DateTimeOffset now) => _maintenance.Contains(now);

    /// <summary>Replaces the availability history, for restoring a previous run's figures.</summary>
    public void RestoreAvailability(AvailabilityLog log) => Availability = log;

    public PingTarget(TargetConfig config, Settings settings, TargetCounters? counters = null)
    {
        Config = config;
        Counters = counters ?? new TargetCounters();
        _maintenance = MaintenanceSchedule.Parse(config.Maintenance);
        _history = new RingBuffer(settings.RollingWindow);
        _probe = CreateProbe(config.Probe);
        if (!config.Enabled) _status = TargetStatus.Paused;
    }

    public TargetConfig Config { get; private set; }
    public TargetCounters Counters { get; }

    /// <summary>Phase offset within the interval, so targets don't all fire on the same tick.</summary>
    public long NextDueTick { get; set; }

    /// <summary>
    /// False when this target's tab has been disabled. Kept separate from
    /// <see cref="TargetConfig.Enabled"/> rather than folded into it: they are different
    /// statements — "I paused this host" versus "I switched off this whole group" — and merging
    /// them would mean re-enabling a tab silently un-pausing hosts the user had paused by hand.
    /// </summary>
    public bool TabEnabled
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Interlocked.Increment(ref _epoch);
        }
    } = true;

    private int _epoch;

    /// <summary>
    /// Changes whenever a probe already under way stops being about this target as it now is: the
    /// endpoint was edited, it was paused or removed, or the machine slept. A probe carries the
    /// value it started with, and a result that arrives under a different one is discarded.
    /// <para>
    /// Without it an answer from the old address put that address back after an edit, and it went
    /// on being probed for as long as it replied; and a timeout landing just after a host was
    /// removed announced it as down, with nothing left to ever announce the recovery.
    /// </para>
    /// </summary>
    public int Epoch => Volatile.Read(ref _epoch);

    /// <summary>
    /// True when this target's tab is muted. Probing and recording continue exactly as normal;
    /// only new notifications are withheld — the same contract as a maintenance window, including
    /// that an outage announced before the mute still sends its recovery.
    /// </summary>
    public bool TabMuted { get; set; }

    /// <summary>Probed only when both the target and its tab are enabled.</summary>
    public bool IsActive => Config.Enabled && TabEnabled;

    public bool IsInFlight => Volatile.Read(ref _inFlight) == 1;

    /// <summary>
    /// Current status alone, without building a whole <see cref="Snapshot"/> — for the tray-only
    /// refresh, which needs the up/down tally and nothing else.
    /// </summary>
    public TargetStatus Status
    {
        get { lock (_gate) return _status; }
    }

    private static IProbe CreateProbe(ProbeKind kind) => kind switch
    {
        ProbeKind.Tcp => new TcpProbe(),
        ProbeKind.Http => new HttpProbe(useTls: false),
        ProbeKind.Https => new HttpProbe(useTls: true),
        _ => new IcmpProbe(),
    };

    /// <summary>Attempts to claim the in-flight slot. False means a probe is already outstanding.</summary>
    public bool TryBeginProbe() => Interlocked.CompareExchange(ref _inFlight, 1, 0) == 0;

    public void EndProbe() => Volatile.Write(ref _inFlight, 0);

    public IProbe Probe => _probe;

    /// <summary>
    /// True when the name should be re-resolved before the next probe: we have no address yet, or
    /// the target has failed enough times that a stale address is a plausible cause.
    /// </summary>
    /// <param name="maxAgeMs">
    /// How long a resolved name is trusted (<c>DnsCacheSeconds</c>). A host that answers is looked
    /// up again after this too: one that has moved can go on answering at its old address.
    /// </param>
    public bool NeedsReresolve(int failuresBeforeReresolve, long maxAgeMs = long.MaxValue)
    {
        lock (_gate)
        {
            if (_resolved is null || _consecutiveFailures >= failuresBeforeReresolve) return true;
            return Environment.TickCount64 - _resolvedAtTick >= maxAgeMs && !IPAddress.TryParse(Config.Address, out _);
        }
    }

    /// <summary>True when the last probes failed often enough that the address itself is in doubt.</summary>
    public bool IsFailing(int failures)
    {
        lock (_gate) return _consecutiveFailures >= failures;
    }

    private long _resolvedAtTick;

    public IPAddress? ResolvedAddress
    {
        get { lock (_gate) return _resolved; }
    }

    /// <param name="epoch">The <see cref="Epoch"/> the lookup began under; stale ones are ignored.</param>
    public void SetResolved(IPAddress? address, int? epoch = null)
    {
        lock (_gate)
        {
            if (epoch is { } e && e != Epoch) return;
            _resolved = address;
            _resolvedAtTick = Environment.TickCount64;
        }
    }

    public void SetReverseName(string? name, int? epoch = null)
    {
        lock (_gate)
        {
            if (epoch is { } e && e != Epoch) return;
            _reverseName = name;
        }
    }

    public bool HasReverseName
    {
        get { lock (_gate) return _reverseName is not null; }
    }

    /// <summary>Set while a reverse lookup is outstanding. See <see cref="TryBeginReverseLookup"/>.</summary>
    private int _reverseInFlight;

    /// <summary>
    /// Claims the right to start a reverse lookup: true only for a target entered as a literal
    /// address, with no name found yet and no lookup already running.
    /// <para>
    /// Without the claim, every successful probe launched another lookup until the first one
    /// finished — at a 250 ms interval against a resolver taking its full 3 s timeout, a dozen
    /// concurrent PTR queries per target. And a target entered by name never shows the reverse
    /// result (<see cref="Snapshot"/> displays the name typed), so looking it up was pure waste.
    /// </para>
    /// </summary>
    public bool TryBeginReverseLookup()
    {
        lock (_gate)
        {
            if (_reverseName is not null || !IPAddress.TryParse(Config.Address, out _)) return false;
        }

        return Interlocked.CompareExchange(ref _reverseInFlight, 1, 0) == 0;
    }

    public void EndReverseLookup() => Volatile.Write(ref _reverseInFlight, 0);

    /// <summary>
    /// Re-arms the "already announced" latch for an outage that was still open when the previous
    /// run ended, so it can be closed by this one.
    /// <para>
    /// The latch lives only in memory, while the outage it describes is persisted. Without this, a
    /// host that was down at shutdown and is back by the next launch never produced its recovery
    /// — the outage read "ongoing" in the log indefinitely — and a host still down was announced a
    /// second time. It is the restart counterpart of keeping the latch across a sleep.
    /// </para>
    /// </summary>
    /// <param name="since">When the outage began, from the persisted transition.</param>
    public void RestoreOpenOutage(TransitionKind kind, DateTimeOffset since, DateTimeOffset now)
    {
        var agoMs = (long)Math.Max(0, (now - since).TotalMilliseconds);
        var sinceTick = Environment.TickCount64 - agoMs;

        lock (_gate)
        {
            if (!IsActive) return;

            switch (kind)
            {
                case TransitionKind.Hard:
                    _downFired = true;
                    _downSinceTick = sinceTick;
                    break;

                case TransitionKind.Degraded:
                    _degradedFired = true;
                    _degradedSinceTick = sinceTick;
                    break;
            }
        }
    }

    private PingTarget? _upstream;

    /// <summary>The target this one sits behind. Set by <see cref="HostDependencies.Link"/>, never in a loop.</summary>
    public PingTarget? Upstream
    {
        get => Volatile.Read(ref _upstream);
        internal set => Volatile.Write(ref _upstream, value);
    }

    /// <summary>
    /// The nearest target in front of this one that is being probed. A paused router says nothing,
    /// but the one in front of it still might.
    /// </summary>
    public PingTarget? ActiveUpstream
    {
        get
        {
            var at = Upstream;
            for (var i = 0; at is { IsActive: false } && i < 100; i++) at = at.Upstream;
            return at is { IsActive: true } ? at : null;
        }
    }

    private long _lastResultTick = long.MinValue;
    private bool _blockedForCertain;

    /// <summary>
    /// Whether a failed probe is this target's own failure. Takes the two locks one after the other,
    /// never together, so targets judging each other cannot deadlock.
    /// </summary>
    public UpstreamVerdict JudgeFailure(in ProbeResult failure, Settings settings)
    {
        if (failure.Status.Answered() || ActiveUpstream is not { } upstream) return UpstreamVerdict.OwnFailure;

        long began;
        lock (_gate) began = _downSinceTick ?? (_held.Count > 0 && _heldEpoch == Epoch ? _held[0].TickMs : failure.TickMs);

        lock (upstream._gate)
        {
            if (upstream._status == TargetStatus.Blocked)
                return upstream._blockedForCertain ? UpstreamVerdict.BlockedForCertain : UpstreamVerdict.Blocked;

            // One that refuses its own check, or answers it with an error, still passes traffic on.
            if (upstream._status.IsFailure() && !upstream._status.Answered())
                return upstream._downFired || upstream._consecutiveFailures >= upstream.FailuresBeforeDownFrom(settings)
                    ? UpstreamVerdict.BlockedForCertain
                    : UpstreamVerdict.Blocked;

            return upstream._lastResultTick < began ? UpstreamVerdict.AskFirst : UpstreamVerdict.OwnFailure;
        }
    }

    /// <summary>
    /// Failures whose cause is not known yet, because what this target sits behind has not answered
    /// since they began. Counted if it does and dropped if it does not: a router's outage must not
    /// show up in the figures of everything behind it. Bounded, and in practice one or two.
    /// </summary>
    private readonly List<ProbeResult> _held = [];
    private const int MaxHeld = 32;
    private int _heldEpoch;

    /// <summary>Set once what stands in front has missed a reply too: the held failures are then likely its own.</summary>
    private bool _heldSuspect;

    /// <summary>Keeps a failure back until <see cref="TakeHeld"/> can say whose it was.</summary>
    public void Hold(in ProbeResult failure, int epoch)
    {
        lock (_gate)
        {
            if (epoch != Epoch) return;
            if (_heldEpoch != epoch) { _held.Clear(); _heldSuspect = false; }
            _heldEpoch = epoch;
            if (_held.Count < MaxHeld) _held.Add(failure);
        }
    }

    /// <summary>
    /// The failures to count now, oldest first, leaving none held.
    /// </summary>
    /// <param name="answered">
    /// This target answered. What was held is then a lost reply of its own, unless what it sits
    /// behind was losing them at the same time.
    /// </param>
    public ProbeResult[] TakeHeld(bool answered)
    {
        lock (_gate)
        {
            // Before the early return: a suspicion left over from a router's one lost reply would
            // excuse this target's next one.
            var suspect = _heldSuspect;
            _heldSuspect = false;
            if (_held.Count == 0) return [];

            ProbeResult[] taken = _heldEpoch != Epoch || (answered && suspect) ? [] : [.. _held];
            _held.Clear();
            return taken;
        }
    }

    /// <summary>
    /// Records that this target could not be reached because of what it sits behind. No counter,
    /// history or availability figure moves, as while the machine sleeps, and an outage already
    /// announced stays open until the target answers.
    /// </summary>
    /// <param name="certain">
    /// Whether what it sits behind is known to be down. Until it is, a streak of this target's own
    /// failures is kept: one lost reply from a router must not keep excusing a host that is down.
    /// </param>
    public void RecordBlocked(in ProbeResult result, bool certain, int? epoch = null)
    {
        lock (_gate)
        {
            if (epoch is { } asked && asked != Epoch) return;

            _status = TargetStatus.Blocked;
            _icmpStatus = result.IcmpStatus;
            _lastRttMs = ProbeResult.NoRtt;
            _lastResultTick = result.TickMs;
            _blockedForCertain = certain;

            _heldSuspect = true;
            if (!certain) return;

            _held.Clear();
            _heldSuspect = false;
            _consecutiveFailures = 0;
            if (!_downFired) _downSinceTick = null;
        }
    }

    /// <summary>True while an outage or degraded period of this kind has been announced and not closed.</summary>
    public bool HasAnnounced(TransitionKind kind)
    {
        lock (_gate) return kind switch
        {
            TransitionKind.Hard => _downFired,
            TransitionKind.Degraded => _degradedFired,
            _ => false,
        };
    }

    public ProbeOptions OptionsFrom(Settings s) => new(
        TimeoutMs: Config.TimeoutMs ?? s.TimeoutMs,
        PayloadBytes: Config.PayloadBytes ?? s.PayloadBytes,
        Ttl: Config.Ttl ?? s.Ttl,
        Port: Config.Port,
        Host: Config.Address,
        Path: Config.Path,
        ExpectStatus: Config.ExpectStatus ?? 0);

    public int IntervalFrom(Settings s) => Config.IntervalMs ?? s.IntervalMs;

    /// <summary>
    /// Effective per-probe timeout: the per-target override, else the global setting. Same value
    /// <see cref="OptionsFrom"/> hands the probe — exposed separately so the UI can state it
    /// without reaching into <see cref="ProbeOptions"/> for one field.
    /// </summary>
    public int TimeoutMsFrom(Settings s) => Config.TimeoutMs ?? s.TimeoutMs;

    /// <summary>Effective degraded thresholds: per-target overrides, else the global defaults.</summary>
    public DegradeThresholds ThresholdsFrom(Settings s) => new(
        Config.DegradedLatencyMs ?? s.DegradedLatencyMs,
        Config.DegradedLossPercent ?? s.DegradedLossPercent,
        s.DegradedSamples);

    /// <summary>
    /// The certificate last read from this target, or null if it is not an HTTPS target or has not
    /// been read yet.
    /// </summary>
    public CertificateInfo? Certificate
    {
        get { lock (_gate) return _certificate; }
    }

    /// <summary>
    /// Claims the right to read this target's certificate now, deferring the next read by
    /// <paramref name="everyHours"/>.
    /// <para>
    /// The slot is claimed up front rather than on completion, which is what stops the scheduler —
    /// which asks four times a second — from launching a second handshake while the first is still
    /// running.
    /// </para>
    /// </summary>
    public bool TryBeginCertCheck(int everyHours)
    {
        if (Config.Probe != ProbeKind.Https) return false;

        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (_certNextTick is { } due && now < due) return false;
            _certNextTick = now + (long)everyHours * 3_600_000;
            return true;
        }
    }

    /// <summary>
    /// Stores a certificate reading, and reports the first crossing into "expiring soon".
    /// </summary>
    /// <param name="retryMinutes">
    /// When positive, overrides the next due time — used after a failed read so a host that
    /// happened to be down at startup is retried in minutes rather than in hours.
    /// </param>
    /// <returns>A transition the first time expiry is within <paramref name="warnDays"/>, else null.</returns>
    /// <param name="quiet">
    /// True inside a maintenance window or a muted tab. The reading is stored as usual, but the
    /// warning is neither raised nor latched — latching it unannounced would have meant the
    /// expiry was never mentioned at all until the certificate had been renewed.
    /// </param>
    public StateTransition? SetCertificate(CertificateInfo info, int warnDays, int retryMinutes = 0, bool quiet = false)
    {
        lock (_gate)
        {
            _certificate = info;

            if (retryMinutes > 0)
                _certNextTick = Environment.TickCount64 + (long)retryMinutes * 60_000;

            if (!info.HasCertificate) return null;

            if (!info.IsExpiring(info.CheckedAt, warnDays))
            {
                // Renewed. Re-arm so the next approach to expiry is announced too.
                _certWarned = false;
                return null;
            }

            if (_certWarned || quiet) return null;
            _certWarned = true;

            // DownFor carries time remaining rather than time elapsed for this kind — negative
            // once the certificate has already expired.
            return new StateTransition(
                Config.Name, Up: false, info.CheckedAt, info.NotAfter - info.CheckedAt,
                TargetStatus.Degraded, warnDays, TransitionKind.Certificate);
        }
    }

    /// <summary>Effective alert threshold: the per-target override, else the global setting.</summary>
    public int FailuresBeforeDownFrom(Settings s) => Config.FailuresBeforeDown ?? s.FailuresBeforeDown;

    /// <summary>
    /// Records a completed probe: updates status, counters, streaks and history.
    /// </summary>
    /// <returns>
    /// A transition when the target crossed the up/down threshold, otherwise null. The caller
    /// turns that into a notification and a log line — which is why notifications fire on state
    /// change rather than on every failed probe.
    /// </returns>
    /// <param name="raiseTransitions">
    /// False during a maintenance window. The sample, the counters and the failure streak are all
    /// updated exactly as usual — only the notification is withheld, and crucially the
    /// "already announced" flag is left alone.
    /// <para>
    /// That last part is the whole subtlety. If a window simply swallowed the transition, a host
    /// that went down during maintenance and never came back would be marked as announced and you
    /// would never be told. Leaving the flag clear means the first failing probe after the window
    /// closes raises the alert — quiet while you expected the outage, loud the moment you did not.
    /// </para>
    /// </param>
    /// <param name="thresholds">
    /// Latency and loss limits for the degraded state. Defaults to <c>default</c>, which is off —
    /// so every existing caller keeps the exact behaviour it had before the state existed.
    /// </param>
    public StateTransition? Record(
        in ProbeResult result,
        int failuresBeforeDown,
        bool raiseTransitions = true,
        DegradeThresholds thresholds = default)
        => Record(result, failuresBeforeDown, raiseTransitions, thresholds, out _);

    /// <summary>
    /// As above, but also reports a soft transition that occurred on the same probe.
    /// </summary>
    /// <param name="soft">
    /// The degraded transition raised alongside a real recovery, or null.
    /// <para>
    /// One probe can genuinely be two pieces of news: a host that comes back from an outage and is
    /// slow the moment it returns has both recovered and become degraded. There is one return
    /// value and the hard transition has to win it, so this used to be dropped on the floor — the
    /// log then said the host simply came back, and because the latch had already been set it
    /// would never mention the degradation at all. An overnight soak made that visible: three
    /// outages on a permanently degraded host produced exactly one degraded event between them.
    /// </para>
    /// </param>
    public StateTransition? Record(
        in ProbeResult result,
        int failuresBeforeDown,
        bool raiseTransitions,
        DegradeThresholds thresholds,
        out StateTransition? soft,
        int? epoch = null)
    {
        soft = null;

        lock (_gate)
        {
            // Checked under the lock, so an edit cannot slip between the check and the recording.
            if (epoch is { } asked && asked != Epoch) return null;

            Availability.Record(result.Status, result.When, result.HasRtt ? result.RttMs : -1);
            _history.Add(result);
            if (_samplesThisRun < int.MaxValue) _samplesThisRun++;
            _status = result.Status;
            _lastResultTick = result.TickMs;
            _icmpStatus = result.IcmpStatus;
            _lastRttMs = result.RttMs;
            if (result.Address is not null) _resolved = result.Address;

            if (result.Status.IsOk())
            {
                Counters.OkCount++;
                Counters.LastOk = result.When;

                var wasDown = _downFired;
                _consecutiveFailures = 0;
                _downFired = false;

                // Assessed before the recovery return, so a host that comes back slow reads amber
                // from that first reply rather than green until the probe after it.
                var degraded = EvaluateDegradedLocked(result, thresholds, raiseTransitions);

                // Deliberately not conditional on raiseTransitions. _downFired is only ever set by an
                // announced outage, so wasDown means the user has already been told this host is
                // down. Swallowing the recovery because a maintenance window or a tab mute began
                // afterwards left that alert with no closing half, and left the outage reading
                // "ongoing" in the log for ever — the same hole ForceStatus(Suspended) once had.
                // Quiet stops new news, not the end of news already given.
                if (!wasDown) { _downSinceTick = null; return degraded; }

                var downFor = _downSinceTick is { } since
                    ? TimeSpan.FromMilliseconds(result.TickMs - since)
                    : TimeSpan.Zero;
                _downSinceTick = null;

                // The hard transition wins the return value — "it came back" is the headline — but
                // the degraded one is handed back rather than dropped, so the log records both
                // things that actually happened.
                soft = degraded;

                return new StateTransition(
                    Config.Name, Up: true, result.When, downFor, result.Status, failuresBeforeDown);
            }

            if (result.Status.IsFailure())
            {
                Counters.NokCount++;
                Counters.LastNok = result.When;
                _consecutiveFailures++;
                _downSinceTick ??= result.TickMs;

                // Fire exactly once per outage, on the first probe at or past the threshold.
                // Suppressed during maintenance without setting the flag, so the alert is still
                // waiting to be raised when the window closes.
                if (raiseTransitions && !_downFired && _consecutiveFailures >= failuresBeforeDown)
                {
                    _downFired = true;

                    // A target that has gone hard down is no longer merely degraded, and the next
                    // recovery should be free to announce degradation afresh.
                    //
                    // An announced degradation is closed explicitly rather than just forgotten:
                    // clearing the latch alone left that episode open in the outage log for ever,
                    // since nothing would ever emit its "cleared" half. The closing transition
                    // carries the failure status, which marks it as superseded by the outage —
                    // see StateTransition.IsSuperseded — so it is recorded but not announced.
                    if (_degradedFired)
                    {
                        var lasted = _degradedSinceTick is { } since
                            ? TimeSpan.FromMilliseconds(result.TickMs - since)
                            : TimeSpan.Zero;
                        soft = new StateTransition(
                            Config.Name, Up: true, result.When, lasted, result.Status, 0,
                            TransitionKind.Degraded);
                    }

                    _degradedFired = false;
                    _degradedSinceTick = null;

                    return new StateTransition(
                        Config.Name, Up: false, result.When, TimeSpan.Zero, result.Status, failuresBeforeDown);
                }

                // Note what does not happen on an ordinary failed probe: the degraded latch is
                // left exactly as it was. Clearing it would mean an intermittently dropping link
                // re-announced its degradation on every recovery, which is the noisiest possible
                // reading of a target that never actually changed condition.
            }

            return null;
        }
    }

    /// <summary>
    /// Decides whether this target is currently degraded, updates the displayed status, and
    /// returns a soft transition on the crossing in either direction.
    /// <para>
    /// The sample itself stays <see cref="TargetStatus.Ok"/> in history and in the availability
    /// buckets — degradation is a property of the recent window, not of one probe, and writing it
    /// into the record would make it impossible to say afterwards what the actual reply was.
    /// </para>
    /// </summary>
    private StateTransition? EvaluateDegradedLocked(
        in ProbeResult result, DegradeThresholds thresholds, bool raiseTransitions)
    {
        if (thresholds.IsOff)
        {
            // Thresholds removed mid-episode, or between runs after RestoreOpenOutage re-armed the
            // latch. Clearing it silently would strand the announced degradation open in the log
            // for ever; the closing half is emitted as superseded (Status Unknown), because the
            // host did not get better — the question simply stopped being asked.
            var closing = _degradedFired
                ? new StateTransition(
                    Config.Name, Up: true, result.When,
                    _degradedSinceTick is { } began ? TimeSpan.FromMilliseconds(result.TickMs - began) : TimeSpan.Zero,
                    TargetStatus.Unknown, 0, TransitionKind.Degraded)
                : (StateTransition?)null;

            _degradedSinceTick = null;
            _degradedFired = false;
            return closing;
        }

        // Wait until the window can be filled from this run before judging anything. Restored
        // history is the right basis for the statistics on the board and the wrong basis for a
        // live verdict — see _samplesThisRun.
        if (_samplesThisRun < thresholds.Samples) return null;

        var window = _history.RecentStats(thresholds.Samples);

        // Refuse to judge on too little evidence. Without this a single slow first reply after a
        // restart would turn the whole board amber.
        if (window.Samples < Math.Min(MinDegradeSamples, thresholds.Samples)) return null;

        var breached = (thresholds.LatencyMs > 0 && window.AvgMs > thresholds.LatencyMs)
                    || (thresholds.LossPercent > 0 && window.LossPercent > thresholds.LossPercent);

        if (breached)
        {
            _status = TargetStatus.Degraded;
            _degradedSinceTick ??= result.TickMs;

            if (_degradedFired || !raiseTransitions) return null;
            _degradedFired = true;

            return new StateTransition(
                Config.Name, Up: false, result.When, TimeSpan.Zero,
                TargetStatus.Degraded, 0, TransitionKind.Degraded);
        }

        if (!_degradedFired) { _degradedSinceTick = null; return null; }

        var lasted = _degradedSinceTick is { } since
            ? TimeSpan.FromMilliseconds(result.TickMs - since)
            : TimeSpan.Zero;

        _degradedSinceTick = null;
        _degradedFired = false;

        // Raised even while quiet, for the same reason as a hard recovery: _degradedFired means
        // the degradation was announced, and its closing half must not be lost to a window that
        // opened afterwards.
        return new StateTransition(
            Config.Name, Up: true, result.When, lasted, TargetStatus.Ok, 0, TransitionKind.Degraded);
    }

    /// <summary>Minimum samples in the window before the degraded state may be entered at all.</summary>
    private const int MinDegradeSamples = 5;

    /// <summary>
    /// Forces a status without touching counters or history. Used for Paused, and for Suspended
    /// during sleep or local network loss — the states that exist precisely so those conditions
    /// are never recorded as target failures.
    /// </summary>
    public void ForceStatus(TargetStatus status)
    {
        lock (_gate)
        {
            _status = status;
            if (status.IsInactive()) Interlocked.Increment(ref _epoch);

            if (status == TargetStatus.Paused)
            {
                _consecutiveFailures = 0;
                _downSinceTick = null;
                _downFired = false;
                _degradedSinceTick = null;
                _degradedFired = false;
            }
            else if (status == TargetStatus.Suspended)
            {
                // The streak is always cleared, so waking cannot trip the threshold on failures
                // recorded before the sleep. An outage that had already been *announced* is kept
                // open, though, along with when it started.
                //
                // Clearing it too — which is what this used to do — meant a host that was down
                // when the lid closed and fine when it opened never got its recovery: no "back
                // up" alert for a "down" the user had already been sent, and an outage-log entry
                // left reading "ongoing" indefinitely. A host still down after the wake was
                // announced a second time. Keeping the latch fixes both: the first reply after
                // waking closes the outage, and a host still down stays quietly down.
                _consecutiveFailures = 0;
                if (!_downFired) _downSinceTick = null;
                if (!_degradedFired) _degradedSinceTick = null;
            }
        }
    }

    public void ResetStats()
    {
        lock (_gate)
        {
            _history.Clear();
            _held.Clear();
            _heldSuspect = false;
            Availability.Clear();
            Counters.OkCount = 0;
            Counters.NokCount = 0;
            Counters.LastOk = null;
            Counters.LastNok = null;
            _consecutiveFailures = 0;
            _downSinceTick = null;
            _downFired = false;
            _degradedSinceTick = null;
            _degradedFired = false;
        }
    }

    /// <summary>Applies edited configuration, rebuilding the probe if the kind changed.</summary>
    public void UpdateConfig(TargetConfig config)
    {
        lock (_gate)
        {
            var kindChanged = config.Probe != Config.Probe;
            var addressChanged = !string.Equals(config.Address, Config.Address, StringComparison.OrdinalIgnoreCase);
            var portChanged = config.Port != Config.Port;
            var requestChanged = config.Path != Config.Path || config.ExpectStatus != Config.ExpectStatus;
            var enabledChanged = config.Enabled != Config.Enabled;
            var intervalChanged = config.IntervalMs != Config.IntervalMs;

            if (kindChanged || addressChanged || portChanged || requestChanged || enabledChanged)
                Interlocked.Increment(ref _epoch);

            // Probe the edited target now. Its next turn was set by the old interval, which can be
            // an hour away.
            if (kindChanged || addressChanged || portChanged || requestChanged || enabledChanged || intervalChanged)
                NextDueTick = 0;

            Config = config;
            _maintenance = MaintenanceSchedule.Parse(config.Maintenance);

            if (kindChanged)
            {
                _probe.Dispose();
                _probe = CreateProbe(config.Probe);
            }

            if (addressChanged)
            {
                _resolved = null;
                _reverseName = null;

                // Describes the path to the old address, which is now a different machine.
                _lastTrace = null;
            }

            // The certificate belongs to whatever answered on the old host and port. Kept, the
            // tooltip and the expiry columns went on describing the previous server — and its
            // warnings — for up to CertCheckHours, since the next read was already scheduled
            // hours out. Clearing the due time makes the new endpoint get read on the next tick.
            if (addressChanged || portChanged || kindChanged)
            {
                _certificate = null;
                _certNextTick = null;
                _certWarned = false;
            }

            if (!config.Enabled)
            {
                _status = TargetStatus.Paused;
                _consecutiveFailures = 0;
                _downSinceTick = null;
                _downFired = false;
                _degradedSinceTick = null;
                _degradedFired = false;
            }
            else if (_status == TargetStatus.Paused) _status = TargetStatus.Unknown;
        }
    }

    /// <summary>
    /// Changes how many samples are retained, keeping the newest. Without this the rolling-window
    /// setting only took effect at the next restart, while the dialog accepted it without comment.
    /// </summary>
    public void ResizeHistory(int capacity)
    {
        lock (_gate)
        {
            if (capacity == _history.Capacity) return;

            var resized = new RingBuffer(capacity);
            resized.Restore(_history.Snapshot());
            _history = resized;
        }
    }

    public int HistoryCapacity => _history.Capacity;

    public ProbeResult[] RecentHistory(int n) => _history.Recent(n);

    /// <summary>Retained history, oldest first, for the state sidecar.</summary>
    public ProbeResult[] HistorySnapshot() => _history.Snapshot();

    /// <summary>Restores history saved by a previous run.</summary>
    public void RestoreHistory(IReadOnlyList<ProbeResult> samples) => _history.Restore(samples);

    /// <summary>
    /// The trace taken at the last failure, or null if there has not been one. Kept on the target
    /// rather than only logged, so the UI can show where the path broke while it is still broken.
    /// </summary>
    public TraceResult? LastTrace
    {
        get { lock (_gate) return _lastTrace; }
    }

    public void SetLastTrace(TraceResult trace)
    {
        lock (_gate) _lastTrace = trace;
    }

    public TargetSnapshot Snapshot()
    {
        lock (_gate)
        {
            var ip = _resolved?.ToString() ?? "";
            var isLiteral = IPAddress.TryParse(Config.Address, out _);

            // Hostname column: the name the user typed if they typed one, otherwise whatever the
            // reverse lookup found. IP column: the address actually being probed right now, so a
            // DHCP or round-robin change is visible rather than hidden behind the name.
            var hostname = isLiteral ? _reverseName ?? "" : Config.Address;
            if (ip.Length == 0 && isLiteral) ip = Config.Address;

            // Not while suspended: an announced outage is kept open across a sleep (see
            // ForceStatus), but a "down for" figure ticking on while nothing is being probed would
            // be a claim about a period nobody observed.
            var downFor = _downSinceTick is { } since && _status is not (TargetStatus.Suspended or TargetStatus.Blocked)
                ? TimeSpan.FromMilliseconds(Environment.TickCount64 - since)
                : (TimeSpan?)null;

            return new TargetSnapshot(
                Config.Name,
                Config.Address,
                ip,
                hostname,
                Config.Probe,
                Config.Port,
                Config.Enabled,
                _status,
                _icmpStatus,
                _lastRttMs,
                Counters.LastOk,
                Counters.LastNok,
                Counters.OkCount,
                Counters.NokCount,
                _consecutiveFailures,
                _history.Stats(),
                downFor,
                _certificate);
        }
    }

    public void Dispose()
    {
        lock (_gate) Interlocked.Increment(ref _epoch);
        _probe.Dispose();
    }
}

/// <param name="Up">True when the target recovered, false when it was declared down.</param>
/// <param name="DownFor">How long the outage lasted. Only meaningful when <paramref name="Up"/>.</param>
/// <param name="Threshold">
/// The consecutive-failure count that actually triggered this transition. Carried on the
/// transition rather than read back from global settings, because a target may override it — the
/// notification would otherwise quote a number that was never applied to this host.
/// </param>
/// <param name="Kind">
/// Whether this is a real up/down transition or a soft one. Defaulted so that every call site
/// written before soft transitions existed still means exactly what it did then.
/// </param>
public readonly record struct StateTransition(
    string TargetName,
    bool Up,
    DateTimeOffset When,
    TimeSpan DownFor,
    TargetStatus Status,
    int Threshold,
    TransitionKind Kind = TransitionKind.Hard)
{
    /// <summary>
    /// A degraded episode that ended without the target getting better: it went hard down (the
    /// failure status is carried), or its thresholds were removed (<see cref="TargetStatus.Unknown"/>).
    /// <para>
    /// Recorded — the outage log needs it, or the episode would stay open for ever — but never
    /// announced: a "back to normal" message in the same second as "down" would be false. A genuine
    /// recovery from degradation always carries <see cref="TargetStatus.Ok"/>.
    /// </para>
    /// </summary>
    public bool IsSuperseded => Kind == TransitionKind.Degraded && Up && Status != TargetStatus.Ok;
}

/// <summary>What sort of change a <see cref="StateTransition"/> describes.</summary>
public enum TransitionKind
{
    /// <summary>The target went down, or came back. The only kind that is an outage.</summary>
    Hard = 0,

    /// <summary>
    /// The target crossed a latency or loss threshold while still replying. <c>Up: false</c> means
    /// it became degraded; <c>Up: true</c> means it stopped being.
    /// </summary>
    Degraded,

    /// <summary>
    /// A TLS certificate is near expiry or already expired. <see cref="StateTransition.DownFor"/>
    /// carries the time remaining rather than a duration already elapsed — negative once expired.
    /// </summary>
    Certificate,
}

/// <summary>
/// Latency and loss limits that define the degraded state for one target, already resolved from
/// per-target overrides and global defaults.
/// </summary>
/// <param name="LatencyMs">Average round-trip ceiling, or 0 for no latency limit.</param>
/// <param name="LossPercent">Loss ceiling, or 0 for no loss limit.</param>
/// <param name="Samples">How many recent probes to average over.</param>
public readonly record struct DegradeThresholds(int LatencyMs, double LossPercent, int Samples)
{
    /// <summary>True when neither limit is set, which is the default and disables the state.</summary>
    public bool IsOff => LatencyMs <= 0 && LossPercent <= 0;
}
