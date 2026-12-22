namespace PingBoard.Core;

/// <summary>
/// Outcome of a probe, as shown in the Status column.
/// Deliberately richer than OK/NOT-OK: "the name stopped resolving" and "the packet timed out"
/// are different problems with different fixes, and <see cref="Suspended"/> exists so that a
/// laptop lid or a downed NIC never gets recorded as a target failure.
/// </summary>
public enum TargetStatus
{
    /// <summary>No probe has completed yet.</summary>
    Unknown = 0,

    /// <summary>Reply received (ICMP echo reply, or TCP connect succeeded).</summary>
    Ok,

    /// <summary>No reply within the timeout.</summary>
    Timeout,

    /// <summary>
    /// The network actively told us it could not deliver — host/net/protocol unreachable,
    /// administratively prohibited, TTL expired. A router answered; the target did not.
    /// </summary>
    Unreachable,

    /// <summary>Forward DNS resolution failed. Not a ping failure — do not treat it as one.</summary>
    DnsFail,

    /// <summary>TCP connect was actively refused (RST). The host is up; the port is closed.</summary>
    Refused,

    /// <summary>
    /// The server answered with an unacceptable HTTP status. Distinct from every other failure
    /// here because it is the only one where everything below the application layer worked: DNS
    /// resolved, the socket opened, TLS completed, a response came back — and the service is still
    /// broken. Collapsing that into "timeout" would send you to look at the network.
    /// </summary>
    HttpError,

    /// <summary>Probing disabled for this target by the user.</summary>
    Paused,

    /// <summary>
    /// Machine asleep or local network unavailable. Counters are frozen and notifications
    /// suppressed while in this state.
    /// </summary>
    Suspended,

    /// <summary>
    /// The probe succeeded, but latency or loss is past the configured threshold.
    /// <para>
    /// This is an <em>up</em> state and <see cref="TargetStatusExtensions.IsOk"/> says so, which is
    /// the whole design. A degraded target replied: its counters, its availability figures and its
    /// recovery from a real outage must all behave exactly as they did before this state existed.
    /// The only thing that differs is what the board shows and what the log records.
    /// </para>
    /// <para>
    /// Appended last rather than slotted next to <see cref="Ok"/> on purpose — the numeric values
    /// are written into the persisted history sidecar, so renumbering would silently reinterpret
    /// every sample from a previous run.
    /// </para>
    /// </summary>
    Degraded,

    /// <summary>
    /// Not answering, and neither is the host it sits behind (<see cref="TargetConfig.Behind"/>).
    /// Not a failure of this host: nothing is counted and nothing is announced.
    /// </summary>
    Blocked,
}

/// <summary>How a target is probed.</summary>
public enum ProbeKind
{
    /// <summary>ICMP echo request via <see cref="System.Net.NetworkInformation.Ping"/>.</summary>
    Icmp = 0,

    /// <summary>TCP connect to a port. For hosts and firewalls that silently drop ICMP.</summary>
    Tcp,

    /// <summary>
    /// HTTP request, checking the status code.
    /// <para>
    /// A TCP connect to port 80 or 443 proves a socket opens. It does not prove the service works:
    /// a wedged application server accepts connections and returns 500 forever, and the board
    /// would show it green throughout. This is the probe that tells the difference.
    /// </para>
    /// </summary>
    Http,

    /// <summary>HTTPS request. A separate kind so the scheme is visible in the config file.</summary>
    Https,
}

public static class ProbeKindExtensions
{
    /// <summary>
    /// How a probe kind is written in the config and shown in the Probe column.
    /// <para>
    /// One mapping rather than one per caller. The column previously tested "is it TCP" and
    /// labelled everything else icmp, so every HTTP target reported the wrong probe once those
    /// kinds existed — a display that quietly disagrees with what the engine is doing.
    /// </para>
    /// </summary>
    public static string Label(this ProbeKind kind) => kind switch
    {
        ProbeKind.Tcp => "tcp",
        ProbeKind.Http => "http",
        ProbeKind.Https => "https",
        _ => "icmp",
    };

    /// <summary>
    /// The conventional port for this kind, or 0 where there is none — used only to decide when
    /// printing the port adds nothing.
    /// <para>
    /// TCP returns 0 deliberately. Its config default happens to be 443, but that is a starting
    /// value rather than a convention: a TCP probe is defined by the port it opens, so
    /// <c>tcp:443</c> is worth stating in a way that <c>https:443</c> is not.
    /// </para>
    /// </summary>
    public static int DefaultPort(this ProbeKind kind) => kind switch
    {
        ProbeKind.Http => 80,
        ProbeKind.Https => 443,
        _ => 0,
    };

    /// <summary>True when the port is meaningful — ICMP has none.</summary>
    public static bool UsesPort(this ProbeKind kind) => kind is not ProbeKind.Icmp;
}

public static class TargetStatusExtensions
{
    /// <summary>
    /// True when the probe reached the target.
    /// <para>
    /// <see cref="TargetStatus.Degraded"/> counts. It means the reply arrived and was slow, not
    /// that it failed, and every consumer of this predicate — the OK counter, the availability
    /// buckets, the rolling loss percentage, the recovery branch in
    /// <see cref="PingTarget.Record"/> — wants "did we get an answer", not "were we happy with
    /// it". Excluding it here would quietly recategorise a slow link as an outage and destroy the
    /// availability figures the degraded state exists to give context to.
    /// </para>
    /// </summary>
    public static bool IsOk(this TargetStatus s) => s is TargetStatus.Ok or TargetStatus.Degraded;

    /// <summary>True only for a reply that was also within its latency and loss thresholds.</summary>
    public static bool IsHealthy(this TargetStatus s) => s == TargetStatus.Ok;

    /// <summary>
    /// True when this outcome represents a real failure of the target and should increment the
    /// NOK counter. Paused/Suspended/Unknown are explicitly excluded — that exclusion is the
    /// whole point of having those states.
    /// </summary>
    public static bool IsFailure(this TargetStatus s) => s is TargetStatus.Timeout
        or TargetStatus.Unreachable
        or TargetStatus.DnsFail
        or TargetStatus.Refused
        or TargetStatus.HttpError;

    /// <summary>
    /// True when the target sent something back, even a refusal or an error page. The network up to
    /// it works, so nothing in front of it can be the reason.
    /// </summary>
    public static bool Answered(this TargetStatus s) =>
        s.IsOk() || s is TargetStatus.Refused or TargetStatus.HttpError;

    /// <summary>
    /// True when nothing is known about the target itself, so counters must not move: it is not being
    /// probed, or what stands in front of it is down.
    /// </summary>
    public static bool IsInactive(this TargetStatus s) => s is TargetStatus.Paused
        or TargetStatus.Blocked
        or TargetStatus.Suspended
        or TargetStatus.Unknown;

    /// <summary>
    /// Order for sorting by status, worst first: what is broken, then what is struggling, then what
    /// is not being watched, then what is fine. Beside the enum, and covered for every member by the
    /// self-test, because as a private list in the view it silently missed the two states added later.
    /// </summary>
    public static int SortRank(this TargetStatus s) => s switch
    {
        TargetStatus.Unreachable => 0,
        TargetStatus.DnsFail => 1,
        TargetStatus.Refused => 2,
        TargetStatus.HttpError => 3,
        TargetStatus.Timeout => 4,
        TargetStatus.Degraded => 5,
        TargetStatus.Blocked => 6,
        TargetStatus.Unknown => 7,
        TargetStatus.Suspended => 8,
        TargetStatus.Paused => 9,
        _ => 10,
    };

    /// <summary>
    /// Theme resource naming this status's colour. An HTTP error shares the refused colour: in both
    /// the host answered and the service did not.
    /// </summary>
    public static string BrushKey(this TargetStatus s) => s switch
    {
        TargetStatus.Ok => "StatusOkBrush",
        TargetStatus.Timeout => "StatusTimeoutBrush",
        TargetStatus.Unreachable => "StatusUnreachableBrush",
        TargetStatus.DnsFail => "StatusDnsBrush",
        TargetStatus.Refused or TargetStatus.HttpError => "StatusRefusedBrush",
        TargetStatus.Degraded => "StatusDegradedBrush",
        TargetStatus.Blocked => "StatusBlockedBrush",
        _ => "StatusIdleBrush",
    };

    /// <summary>Short label for the Status column.</summary>
    public static string Label(this TargetStatus s) => s switch
    {
        TargetStatus.Ok => "OK",
        TargetStatus.Timeout => "TIMEOUT",
        TargetStatus.Unreachable => "UNREACHABLE",
        TargetStatus.DnsFail => "DNS FAIL",
        TargetStatus.Refused => "REFUSED",
        TargetStatus.HttpError => "HTTP ERR",
        TargetStatus.Paused => "PAUSED",
        TargetStatus.Suspended => "SUSPENDED",
        TargetStatus.Degraded => "DEGRADED",
        TargetStatus.Blocked => "BEHIND",
        _ => "—",
    };

    /// <summary>
    /// Segoe Fluent Icons glyph. Paired with <see cref="Label"/> and colour so status is never
    /// conveyed by colour alone.
    /// </summary>
    public static string Glyph(this TargetStatus s) =>
        s == TargetStatus.Degraded ? DegradedGlyph : s == TargetStatus.Blocked ? BlockedGlyph : GlyphCore(s);

    /// <summary>Up arrow (U+E74A): look further up. From its codepoint, as below.</summary>
    private static readonly string BlockedGlyph = ((char)0xE74A).ToString();

    /// <summary>
    /// Stopwatch (U+E916), built from its codepoint rather than written as a literal.
    /// <para>
    /// Every glyph here lives in the Unicode Private Use Area, and PUA characters do not reliably
    /// survive being copied through tooling — they arrive as empty strings, which compiles happily
    /// and renders as a blank column. Constructing this one from its number means it cannot be
    /// lost in transit. The literals below predate that discovery and are left alone precisely so
    /// nothing rewrites them.
    /// </para>
    /// </summary>
    private static readonly string DegradedGlyph = ((char)0xE916).ToString();

    private static string GlyphCore(TargetStatus s) => s switch
    {
        TargetStatus.Ok => "",          // CheckMark
        TargetStatus.Timeout => "",     // Warning
        TargetStatus.Unreachable => "", // NetworkOffline
        TargetStatus.DnsFail => "",     // Error
        TargetStatus.Refused => "",     // Cancel
        TargetStatus.HttpError => "",   // Globe
        TargetStatus.Paused => "",      // Pause
        TargetStatus.Suspended => "",   // QuietHours
        _ => "",                        // Unknown
    };
}
