using System.Globalization;
using System.Text;

namespace PingBoard.Core;

/// <summary>Where an alert is delivered. Each is retried on its own.</summary>
public enum AlertChannel { Webhook, Email }

public enum AlertState
{
    /// <summary>Not delivered yet: about to be sent, or waiting for another try.</summary>
    Waiting,
    Sent,

    /// <summary>Given up on. <see cref="AlertRecord.Note"/> says why.</summary>
    Failed,

    /// <summary>Overtaken by events before it could be sent. <see cref="AlertRecord.Note"/> says which.</summary>
    Cancelled,
}

/// <summary>One alert to one channel, and what became of it. Immutable: a change makes a new one.</summary>
/// <param name="Queued">When it was handed over for delivery, which can be later than the event.</param>
/// <param name="LastAttempt">Null until it has been tried.</param>
/// <param name="Note">The last error, or why it was not sent. Empty when there is nothing to add.</param>
public sealed record AlertRecord(
    long Id,
    AlertChannel Channel,
    AlertPayload Payload,
    DateTimeOffset Queued,
    AlertState State = AlertState.Waiting,
    int Attempts = 0,
    DateTimeOffset? LastAttempt = null,
    string Note = "");

/// <summary>What one delivery attempt came to.</summary>
/// <param name="Error">Null on success, otherwise a short message fit to show.</param>
/// <param name="Permanent">The server answered and said no: trying the same thing again is pointless.</param>
/// <param name="Unreachable">Nothing answered, so no other alert would get through either.</param>
public readonly record struct SendResult(string? Error, bool Permanent = false, bool Unreachable = false);

/// <summary>
/// Alerts on their way out, and a record of those that have gone.
/// <para>
/// An alert used to be tried once. The commonest thing to be told about is the internet link going
/// down, and that is exactly when a webhook or a mail server cannot be reached, so the alert that
/// mattered most was the one most likely to be lost. A failed alert is now kept and tried again
/// for a day, across restarts, and says that it is late when it finally arrives.
/// </para>
/// <para>
/// Each channel has its own worker, so a mail server that hangs does not delay the webhook. The
/// caller of <see cref="Add"/> is the probe scheduler: nothing there touches the disk or the network.
/// Everything is bounded; see <see cref="MaxWaiting"/> and <see cref="MaxFinished"/>.
/// </para>
/// </summary>
public sealed class AlertOutbox : IAsyncDisposable
{
    /// <summary>
    /// Waiting alerts kept per channel. Past this the oldest goes: a few hundred unsent alerts are
    /// not a few hundred things to read, and the newest state is what matters.
    /// </summary>
    public const int MaxWaiting = 256;

    /// <summary>Finished alerts kept for the history, over both channels.</summary>
    public const int MaxFinished = 500;

    /// <summary>After this an alert is history, not news.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);

    private const string Header =
        "queued,channel,state,attempts,last,note,target,address,event,status,when,seconds,threshold,host,text";

    /// <summary>
    /// The wait after each failure in a row; the last repeats. It stops growing at fifteen minutes
    /// so that a link that comes back after a long outage is not followed by hours of silence.
    /// </summary>
    private static readonly TimeSpan[] DefaultDelays =
    [
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15),
    ];

    private sealed class Lane(AlertChannel channel)
    {
        public AlertChannel Channel { get; } = channel;
        public SemaphoreSlim Wake { get; } = new(0);
        public int Failures;

        /// <summary>Monotonic: a clock change must not postpone or hurry a retry.</summary>
        public long NotBeforeTick;
        public string? LastError;
    }

    private readonly Func<AlertChannel, AlertPayload, CancellationToken, Task<SendResult>> _send;
    private readonly Func<AlertChannel, bool> _enabled;
    private readonly TimeSpan[] _delays;
    private readonly string? _path;

    private readonly Lock _gate = new();
    private readonly Lock _fileGate = new();

    /// <summary>Oldest first.</summary>
    private readonly List<AlertRecord> _records = [];
    private readonly Lane[] _lanes = [new(AlertChannel.Webhook), new(AlertChannel.Email)];
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _workers;

    private long _nextId = 1;
    private int _version;
    private int _savedVersion;
    private volatile bool _completing;

    /// <param name="path">The file that keeps the record across restarts, or null for memory only.</param>
    /// <param name="send">Delivers one alert. Throws only when cancelled.</param>
    /// <param name="enabled">Whether a channel is switched on at the moment.</param>
    /// <param name="delays">The wait after each failure in a row. For tests.</param>
    public AlertOutbox(
        string? path,
        Func<AlertChannel, AlertPayload, CancellationToken, Task<SendResult>> send,
        Func<AlertChannel, bool> enabled,
        TimeSpan[]? delays = null)
    {
        _path = path;
        _send = send;
        _enabled = enabled;
        _delays = delays is { Length: > 0 } ? delays : DefaultDelays;

        Load();
        _workers = [.. _lanes.Select(lane => Task.Run(() => RunAsync(lane, _cts.Token)))];
    }

    /// <summary>Changes whenever the record does, so a view knows to redraw.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>Everything on record, newest first.</summary>
    public IReadOnlyList<AlertRecord> Snapshot()
    {
        lock (_gate)
        {
            var copy = _records.ToArray();
            Array.Reverse(copy);
            return copy;
        }
    }

    /// <summary>What is wrong with delivery at the moment, or null when nothing is.</summary>
    public string? Problem()
    {
        lock (_gate)
        {
            var error = _lanes.Where(l => _enabled(l.Channel)).Select(l => l.LastError).FirstOrDefault(e => e is not null);
            if (error is null) return null;

            var waiting = _records.Count(r => r.State == AlertState.Waiting);
            return waiting == 0 ? error : $"{waiting} alert{(waiting == 1 ? "" : "s")} not sent yet: {error}";
        }
    }

    /// <summary>When a channel that is failing is tried again, or null when it is not waiting to.</summary>
    public DateTimeOffset? NextTry(AlertChannel channel)
    {
        lock (_gate)
        {
            var lane = _lanes[(int)channel];
            var wait = lane.NotBeforeTick - Environment.TickCount64;
            return lane.Failures > 0 && wait > 0 ? DateTimeOffset.Now.AddMilliseconds(wait) : null;
        }
    }

    /// <summary>Hands an alert over for delivery on every channel that is switched on. Never blocks.</summary>
    public void Add(in AlertPayload payload)
    {
        lock (_gate)
        {
            foreach (var lane in _lanes)
            {
                if (!_enabled(lane.Channel)) continue;

                // The host came back before anyone could be told it had gone. The recovery says how
                // long it was down, so it tells the whole story in one message.
                if (payload.Ends is { } began && lane.Failures > 0)
                {
                    var (channel, target) = (lane.Channel, payload.Target);
                    CancelLocked(r => r.Channel == channel && r.Payload.Event == began && Same(r, target),
                        "recovered before it could be sent");
                }

                _records.Add(new AlertRecord(_nextId++, lane.Channel, payload, DateTimeOffset.Now));
                TrimLocked(lane.Channel);
                lane.Wake.Release();
            }

            _version++;
        }
    }

    /// <summary>Drops what is waiting about a target the board has stopped watching.</summary>
    public void Forget(string target)
    {
        lock (_gate) CancelLocked(r => Same(r, target), "the host was paused or removed");
    }

    public void Rename(string from, string to)
    {
        lock (_gate)
        {
            for (var i = 0; i < _records.Count; i++)
                if (Same(_records[i], from))
                    _records[i] = _records[i] with { Payload = _records[i].Payload with { Target = to } };
            _version++;
        }
    }

    /// <summary>
    /// Tries what is waiting now rather than when its turn comes: the settings were corrected, the
    /// machine woke, or the user asked.
    /// </summary>
    /// <param name="failedToo">Also give another chance to alerts given up on in the last day.</param>
    public void RetryNow(bool failedToo = false)
    {
        lock (_gate)
        {
            if (failedToo)
            {
                var oldest = DateTimeOffset.Now - GiveUpAfter;
                for (var i = 0; i < _records.Count; i++)
                    if (_records[i].State == AlertState.Failed && _records[i].Queued > oldest)
                        _records[i] = _records[i] with { State = AlertState.Waiting };
            }

            foreach (var lane in _lanes)
            {
                lane.NotBeforeTick = 0;
                lane.Wake.Release();
            }

            _version++;
        }
    }

    /// <summary>The old error described the old settings.</summary>
    public void SettingsChanged()
    {
        lock (_gate)
            foreach (var lane in _lanes)
                lane.LastError = null;

        RetryNow();
    }

    /// <summary>Clears the history. Alerts still waiting are kept, because they are not history yet.</summary>
    public void ClearFinished()
    {
        lock (_gate)
        {
            _records.RemoveAll(r => r.State != AlertState.Waiting);
            _version++;
        }

        Save();
    }

    private static bool Same(AlertRecord record, string target) =>
        string.Equals(record.Payload.Target, target, StringComparison.OrdinalIgnoreCase);

    private void CancelLocked(Func<AlertRecord, bool> which, string why)
    {
        for (var i = 0; i < _records.Count; i++)
            if (_records[i].State == AlertState.Waiting && which(_records[i]))
            {
                _records[i] = _records[i] with { State = AlertState.Cancelled, Note = why };
                _version++;
            }
    }

    private void TrimLocked(AlertChannel channel)
    {
        if (_records.Count(r => r.State == AlertState.Waiting && r.Channel == channel) > MaxWaiting)
        {
            var oldest = _records.FindIndex(r => r.State == AlertState.Waiting && r.Channel == channel);
            _records[oldest] = _records[oldest] with { State = AlertState.Failed, Note = "too many alerts were waiting" };
        }

        for (var extra = _records.Count(r => r.State != AlertState.Waiting) - MaxFinished; extra > 0; extra--)
            _records.RemoveAt(_records.FindIndex(r => r.State != AlertState.Waiting));
    }

    // ---------------------------------------------------------------- delivery

    private async Task RunAsync(Lane lane, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                Save();

                bool any;
                long wait;
                lock (_gate)
                {
                    any = _records.Exists(r => r.State == AlertState.Waiting && r.Channel == lane.Channel);
                    wait = lane.NotBeforeTick - Environment.TickCount64;
                }

                if (any && wait <= 0)
                {
                    await PassAsync(lane, ct).ConfigureAwait(false);
                    continue;
                }

                // Whatever is still waiting is on disk, and is tried again on the next start.
                if (_completing) return;

                await lane.Wake.WaitAsync(any ? TimeSpan.FromMilliseconds(wait) : Timeout.InfiniteTimeSpan, ct)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Save();      // shutting down mid-delivery: the alert stays waiting
        }
    }

    /// <summary>Tries everything waiting on a channel once, oldest first.</summary>
    private async Task PassAsync(Lane lane, CancellationToken ct)
    {
        long[] ids;
        lock (_gate)
            ids = [.. _records.Where(r => r.State == AlertState.Waiting && r.Channel == lane.Channel).Select(r => r.Id)];

        // A host whose earlier alert has not gone yet: sending the next would put them out of order.
        var stuck = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in ids)
        {
            AlertRecord? record;
            lock (_gate) record = _records.Find(r => r.Id == id);
            if (record is not { State: AlertState.Waiting } || stuck.Contains(record.Payload.Target)) continue;

            if (!_enabled(lane.Channel))
            {
                Update(id, r => r with { State = AlertState.Cancelled, Note = $"{lane.Channel.ToString().ToLowerInvariant()} alerts were switched off" });
                continue;
            }

            // Wall clock, unlike every other duration here: this one has to survive a restart.
            if (DateTimeOffset.Now - record.Queued > GiveUpAfter)
            {
                Update(id, r => r with
                {
                    State = AlertState.Failed,
                    Note = "gave up after 24 hours" + (r.Note.Length > 0 ? ": " + r.Note : ""),
                });
                continue;
            }

            SendResult result;
            try { result = await _send(lane.Channel, record.Payload, ct).ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Whatever it was, it must not end this worker: every later alert would wait for ever.
                result = new SendResult(ex.Message);
            }

            var error = result.Error;

            lock (_gate)
            {
                // One that got through does not clear the error of another still waiting.
                if (error is not null || stuck.Count == 0) lane.LastError = error;
                if (error is not null && !result.Permanent)
                {
                    lane.NotBeforeTick = Environment.TickCount64
                        + (long)_delays[Math.Min(lane.Failures, _delays.Length - 1)].TotalMilliseconds;
                }
            }

            Update(id, r => r with
            {
                // Cancelled while it was on its way: if it arrived it was sent, whatever we intended.
                State = error is null ? AlertState.Sent
                    : r.State != AlertState.Waiting ? r.State
                    : result.Permanent ? AlertState.Failed : AlertState.Waiting,
                Attempts = r.Attempts + 1,
                LastAttempt = DateTimeOffset.Now,
                Note = error ?? "",
            });

            if (error is null || result.Permanent) continue;

            stuck.Add(record.Payload.Target);
            if (result.Unreachable) break;
        }

        lock (_gate)
        {
            if (stuck.Count > 0) lane.Failures++;
            else (lane.Failures, lane.NotBeforeTick) = (0, 0);
        }
    }

    private void Update(long id, Func<AlertRecord, AlertRecord> change)
    {
        lock (_gate)
        {
            var index = _records.FindIndex(r => r.Id == id);
            if (index < 0) return;
            _records[index] = change(_records[index]);
            _version++;
        }
    }

    // ---------------------------------------------------------------- the file

    /// <summary>Best-effort, like the outage log: a file that cannot be written must not stop an alert.</summary>
    private void Save()
    {
        if (_path is null) return;

        lock (_fileGate)
        {
            AlertRecord[] records;
            int version;
            lock (_gate)
            {
                if (_version == _savedVersion) return;
                records = [.. _records];
                version = _version;
            }

            var sb = new StringBuilder().AppendLine(Header);
            foreach (var record in records) sb.AppendLine(Format(record));

            try
            {
                var temp = _path + ".tmp";
                File.WriteAllText(temp, sb.ToString(), Encoding.UTF8);
                File.Move(temp, _path, overwrite: true);
                _savedVersion = version;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still marked as unsaved, so the next change or retry writes it.
            }
        }
    }

    private void Load()
    {
        if (_path is null) return;

        try
        {
            if (!File.Exists(_path)) return;
            foreach (var line in File.ReadLines(_path, Encoding.UTF8))
                if (TryParse(line, _nextId, out var record))
                {
                    _records.Add(record);
                    _nextId++;
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Starts empty. The record of old alerts is not worth holding up new ones for.
        }

        foreach (var lane in _lanes) TrimLocked(lane.Channel);
    }

    private static string Format(AlertRecord r) => string.Join(',',
        r.Queued.ToString("o", CultureInfo.InvariantCulture),
        r.Channel.ToString(),
        r.State.ToString(),
        r.Attempts.ToString(CultureInfo.InvariantCulture),
        r.LastAttempt?.ToString("o", CultureInfo.InvariantCulture) ?? "",
        Escape(r.Note),
        Escape(r.Payload.Target),
        Escape(r.Payload.Address),
        r.Payload.Event,
        Escape(r.Payload.Status),
        r.Payload.When.ToString("o", CultureInfo.InvariantCulture),
        r.Payload.OutageSeconds.ToString("0.###", CultureInfo.InvariantCulture),
        r.Payload.Threshold.ToString(CultureInfo.InvariantCulture),
        Escape(r.Payload.Host),
        Escape(r.Payload.Text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)));

    /// <summary>A server's error text can run over several lines; a record is one.</summary>
    private static string Escape(string value) =>
        OutageStore.Escape(value.Replace('\r', ' ').Replace('\n', ' '));

    private static bool TryParse(string line, long id, out AlertRecord record)
    {
        record = null!;
        var f = OutageStore.SplitCsv(line);

        if (f.Count < 14
            || !Time(f[0], out var queued) || !Time(f[10], out var when)
            || !Enum.TryParse<AlertChannel>(f[1], out var channel) || !Enum.IsDefined(channel)
            || !Enum.TryParse<AlertState>(f[2], out var state) || !Enum.IsDefined(state)
            || !int.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out var attempts)
            || !double.TryParse(f[11], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !int.TryParse(f[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold))
        {
            return false;
        }

        record = new AlertRecord(id, channel,
            new AlertPayload(f[6], f[7], f[8], f[9], when, seconds, threshold, f[13])
                { Text = f.Count > 14 ? Lines(f[14]) : "" },
            queued, state, attempts, Time(f[4], out var last) ? last : null, f[5]);
        return true;

        // One pass, so that a backslash typed before an "n" is not read as a line break.
        static string Lines(string text)
        {
            var sb = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length; i++)
                sb.Append(text[i] == '\\' && i + 1 < text.Length ? (text[++i] == 'n' ? '\n' : text[i]) : text[i]);
            return sb.ToString();
        }

        static bool Time(string text, out DateTimeOffset value) => DateTimeOffset.TryParse(
            text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
    }

    public async ValueTask DisposeAsync()
    {
        _completing = true;
        foreach (var lane in _lanes) lane.Wake.Release();

        // A brief chance for whatever has just been queued. Worth a moment on shutdown, not worth
        // hanging the app: what does not make it stays waiting in the file.
        try { await Task.WhenAll(_workers).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException) { /* cancelled below */ }

        await _cts.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(_workers).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
        catch (TimeoutException) { /* a send that ignores cancellation; its alert is already on disk */ }

        Save();
        _cts.Dispose();
    }
}
