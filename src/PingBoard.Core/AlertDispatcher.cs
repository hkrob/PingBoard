using System.Net.Mail;
using System.Text;

namespace PingBoard.Core;

/// <summary>
/// Delivers transition alerts to the configured sinks, off the probe path.
/// <para>
/// Everything here is built around one rule: <b>a slow or dead alert endpoint must never affect
/// monitoring.</b> An SMTP server that stops answering blocks for the full TCP timeout, and a
/// webhook pointed at a host that is itself down blocks for longer. Sending inline from the
/// transition callback would put that latency on the scheduler's thread — so an outage on the
/// alerting path would degrade the very thing raising the alerts. This class decides what is worth
/// sending and knows how to send it; <see cref="AlertOutbox"/> does the sending, on its own
/// workers, and tries again when it fails.
/// </para>
/// </summary>
public sealed class AlertDispatcher : IAsyncDisposable
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly AlertOutbox _outbox;
    private readonly Lock _gate = new();

    /// <summary>
    /// Last alert time per target and kind, for the flap suppression window. Per kind because a
    /// "degraded" and the "down" that follows it are two pieces of news: keyed by target alone, the
    /// first swallowed the second.
    /// </summary>
    private readonly Dictionary<string, long> _lastSentTick = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Alerts that arrived inside the window, waiting for it to end. Held rather than dropped: a
    /// host that dropped, recovered and dropped again for good used to lose its second "down", so
    /// the last word anyone received was "recovered". At most one per target and kind.
    /// </summary>
    private readonly Dictionary<string, (StateTransition Transition, string Address)> _held =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Fires when the earliest held alert is due. Idle while nothing is held.</summary>
    private readonly Timer _heldTimer;

    private volatile AlertSettings _settings;

    /// <param name="historyPath">Keeps unsent alerts and the history across restarts; null for memory only.</param>
    /// <param name="retryDelays">The wait after each failure in a row. For tests.</param>
    public AlertDispatcher(AlertSettings settings, string? historyPath = null, TimeSpan[]? retryDelays = null)
    {
        _settings = settings;
        _heldTimer = new Timer(_ => ReleaseHeld(all: false));
        _outbox = new AlertOutbox(historyPath, SendAsync, IsEnabled, retryDelays);
    }

    /// <summary>What has been sent, what is waiting, and what was given up on.</summary>
    public AlertOutbox Outbox => _outbox;

    private bool IsEnabled(AlertChannel channel) =>
        channel == AlertChannel.Webhook ? _settings.WebhookEnabled : _settings.EmailEnabled;

    public void ApplySettings(AlertSettings settings)
    {
        lock (_gate) _settings = settings;

        _outbox.SettingsChanged();

        // A shorter window may make something due now.
        ReleaseHeld(all: false);
    }

    /// <summary>
    /// Drops anything held for a target the board has stopped watching: a "down" for a host the
    /// user has just removed or paused is not news.
    /// </summary>
    public void Forget(string target)
    {
        lock (_gate)
            foreach (var kind in Enum.GetValues<TransitionKind>())
                _held.Remove(KeyOf(target, kind));

        _outbox.Forget(target);
    }

    /// <summary>Carries a held alert, and the window it waits for, to a renamed target.</summary>
    public void Rename(string from, string to)
    {
        lock (_gate)
        {
            foreach (var kind in Enum.GetValues<TransitionKind>())
            {
                var (old, renamed) = (KeyOf(from, kind), KeyOf(to, kind));
                if (_lastSentTick.Remove(old, out var last)) _lastSentTick[renamed] = last;
                if (_held.Remove(old, out var held))
                    _held[renamed] = (held.Transition with { TargetName = to }, held.Address);
            }
        }

        _outbox.Rename(from, to);
    }

    private static string KeyOf(string target, TransitionKind kind) => $"{(int)kind}:{target}";

    /// <summary>
    /// Queues a transition for delivery. Returns immediately and never throws — the caller is the
    /// probe scheduler, and nothing on this path may interrupt monitoring.
    /// </summary>
    public void Enqueue(in StateTransition transition, string address)
    {
        // Before every filter: whatever ends the episode also cancels an alert for it that was
        // never sent, and then has nothing of its own to close.
        if (transition.Up)
        {
            lock (_gate)
            {
                if (_held.Remove(KeyOf(transition.TargetName, transition.Kind))) return;
            }
        }

        var settings = _settings;
        if (!settings.AnyEnabled) return;

        // One switch per event (NotifyPolicy). A superseded transition is bookkeeping for the
        // outage log, not news, and no setting announces it.
        if (!NotifyPolicy.Allows(settings.Events, transition)) return;

        if (HoldIfWithinCooldown(transition, address, settings)) return;

        _outbox.Add(AlertPayload.From(transition, address));
    }

    /// <summary>Queues a weekly summary. No event switch or cooldown applies to it.</summary>
    public void EnqueueSummary(in AlertPayload payload) => _outbox.Add(payload);

    /// <summary>
    /// True when this target alerted too recently, in which case the alert is held until the window
    /// ends — see <see cref="_held"/>. A recovery is never held: it closes an alert the user has
    /// already been shown, and leaving that dangling is worse than one extra message.
    /// </summary>
    private bool HoldIfWithinCooldown(in StateTransition transition, string address, AlertSettings settings)
    {
        if (settings.MinIntervalSeconds <= 0 || transition.Up) return false;

        var now = Environment.TickCount64;
        var window = (long)settings.MinIntervalSeconds * 1000;

        var key = KeyOf(transition.TargetName, transition.Kind);

        lock (_gate)
        {
            if (_lastSentTick.TryGetValue(key, out var last) && now - last < window)
            {
                _held[key] = (transition, address);
                ScheduleHeldLocked();
                return true;
            }

            _lastSentTick[key] = now;
            return false;
        }
    }

    /// <summary>Sends every held alert whose window has ended, or every one of them at shutdown.</summary>
    private void ReleaseHeld(bool all)
    {
        lock (_gate)
        {
            var settings = _settings;
            var now = Environment.TickCount64;
            var window = (long)settings.MinIntervalSeconds * 1000;

            foreach (var (key, held) in _held.ToArray())
            {
                if (!all && _lastSentTick.TryGetValue(key, out var last) && now - last < window) continue;

                _held.Remove(key);

                // Asked again, because the settings may have changed while it waited.
                if (!settings.AnyEnabled || !NotifyPolicy.Allows(settings.Events, held.Transition))
                {
                    continue;
                }

                _lastSentTick[key] = now;
                _outbox.Add(AlertPayload.From(held.Transition, held.Address));
            }

            ScheduleHeldLocked();
        }
    }

    private void ScheduleHeldLocked()
    {
        if (_held.Count == 0) return;

        var window = (long)_settings.MinIntervalSeconds * 1000;
        var due = _held.Keys.Min(key => _lastSentTick.GetValueOrDefault(key) + window);
        try { _heldTimer.Change(Math.Max(1, due - Environment.TickCount64), Timeout.Infinite); }
        catch (ObjectDisposedException) { /* shutting down: DisposeAsync has released them already */ }
    }

    private Task<SendResult> SendAsync(AlertChannel channel, AlertPayload payload, CancellationToken ct)
    {
        payload = payload with { Late = DateTimeOffset.Now - payload.When > LateAfter };
        return channel == AlertChannel.Webhook
            ? PostWebhookAsync(payload, _settings, ct)
            : SendMailAsync(payload, _settings, ct);
    }

    /// <summary>Past this an alert says when it happened, or it reads as news of this minute.</summary>
    private static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(2);

    private static async Task<SendResult> PostWebhookAsync(AlertPayload payload, AlertSettings settings, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(settings.TimeoutMs);

            using var request = new HttpRequestMessage(HttpMethod.Post, settings.WebhookUrl)
            {
                Content = new StringContent(payload.ToJson(), Encoding.UTF8, "application/json"),
            };

            var authorization = ProtectedValue.Unprotect(settings.WebhookAuthorization);
            if (authorization.Length > 0)
                request.Headers.TryAddWithoutValidation("Authorization", authorization);

            using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);

            if (response.IsSuccessStatusCode) return default;

            // A 4xx is the server refusing this request, which will be the same request next time.
            // The exceptions are "too slow" and "too many", which ask for exactly a later try.
            var code = (int)response.StatusCode;
            return new SendResult($"webhook returned {code} {response.ReasonPhrase}",
                Permanent: code is >= 400 and < 500 and not (408 or 425 or 429));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new SendResult($"webhook timed out after {settings.TimeoutMs} ms", Unreachable: true);
        }
        catch (HttpRequestException ex)
        {
            return new SendResult("webhook failed: " + ex.Message, Unreachable: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            return new SendResult("webhook failed: " + ex.Message, Permanent: true);
        }
    }

    private static async Task<SendResult> SendMailAsync(AlertPayload payload, AlertSettings settings, CancellationToken ct)
    {
        try
        {
            using var client = new SmtpClient(settings.SmtpHost, settings.SmtpPort)
            {
                EnableSsl = settings.SmtpUseStartTls,
                Timeout = settings.TimeoutMs,
                DeliveryMethod = SmtpDeliveryMethod.Network,
            };

            var password = ProtectedValue.Unprotect(settings.SmtpPassword);
            if (settings.SmtpUser.Length > 0)
            {
                client.UseDefaultCredentials = false;
                client.Credentials = new System.Net.NetworkCredential(settings.SmtpUser, password);
            }

            using var message = new MailMessage(settings.EmailFrom, settings.EmailTo)
            {
                Subject = payload.Summary(),
                Body = payload.Body(),
                IsBodyHtml = false,
            };

            await client.SendMailAsync(message, ct).ConfigureAwait(false);
            return default;
        }
        catch (SmtpException ex)
        {
            // 5xx is the server's final answer (no such mailbox, not signed in). Anything else is
            // busy, or never answered.
            var code = (int)ex.StatusCode;
            return new SendResult("email failed: " + Innermost(ex),
                Permanent: code is >= 500 and < 600, Unreachable: code < 0);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException and not ObjectDisposedException)
        {
            return new SendResult("email failed: " + ex.Message, Permanent: true);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or ObjectDisposedException
                                      || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new SendResult("email failed: " + ex.Message, Unreachable: true);
        }
    }

    /// <summary>"Failure sending mail." on its own says nothing; what caused it is one level down.</summary>
    private static string Innermost(Exception ex)
    {
        while (ex.InnerException is { } inner) ex = inner;
        return ex.Message;
    }

    /// <summary>
    /// Sends one alert immediately and reports the result, for the settings dialog's Test button.
    /// Bypasses the queue and the cooldown — the user is standing there waiting for an answer.
    /// </summary>
    /// <param name="summary">Sent instead of the made-up alert, when given.</param>
    public async Task<string?> SendTestAsync(AlertSettings settings, CancellationToken ct, AlertPayload? summary = null)
    {
        var payload = summary ?? new AlertPayload(
            Target: "test",
            Address: "0.0.0.0",
            Event: "down",
            Status: "TIMEOUT",
            When: DateTimeOffset.Now,
            OutageSeconds: 0,
            Threshold: settings.MinIntervalSeconds,
            Host: Environment.MachineName);

        string? error = null;
        if (settings.WebhookEnabled) error = (await PostWebhookAsync(payload, settings, ct).ConfigureAwait(false)).Error;
        if (settings.EmailEnabled) error = (await SendMailAsync(payload, settings, ct).ConfigureAwait(false)).Error ?? error;
        if (!settings.AnyEnabled) error = "no alert sink is enabled";

        return error;
    }

    public async ValueTask DisposeAsync()
    {
        // Held alerts go out now: the host is down as far as anyone knows, and there will be no
        // later in which to say so.
        await _heldTimer.DisposeAsync().ConfigureAwait(false);
        ReleaseHeld(all: true);

        await _outbox.DisposeAsync().ConfigureAwait(false);
    }
}
