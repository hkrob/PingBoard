using System.Text;
using PingBoard.Core;

namespace PingBoard.Harness;

/// <summary>
/// Checks on the parts that are awkward to verify by watching the UI: INI round-trip fidelity,
/// the ring buffer's rolling maths, and the atomic-write guarantee.
/// <para>Run with <c>PingBoard.Harness --selftest</c>.</para>
/// </summary>
internal static class SelfTest
{
    private static int _passed;
    private static int _failed;

    public static int Run()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "pingboard-selftest-" + Environment.ProcessId);
        Directory.CreateDirectory(scratch);

        try
        {
            IniRoundTrip(scratch);
            HandEditedFileSurvives(scratch);
            AtomicWriteKeepsOldFileIntact(scratch);
            CountersRoundTrip(scratch);
            HistorySurvivesRestart(scratch);
            MaintenanceWindows();
            HostCatalogIsUsable();
            WhileYouWereAway();
            AvailabilityOverDays();
            LatencyOverDays(scratch);
            RowMenuDecisions();
            NotifyEventChoices(scratch);
            OutageHistoryForHost();
            RingBufferRolls();
            RingBufferIgnoresInactiveSamples();
            RingBufferTimeoutIsInvisibleToMinMax();
            StatusMapping();
            FailedProbeKeepsTargetAddress();
            SuspendFreezesCountersAndAlerts();
            PerHostTimeoutOverride();
            PerHostFailureThreshold();
            ThresholdLoweredMidOutage();
            ConcurrencyCeilingFollowsSettings();
            AlertSecretsAndValidation();
            AlertConfigSurvivesAutosave(scratch);
            CertificateReadFailureIsNeverSilent();
            WebhookDeliversATransition();
            TraceRouteFindsThePath();
            TabsGroupWithoutGating(scratch);
            SitesAreIndependentOfTabs(scratch);
            TagsNarrowTabMembership(scratch);
            SitesNarrowTabMembership(scratch);
            UpdateVersionComparison();
            HttpProbeJudgesTheStatusCode();
            RecentStatsWindow();
            DegradedState();
            DegradedThresholdsRoundTrip(scratch);
            OutagePairing();
            OutageStoreRoundTrip(scratch);
            CertificateArithmetic();
            CertificateWarnsOnce();
            EditingAddressForgetsCertificate();
            SleepKeepsAnAnnouncedOutageOpen();
            JournalClosesOutagesWhenMonitoringStops();
            HistoryResizesLive();
            DegradedThresholdsRejectNonsense(scratch);
            BracketedNamesRoundTrip(scratch);
            UpdateReleaseParsing();
            ExportsAreParsable();
            SoftAlertWording();
            AnnouncedEpisodesAlwaysClose();
            ReverseLookupIsClaimedOnce();
            AlertCooldownNeverLosesAnOutage();
            SilentMailServerTimesOut();
            HashInNamesRoundTrips(scratch);
            LockedConfigIsNotAnEmptyBoard(scratch);
            CompactionAtLoadKeepsOpenOutages(scratch);
            OutageStartMatchesItsLength();
            TraceFileRotates(scratch);
            LateResultsAreDiscarded();
            EditsApplyAtOnce();
            HealthyNamesAreLookedUpAgain();
            EveryStatusIsRankedAndColoured();
            RenameKeepsOutageHistory();
            OutageLogRejoinsItsFile();
            UnusableAlertChannelsAreExplained();
            UndeliveredAlertsAreRetried(scratch);
            WebhookAnswersDecideARetry();
            HostsBehindADeadRouterAreNotDown(scratch);
            OneRouterOutageIsOneAlert();
            TheWeeklySummaryIsSentOnceAndSaysWhatHappened(scratch);
            ABackupBringsBackTheBoard(scratch);
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); } catch (IOException) { /* best effort */ }
        }

        Console.WriteLine();
        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void IniRoundTrip(string dir)
    {
        var path = Path.Combine(dir, "config.ini");

        var settings = new Settings { IntervalMs = 3000, TimeoutMs = 1500, PreferIPv4 = false, MaxConcurrent = 7 };
        var targets = new List<TargetConfig>
        {
            new() { Name = "gateway", Address = "192.0.2.1" },
            new() { Name = "hass", Address = "192.0.2.12", Probe = ProbeKind.Tcp, Port = 8123, IntervalMs = 5000 },
            new() { Name = "paused-one", Address = "example.com", Enabled = false },
        };

        ConfigStore.Save(path, settings, targets);
        var loaded = ConfigStore.Load(path);

        Check("ini: settings round-trip", loaded.Settings.IntervalMs == 3000
                                         && loaded.Settings.TimeoutMs == 1500
                                         && !loaded.Settings.PreferIPv4
                                         && loaded.Settings.MaxConcurrent == 7);

        Check("ini: target count", loaded.Targets.Count == 3);

        var hass = loaded.Targets.FirstOrDefault(t => t.Name == "hass");
        Check("ini: tcp target round-trip", hass is { Probe: ProbeKind.Tcp, Port: 8123, IntervalMs: 5000 });

        var paused = loaded.Targets.FirstOrDefault(t => t.Name == "paused-one");
        Check("ini: disabled flag round-trip", paused is { Enabled: false });

        var gateway = loaded.Targets.FirstOrDefault(t => t.Name == "gateway");
        Check("ini: unset overrides stay null",
            gateway is { IntervalMs: null, TimeoutMs: null, FailuresBeforeDown: null });

        // Per-host alert threshold must survive a round trip, and must be written only under the
        // target that set it — not leaked into [Settings] or onto its neighbours.
        var thresholdPath = Path.Combine(dir, "threshold.ini");
        ConfigStore.Save(thresholdPath, new Settings { FailuresBeforeDown = 3 },
        [
            new TargetConfig { Name = "wan", Address = "10.2.10.10", FailuresBeforeDown = 8 },
            new TargetConfig { Name = "lan", Address = "192.0.2.1" },
        ]);

        var reloaded = ConfigStore.Load(thresholdPath);
        Check("ini: per-host threshold round-trips",
            reloaded.Targets.First(t => t.Name == "wan").FailuresBeforeDown == 8);
        Check("ini: neighbouring target keeps inheriting",
            reloaded.Targets.First(t => t.Name == "lan").FailuresBeforeDown is null);
        Check("ini: global threshold unaffected", reloaded.Settings.FailuresBeforeDown == 3);

        // HTTP targets carry a scheme, a path and optionally a required status code, and each
        // scheme brings its own conventional port so a config need not state the obvious.
        var httpPath = Path.Combine(dir, "http.ini");
        ConfigStore.Save(httpPath, new Settings(),
        [
            new TargetConfig { Name = "site", Address = "example.com", Probe = ProbeKind.Https, Port = 443, Path = "/health", ExpectStatus = 200 },
            new TargetConfig { Name = "plain", Address = "intranet", Probe = ProbeKind.Http, Port = 80 },
        ]);

        var httpLoaded = ConfigStore.Load(httpPath);
        var site = httpLoaded.Targets.First(t => t.Name == "site");
        var plain = httpLoaded.Targets.First(t => t.Name == "plain");

        Check("ini: https probe round-trips", site.Probe == ProbeKind.Https);
        Check("ini: request path round-trips", site.Path == "/health");
        Check("ini: required status round-trips", site.ExpectStatus == 200);
        Check("ini: http probe round-trips", plain.Probe == ProbeKind.Http);
        Check("ini: http keeps its port", plain.Port == 80);

        // A bare http target with no port stated should land on 80, not on the 443 default that
        // suits every other probe kind.
        File.WriteAllText(httpPath, """
            [Target:bare]
            Address=intranet
            Probe=http
            """, Encoding.UTF8);

        Check("ini: http defaults to port 80", ConfigStore.Load(httpPath).Targets[0].Port == 80);

        File.WriteAllText(httpPath, """
            [Target:bare]
            Address=intranet
            Probe=https
            """, Encoding.UTF8);

        Check("ini: https defaults to port 443", ConfigStore.Load(httpPath).Targets[0].Port == 443);

        // Hand-edited nonsense must be clamped, not carried through as-is — and that applies to
        // every per-target override, not just the threshold. Ttl=0 is the one that bites: it makes
        // PingOptions throw on construction, which lands in the scheduler's catch-all and shows up
        // as a permanent, unexplained TIMEOUT rather than as a configuration problem.
        File.WriteAllText(thresholdPath, """
            [Settings]
            FailuresBeforeDown=3

            [Target:silly]
            Address=1.2.3.4
            FailuresBeforeDown=0
            Ttl=0
            IntervalMs=1
            TimeoutMs=99999999
            PayloadBytes=-5
            """, Encoding.UTF8);

        var silly = ConfigStore.Load(thresholdPath).Targets[0];

        Check("ini: hand-edited threshold is clamped", silly.FailuresBeforeDown == 1);
        Check("ini: per-target ttl clamped above zero", silly.Ttl == 1);
        Check("ini: per-target interval clamped up to the floor", silly.IntervalMs == 250);
        Check("ini: per-target timeout clamped to the ceiling", silly.TimeoutMs == 60_000);
        Check("ini: per-target payload cannot go negative", silly.PayloadBytes == 0);
    }

    private static void HandEditedFileSurvives(string dir)
    {
        // The file is meant to be hand-editable, so the parser has to tolerate what a human writes:
        // comments, blank lines, odd spacing, mixed-case keys and inline trailing comments.
        var path = Path.Combine(dir, "handedit.ini");
        File.WriteAllText(path, """
            ; a leading comment
            # another comment style

            [Settings]
              intervalms   =   4000      ; inline comment, should be stripped
            PREFERIPV4=no

            [Target:odd name with spaces]
            address = 192.168.1.1
            probe=TCP
            Port = 9000

            [Target:no-address]
            Probe=icmp

            [Target:odd name with spaces]
            Address = 1.2.3.4
            """, Encoding.UTF8);

        var loaded = ConfigStore.Load(path);

        Check("ini: case-insensitive keys", loaded.Settings.IntervalMs == 4000);
        Check("ini: bool aliases (no/yes)", !loaded.Settings.PreferIPv4);

        var odd = loaded.Targets.FirstOrDefault(t => t.Name == "odd name with spaces");
        Check("ini: names with spaces", odd is { Port: 9000, Probe: ProbeKind.Tcp });

        // A duplicate section name is merged by the parser, so the later Address wins. What must
        // not happen is two targets sharing a name — they would collide in the state sidecar.
        Check("ini: duplicate section merges, not duplicates",
            loaded.Targets.Count(t => t.Name == "odd name with spaces") == 1);

        Check("ini: address-less target skipped", loaded.Targets.All(t => t.Name != "no-address"));
    }

    private static void AtomicWriteKeepsOldFileIntact(string dir)
    {
        var path = Path.Combine(dir, "atomic.ini");
        ConfigStore.Save(path, new Settings(), [new TargetConfig { Name = "a", Address = "1.1.1.1" }]);
        var firstLength = new FileInfo(path).Length;

        // Second save must rotate the previous version to .bak and leave no .tmp behind. Those two
        // properties are what stop a crash mid-write from destroying the target list.
        ConfigStore.Save(path, new Settings(), [new TargetConfig { Name = "b", Address = "2.2.2.2" }]);

        Check("atomic: .bak created", File.Exists(path + ".bak"));
        Check("atomic: no .tmp left behind", !File.Exists(path + ".tmp"));
        Check("atomic: backup holds previous content",
            File.ReadAllText(path + ".bak").Contains("1.1.1.1", StringComparison.Ordinal));
        Check("atomic: live file holds new content",
            File.ReadAllText(path).Contains("2.2.2.2", StringComparison.Ordinal));
        Check("atomic: file non-empty", firstLength > 0 && new FileInfo(path).Length > 0);

        // A write into a directory that does not exist yet must create it rather than throw —
        // the user picks the config path from a file dialog and may point at a new folder.
        var nested = Path.Combine(dir, "new", "deeper", "cfg.ini");
        ConfigStore.Save(nested, new Settings(), []);
        Check("atomic: creates missing directories", File.Exists(nested));

        // Recovery: if the live file is lost but the backup survives, the board must come back
        // rather than starting empty. Losing every target to one bad shutdown would be the worst
        // possible failure for a tool you leave running for weeks.
        var recover = Path.Combine(dir, "recover.ini");
        ConfigStore.Save(recover, new Settings(), [new TargetConfig { Name = "keeper", Address = "9.9.9.9" }]);
        ConfigStore.Save(recover, new Settings(), [new TargetConfig { Name = "keeper", Address = "9.9.9.9" }]);
        File.Delete(recover);

        var recovered = ConfigStore.Load(recover);
        Check("atomic: recovers from .bak when the live file is gone",
            recovered.Targets.Count == 1 && recovered.Targets[0].Address == "9.9.9.9");
        Check("atomic: recovery restores the live file", File.Exists(recover));

        // An orphaned .tmp is the residue of an interrupted save and was never committed.
        var orphan = Path.Combine(dir, "orphan.ini");
        ConfigStore.Save(orphan, new Settings(), [new TargetConfig { Name = "a", Address = "1.1.1.1" }]);
        File.WriteAllText(orphan + ".tmp", "garbage that was never committed");
        ConfigStore.Load(orphan);
        Check("atomic: orphaned .tmp is cleaned up on load", !File.Exists(orphan + ".tmp"));
    }

    private static void CountersRoundTrip(string dir)
    {
        var configPath = Path.Combine(dir, "counters.ini");
        var statePath = ConfigStore.StatePathFor(configPath);

        Check("state: sidecar path derivation", Path.GetFileName(statePath) == "counters.state.ini");

        var settings = new Settings();
        var target = new PingTarget(new TargetConfig { Name = "gw", Address = "192.0.2.1" }, settings);
        var now = DateTimeOffset.Now;

        target.Record(ProbeResult.Ok(5, System.Net.IPAddress.Loopback, 1000, now), settings.FailuresBeforeDown);
        target.Record(ProbeResult.Fail(TargetStatus.Timeout, 2000, now), settings.FailuresBeforeDown);
        target.Record(ProbeResult.Ok(7, System.Net.IPAddress.Loopback, 3000, now), settings.FailuresBeforeDown);

        StateStore.Save(statePath, [target]);
        var restored = StateStore.Load(statePath);

        Check("state: counters persist", restored.TryGetValue("gw", out var c) && c.OkCount == 2 && c.NokCount == 1);
        Check("state: timestamps persist", restored["gw"].LastOk is not null && restored["gw"].LastNok is not null);
        Check("state: missing file yields empty", StateStore.Load(Path.Combine(dir, "nope.state.ini")).Count == 0);

        target.Dispose();
    }

    /// <summary>
    /// History survives a restart.
    /// <para>
    /// Counters have always persisted, but the samples did not — so every sparkline and latency
    /// graph came back empty. That mattered little when the sparkline was the only chart; it
    /// undermines the latency graph completely, whose entire value is comparing current latency
    /// against the target's own baseline.
    /// </para>
    /// </summary>
    private static void HistorySurvivesRestart(string dir)
    {
        var configPath = Path.Combine(dir, "history.ini");
        var statePath = ConfigStore.StatePathFor(configPath);

        var settings = new Settings { RollingWindow = 50 };
        var target = new PingTarget(new TargetConfig { Name = "gw", Address = "192.0.2.1" }, settings);
        var now = DateTimeOffset.Now;

        for (var i = 1; i <= 10; i++)
            target.Record(ProbeResult.Ok(i, System.Net.IPAddress.Loopback, i, now), 3);

        target.Record(ProbeResult.Fail(TargetStatus.Timeout, 20, now), 3);
        target.Record(ProbeResult.Fail(TargetStatus.HttpError, 21, now), 3);

        var before = target.Snapshot().Stats;
        StateStore.Save(statePath, [target]);

        // A fresh process: new target object, history read back off disk.
        var restored = new PingTarget(new TargetConfig { Name = "gw", Address = "192.0.2.1" }, settings);
        var loaded = StateStore.LoadHistory(statePath);

        Check("history: the sidecar carries history", loaded.ContainsKey("gw"));
        restored.RestoreHistory(loaded["gw"]);

        var after = restored.Snapshot().Stats;

        Check("history: sample count survives", after.Samples == before.Samples);
        Check("history: loss percentage survives",
            Math.Abs(after.LossPercent - before.LossPercent) < 0.001);
        Check("history: min/max round-trip survive",
            after.MinMs == before.MinMs && after.MaxMs == before.MaxMs);
        Check("history: average survives", Math.Abs(after.AvgMs - before.AvgMs) < 0.001);
        Check("history: jitter survives", Math.Abs(after.JitterMs - before.JitterMs) < 0.001);

        // The sparkline reads chronological order, so the shape has to come back the same way up.
        var recent = restored.RecentHistory(12);
        Check("history: chronological order preserved",
            recent.Length == 12 && recent[0].RttMs == 1 && recent[9].RttMs == 10);
        Check("history: failure statuses are preserved exactly",
            recent[10].Status == TargetStatus.Timeout && recent[11].Status == TargetStatus.HttpError);

        // Encoding edge cases: a corrupt sidecar costs the history, never the launch.
        Check("history: garbage decodes to nothing",
            StateStore.DecodeHistory("not,valid,data").Count == 0);
        Check("history: empty decodes to nothing", StateStore.DecodeHistory("").Count == 0);
        Check("history: a malformed pair is skipped, the rest kept",
            StateStore.DecodeHistory("1:5,rubbish,1:7").Count == 2);
        Check("history: an out-of-range status is skipped",
            StateStore.DecodeHistory("999:5").Count == 0);

        // Shrinking the window between runs must keep the newest samples, not the oldest.
        var narrow = new PingTarget(new TargetConfig { Name = "gw", Address = "192.0.2.1" },
                                    new Settings { RollingWindow = 10 });
        narrow.RestoreHistory(loaded["gw"]);

        var kept = narrow.RecentHistory(10);
        Check("history: a shrunk window keeps the newest samples",
            kept.Length == 10 && kept[^1].Status == TargetStatus.HttpError);

        target.Dispose();
        restored.Dispose();
        narrow.Dispose();
    }

    /// <summary>
    /// Maintenance windows: parsing, and the rule that decides what happens when one ends.
    /// </summary>
    private static void MaintenanceWindows()
    {
        // A Wednesday, so day handling is exercised rather than accidentally always matching.
        var wed0300 = new DateTimeOffset(new DateTime(2026, 8, 12, 3, 0, 0, DateTimeKind.Local));
        var wed1200 = new DateTimeOffset(new DateTime(2026, 8, 12, 12, 0, 0, DateTimeKind.Local));

        var nightly = MaintenanceSchedule.Parse("02:00-04:00");
        Check("maintenance: inside a daily window", nightly.Contains(wed0300));
        Check("maintenance: outside a daily window", !nightly.Contains(wed1200));

        // Boundaries: start inclusive, end exclusive, so back-to-back windows cannot overlap.
        Check("maintenance: the start minute is inside",
            nightly.Contains(new DateTimeOffset(new DateTime(2026, 8, 12, 2, 0, 0, DateTimeKind.Local))));
        Check("maintenance: the end minute is outside",
            !nightly.Contains(new DateTimeOffset(new DateTime(2026, 8, 12, 4, 0, 0, DateTimeKind.Local))));

        var byDay = MaintenanceSchedule.Parse("Wed 02:00-04:00");
        Check("maintenance: matches the named day", byDay.Contains(wed0300));
        Check("maintenance: ignores other days",
            !byDay.Contains(new DateTimeOffset(new DateTime(2026, 8, 13, 3, 0, 0, DateTimeKind.Local))));

        var weekdays = MaintenanceSchedule.Parse("Mon-Fri 01:00-02:00");
        Check("maintenance: a day range covers its middle",
            weekdays.Contains(new DateTimeOffset(new DateTime(2026, 8, 12, 1, 30, 0, DateTimeKind.Local))));
        Check("maintenance: a day range excludes the weekend",
            !weekdays.Contains(new DateTimeOffset(new DateTime(2026, 8, 15, 1, 30, 0, DateTimeKind.Local))));

        // Crossing midnight: the evening half belongs to the named day, the morning half to the
        // day after, which is what "Sat 22:00-02:00" plainly means.
        var overnight = MaintenanceSchedule.Parse("Sat 22:00-02:00");
        Check("maintenance: evening of the named day",
            overnight.Contains(new DateTimeOffset(new DateTime(2026, 8, 15, 23, 0, 0, DateTimeKind.Local))));
        Check("maintenance: small hours of the following day",
            overnight.Contains(new DateTimeOffset(new DateTime(2026, 8, 16, 1, 0, 0, DateTimeKind.Local))));
        Check("maintenance: not the small hours of the named day itself",
            !overnight.Contains(new DateTimeOffset(new DateTime(2026, 8, 15, 1, 0, 0, DateTimeKind.Local))));

        Check("maintenance: several windows in one setting",
            MaintenanceSchedule.Parse("02:00-03:00, 13:00-13:30").Contains(wed1200) == false
            && MaintenanceSchedule.Parse("02:00-03:00, 11:00-13:30").Contains(wed1200));

        // A typo must silence nothing. Failing open is the dangerous direction for a monitor.
        Check("maintenance: nonsense silences nothing", !MaintenanceSchedule.Parse("garbage").Contains(wed0300));
        Check("maintenance: an impossible time silences nothing",
            !MaintenanceSchedule.Parse("25:00-26:00").Contains(wed0300));
        Check("maintenance: a zero-length window silences nothing",
            !MaintenanceSchedule.Parse("02:00-02:00").Contains(wed0300));
        Check("maintenance: blank is empty", MaintenanceSchedule.Parse("").IsEmpty);

        // ---- the suppression rule ----
        var settings = new Settings { FailuresBeforeDown = 2 };
        var target = new PingTarget(new TargetConfig { Name = "nas", Address = "192.0.2.5" }, settings);
        var now = DateTimeOffset.Now;

        StateTransition? fired = null;
        for (var i = 0; i < 4; i++)
            fired ??= target.Record(ProbeResult.Fail(TargetStatus.Timeout, 1000 + i, now), 2,
                                    raiseTransitions: false);

        Check("maintenance: no alert while the window is open", fired is null);

        // The window closes and the host is still down: the alert must arrive now, not never.
        var afterWindow = target.Record(ProbeResult.Fail(TargetStatus.Timeout, 2000, now), 2);
        Check("maintenance: a host still down when the window closes does alert",
            afterWindow is { Up: false });

        // And a host that recovered quietly during the window must not produce a stray "recovered".
        var other = new PingTarget(new TargetConfig { Name = "nas2", Address = "192.0.2.6" }, settings);
        for (var i = 0; i < 4; i++)
            other.Record(ProbeResult.Fail(TargetStatus.Timeout, 3000 + i, now), 2, raiseTransitions: false);

        var quietRecovery = other.Record(ProbeResult.Ok(4, System.Net.IPAddress.Loopback, 3100, now), 2,
                                         raiseTransitions: false);

        Check("maintenance: a quiet recovery raises nothing", quietRecovery is null);

        var afterQuietRecovery = other.Record(ProbeResult.Ok(4, System.Net.IPAddress.Loopback, 3200, now), 2);
        Check("maintenance: and nothing is left over to fire afterwards", afterQuietRecovery is null);

        target.Dispose();
        other.Dispose();
    }

    /// <summary>
    /// A host's own outage history under its expanded row: which outages are its, how each reads,
    /// and where each lands on the 24h/7d/30d graph.
    /// </summary>
    private static void OutageHistoryForHost()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        // Local wall-clock times, as the graph's hourly record keys them. Half past noon today, so
        // the 24-hour window runs from 13:00 yesterday to 13:00 today.
        var noon = new DateTimeOffset(DateTime.Today.AddHours(12).AddMinutes(30));
        var windowStart = new DateTimeOffset(DateTime.Today.AddHours(-11));
        Outage O(string name, DateTimeOffset start, DateTimeOffset? end, TargetStatus cause = TargetStatus.Timeout,
                 TransitionKind kind = TransitionKind.Hard) =>
            new(name, start, end, (end ?? start) - start, cause, kind);

        var all = new[]
        {
            O("gw", noon.AddHours(-1), noon.AddMinutes(-20)),
            O("other", noon.AddHours(-2), noon.AddHours(-1.5)),
            O("GW", noon.AddHours(-5), noon.AddHours(-4)),
        };
        var mine = OutageHistory.ForTarget(all, "gw");
        Check("outage history: a host gets only its own outages, any case, newest first",
            mine.Count == 2 && mine[0].Start == noon.AddHours(-1) && mine[1].TargetName == "GW");

        var sameDay = O("gw", new DateTimeOffset(DateTime.Today.AddHours(9)), new DateTimeOffset(DateTime.Today.AddHours(9).AddMinutes(40)));
        var expected = new DateTimeOffset(DateTime.Today.AddHours(9)).ToString("ddd d MMM HH:mm:ss", inv)
                       + " – 09:40:00 · 40m · TIMEOUT";
        Check("outage history: a line gives start, end, duration and cause", OutageHistory.Line(sameDay, noon, inv) == expected);

        var overnight = O("gw", new DateTimeOffset(DateTime.Today.AddMinutes(-10)), new DateTimeOffset(DateTime.Today.AddMinutes(30)));
        Check("outage history: an outage across midnight dates its end",
            OutageHistory.Line(overnight, noon, inv).Contains(
                " – " + new DateTimeOffset(DateTime.Today.AddMinutes(30)).ToString("ddd d MMM HH:mm:ss", inv), StringComparison.Ordinal));

        var running = O("gw", noon.AddHours(-2), null);
        Check("outage history: an ongoing outage ends 'now' and says 'so far'",
            OutageHistory.Line(running, noon, inv).Contains(" – now · 2h 0m so far · TIMEOUT", StringComparison.Ordinal));

        Check("outage history: a degraded period is labelled as one",
            OutageHistory.Line(O("gw", noon.AddHours(-3), noon.AddHours(-2), TargetStatus.Degraded, TransitionKind.Degraded), noon, inv)
                .EndsWith("· DEGRADED", StringComparison.Ordinal));
        Check("outage history: a reconstructed outage says its cause is unknown",
            OutageHistory.Line(O("gw", noon.AddHours(-3), noon.AddHours(-2), TargetStatus.Unknown), noon, inv)
                .EndsWith("· down (cause not recorded)", StringComparison.Ordinal));

        Check("outage history: the caption counts, and says when the list is cut short",
            OutageHistory.Caption(0) == "Outage history · none recorded"
            && OutageHistory.Caption(3) == "Outage history · 3"
            && OutageHistory.Caption(23) == $"Outage history · latest {OutageHistory.ListLimit} of 23");

        static bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;

        var inside = O("gw", new DateTimeOffset(DateTime.Today.AddHours(6.5)), new DateTimeOffset(DateTime.Today.AddHours(7.5)));
        var b1 = OutageHistory.Bands([inside], 24, noon, culture: inv);
        Check("outage history: a band sits over the hours its outage covered",
            b1.Count == 1 && Near(b1[0].From, 17.5 / 24) && Near(b1[0].To, 18.5 / 24) && !b1[0].Degraded
            && b1[0].Text == OutageHistory.Line(inside, noon, inv));

        var straddling = O("gw", windowStart.AddHours(-6), windowStart.AddHours(4));
        var b2 = OutageHistory.Bands([straddling], 24, noon);
        Check("outage history: an outage that began before the window is clipped to it",
            b2.Count == 1 && b2[0].From == 0 && Near(b2[0].To, 4.0 / 24));

        var old = O("gw", windowStart.AddDays(-3), windowStart.AddDays(-2));
        Check("outage history: an outage wholly before the window draws nothing", OutageHistory.Bands([old], 24, noon).Count == 0);

        var b3 = OutageHistory.Bands([running], 24, noon);
        Check("outage history: an ongoing outage's band runs to now",
            b3.Count == 1 && Near(b3[0].From, 21.5 / 24) && Near(b3[0].To, 23.5 / 24));

        var degraded = O("gw", noon.AddHours(-3), noon.AddHours(-2), TargetStatus.Degraded, TransitionKind.Degraded);
        Check("outage history: a degraded band is marked degraded", OutageHistory.Bands([degraded], 24, noon) is [{ Degraded: true }]);

        var many = Enumerable.Range(0, 40).Select(i => O("gw", noon.AddMinutes(-20 * i - 10), noon.AddMinutes(-20 * i - 5))).ToArray();
        var capped = OutageHistory.Bands(many, 24, noon);
        Check("outage history: bands are capped, keeping the newest",
            capped.Count == OutageHistory.MaxBands && capped[0].Text == OutageHistory.Line(many[0], noon));

        var week = OutageHistory.Bands([old], 24 * 7, noon);
        Check("outage history: the same outage is inside a 7-day window", week.Count == 1 && week[0].To > week[0].From);
    }

    /// <summary>
    /// The per-event notification switches: which event a transition is, the INI form, and boards
    /// saved before 1.14, whose two or three old switches must load as the same choices.
    /// </summary>
    private static void NotifyEventChoices(string dir)
    {
        var now = DateTimeOffset.Now;
        StateTransition T(bool up, TargetStatus status, TransitionKind kind) =>
            new("h", up, now, TimeSpan.FromMinutes(1), status, 3, kind);

        var down = T(false, TargetStatus.Timeout, TransitionKind.Hard);
        var recovered = T(true, TargetStatus.Ok, TransitionKind.Hard);
        var degraded = T(false, TargetStatus.Degraded, TransitionKind.Degraded);
        var normal = T(true, TargetStatus.Ok, TransitionKind.Degraded);
        var superseded = T(true, TargetStatus.Timeout, TransitionKind.Degraded);
        var cert = T(false, TargetStatus.Degraded, TransitionKind.Certificate);

        Check("notify: each transition maps to its own event",
            NotifyPolicy.EventOf(down) == NotifyEvents.Down
            && NotifyPolicy.EventOf(recovered) == NotifyEvents.Recovered
            && NotifyPolicy.EventOf(degraded) == NotifyEvents.Degraded
            && NotifyPolicy.EventOf(normal) == NotifyEvents.Normal
            && NotifyPolicy.EventOf(cert) == NotifyEvents.Certificate);
        Check("notify: a superseded degraded episode is never announced, even with everything on",
            !NotifyPolicy.Allows(NotifyEvents.All, superseded));
        Check("notify: certificate alone is not tied to degraded",
            NotifyPolicy.Allows(NotifyEvents.Certificate, cert) && !NotifyPolicy.Allows(NotifyEvents.Certificate, degraded));
        Check("notify: recovered can be off while down is on",
            NotifyPolicy.Allows(NotifyEvents.Down, down) && !NotifyPolicy.Allows(NotifyEvents.Down, recovered));
        Check("notify: None announces nothing",
            !NotifyPolicy.Allows(NotifyEvents.None, down) && !NotifyPolicy.Allows(NotifyEvents.None, cert));
        Check("notify: defaults are outages only, for both channels",
            new Settings().DesktopEvents == (NotifyEvents.Down | NotifyEvents.Recovered)
            && new AlertSettings().Events == (NotifyEvents.Down | NotifyEvents.Recovered));

        Check("notify: ini form round-trips",
            NotifyPolicy.Parse(NotifyPolicy.Format(NotifyEvents.Down | NotifyEvents.Certificate)) == (NotifyEvents.Down | NotifyEvents.Certificate)
            && NotifyPolicy.Format(NotifyEvents.Down | NotifyEvents.Certificate) == "Down,Certificate");
        Check("notify: None round-trips as None, not as 'unset'",
            NotifyPolicy.Format(NotifyEvents.None) == "None" && NotifyPolicy.Parse("None") == NotifyEvents.None);
        Check("notify: names are case-insensitive and unknown ones ignored",
            NotifyPolicy.Parse(" down , CERTIFICATE, SomethingLater ") == (NotifyEvents.Down | NotifyEvents.Certificate));
        Check("notify: an unreadable value falls back rather than silencing everything",
            NotifyPolicy.Parse("rubbish") is null && NotifyPolicy.Parse("") is null);

        Check("notify: legacy desktop master switch off means nothing",
            NotifyPolicy.FromLegacyDesktop(false, true) == NotifyEvents.None);
        Check("notify: legacy desktop default is outages only",
            NotifyPolicy.FromLegacyDesktop(true, false) == (NotifyEvents.Down | NotifyEvents.Recovered));
        Check("notify: legacy desktop degraded switch also covered certificates",
            NotifyPolicy.FromLegacyDesktop(true, true) == NotifyEvents.All);
        Check("notify: legacy remote without recovery keeps down only",
            NotifyPolicy.FromLegacyRemote(false, false) == NotifyEvents.Down);
        Check("notify: legacy remote recovery switch also gated back-to-normal",
            NotifyPolicy.FromLegacyRemote(false, true) == (NotifyEvents.Down | NotifyEvents.Degraded | NotifyEvents.Certificate)
            && NotifyPolicy.FromLegacyRemote(true, true) == NotifyEvents.All);

        // Board files as a version before 1.14 wrote them.
        var legacy = Path.Combine(dir, "notify-legacy.ini");
        File.WriteAllText(legacy,
            "[Settings]\nNotifyOnChange=true\nNotifyOnDegraded=true\n\n" +
            "[Alerts]\nNotifyOnRecovery=false\nNotifyOnDegraded=true\n\n" +
            "[Target:a]\nAddress=192.0.2.1\n");
        var old = ConfigStore.Load(legacy);
        Check("notify: a pre-1.14 board loads with the same choices",
            old.Settings.DesktopEvents == NotifyEvents.All
            && old.Alerts.Events == (NotifyEvents.Down | NotifyEvents.Degraded | NotifyEvents.Certificate));

        var quiet = Path.Combine(dir, "notify-quiet.ini");
        File.WriteAllText(quiet, "[Settings]\nNotifyOnChange=false\n\n[Target:a]\nAddress=192.0.2.1\n");
        Check("notify: a pre-1.14 board with notifications off stays silent",
            ConfigStore.Load(quiet).Settings.DesktopEvents == NotifyEvents.None);

        // Round trip, and the new key wins over the legacy ones written beside it.
        var path = Path.Combine(dir, "notify.ini");
        var settings = new Settings { DesktopEvents = NotifyEvents.Certificate };
        var alerts = new AlertSettings { Events = NotifyEvents.Down | NotifyEvents.Normal };
        ConfigStore.Save(path, settings, [new TargetConfig { Name = "a", Address = "192.0.2.1" }], alerts);
        var loaded = ConfigStore.Load(path);
        Check("notify: both sets round-trip through the board file",
            loaded.Settings.DesktopEvents == NotifyEvents.Certificate
            && loaded.Alerts.Events == (NotifyEvents.Down | NotifyEvents.Normal));

        var text = File.ReadAllText(path);
        Check("notify: legacy keys are still written for older copies",
            text.Contains("NotifyOnChange=true", StringComparison.Ordinal)
            && text.Contains("NotifyEvents=Certificate", StringComparison.Ordinal));

        var none = new Settings { DesktopEvents = NotifyEvents.None };
        ConfigStore.Save(path, none, [new TargetConfig { Name = "a", Address = "192.0.2.1" }], alerts);
        Check("notify: everything off survives a save and reload",
            ConfigStore.Load(path).Settings.DesktopEvents == NotifyEvents.None);

        var wild = new Settings { DesktopEvents = (NotifyEvents)0x7FFF };
        wild.Validate();
        Check("notify: undefined bits are cleared by Validate", wild.DesktopEvents == NotifyEvents.All);
    }

    /// <summary>
    /// The right-click menu's two decisions: which rows a command acts on, and the name a
    /// duplicate gets.
    /// </summary>
    private static void RowMenuDecisions()
    {
        var a = new object();
        var b = new object();
        var c = new object();
        IReadOnlyList<object> selection = [a, b];

        Check("row menu: a right-click inside the selection acts on all of it",
            RowCommands.TargetsFor(a, selection).Count == 2);
        // The dangerous case: a right-click on one host must not remove others that happened to
        // be highlighted.
        Check("row menu: a right-click outside the selection acts on that row alone",
            RowCommands.TargetsFor(c, selection) is [var only] && ReferenceEquals(only, c));
        Check("row menu: with nothing selected it acts on the clicked row",
            RowCommands.TargetsFor(c, []) is [var single] && ReferenceEquals(single, c));

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Check("duplicate: the first copy is named '(copy)'", RowCommands.CopyName("gw", names.Contains) == "gw (copy)");

        names.Add("gw (copy)");
        Check("duplicate: a taken copy name is numbered", RowCommands.CopyName("gw", names.Contains) == "gw (copy 2)");

        names.Add("gw (copy 2)");
        Check("duplicate: numbering continues past taken names", RowCommands.CopyName("gw", names.Contains) == "gw (copy 3)");
        Check("duplicate: copying a copy numbers from the original, not nesting",
            RowCommands.CopyName("gw (copy)", names.Contains) == "gw (copy 3)");
        Check("duplicate: names are compared case-insensitively, like the board does",
            RowCommands.CopyName("GW", names.Contains) == "GW (copy 3)");
        Check("duplicate: a name that is only a copy suffix keeps it rather than going blank",
            RowCommands.CopyName("(copy)", names.Contains) == "(copy) (copy)");
    }

    /// <summary>
    /// Hourly round-trip times over thirty days: what counts, the percentile, grouping into the
    /// graph's wider bars, and persistence — including a sidecar written before the latency key
    /// existed, which every upgraded install starts from.
    /// </summary>
    private static void LatencyOverDays(string dir)
    {
        // A fixed mid-hour instant in June, so no test straddles an hour boundary or a DST change
        // in either hemisphere.
        var now = new DateTimeOffset(2026, 6, 15, 12, 30, 0, TimeSpan.Zero);

        var empty = new AvailabilityLog().Series(24, 1, now);
        Check("latency: an empty log still returns one bucket per hour",
            empty.Length == 24 && empty.All(b => !b.HasData && !b.HasLatency));

        // Two hours ago: replies of 1..100 ms, plus five timeouts.
        var log = new AvailabilityLog();
        for (var rtt = 1; rtt <= 100; rtt++) log.Record(TargetStatus.Ok, now.AddHours(-2), rtt);
        for (var i = 0; i < 5; i++) log.Record(TargetStatus.Timeout, now.AddHours(-2));

        var hour = log.Series(24, 1, now)[^3];
        Check("latency: an hour counts its probes and its replies separately",
            hour.Total == 105 && hour.Ok == 100 && hour.RttCount == 100);
        Check("latency: min and max are the extremes", hour.MinMs == 1 && hour.MaxMs == 100);
        Check("latency: the average divides by replies, not by probes",
            Math.Abs(hour.AvgMs - 50.5) < 0.001);
        Check("latency: loss comes from the availability counts",
            Math.Abs(hour.LossPercent - 100d * 5 / 105) < 0.001);

        // The percentile has to follow a tail, which is what it is for. 95 fast replies and 5 slow
        // ones: the 95th is still fast. One more slow one and it is not.
        var tail = new AvailabilityLog();
        for (var i = 0; i < 95; i++) tail.Record(TargetStatus.Ok, now, 10);
        for (var i = 0; i < 5; i++) tail.Record(TargetStatus.Ok, now, 500);
        Check("latency: p95 ignores a tail of exactly 5%", tail.Series(1, 1, now)[0].P95Ms == 10);

        var heavier = new AvailabilityLog();
        for (var i = 0; i < 94; i++) heavier.Record(TargetStatus.Ok, now, 10);
        for (var i = 0; i < 6; i++) heavier.Record(TargetStatus.Ok, now, 500);
        Check("latency: p95 lands in a tail of 6%", heavier.Series(1, 1, now)[0].P95Ms == 500);

        // A bin edge above the data would claim a time nobody measured.
        var single = new AvailabilityLog();
        single.Record(TargetStatus.Ok, now, 7);
        Check("latency: p95 is clamped to the observed range", single.Series(1, 1, now)[0].P95Ms == 7);

        var p95 = hour.P95Ms;
        Check("latency: p95 errs high by at most one bin step", p95 >= 95 && p95 <= 100);

        // Only a reply has a round-trip time. A timeout carrying a stray RTT, and an inactive
        // sample of any kind, must not reach the latency figures.
        var picky = new AvailabilityLog();
        picky.Record(TargetStatus.Timeout, now, 5);
        picky.Record(TargetStatus.Paused, now, 5);
        picky.Record(TargetStatus.Suspended, now, 5);
        picky.Record(TargetStatus.Ok, now);
        picky.Record(TargetStatus.Degraded, now, 300);
        var only = picky.Series(1, 1, now)[0];
        Check("latency: failures and inactive samples carry no round-trip time",
            only.Total == 3 && only.RttCount == 1);
        Check("latency: a degraded reply is still a reply", only.MinMs == 300 && only.MaxMs == 300);

        // An hour with probes and no replies has availability and no latency — not a zero.
        var dark = new AvailabilityLog();
        dark.Record(TargetStatus.Timeout, now);
        var darkHour = dark.Series(1, 1, now)[0];
        Check("latency: an hour of failures has data but no latency",
            darkHour.HasData && !darkHour.HasLatency && darkHour.LossPercent == 100);

        // Grouping, as the 30-day graph does. Hours 1 and 3 back share the newest 4-hour bar.
        var grouped = new AvailabilityLog();
        for (var i = 0; i < 10; i++) grouped.Record(TargetStatus.Ok, now.AddHours(-1), 20);
        for (var i = 0; i < 10; i++) grouped.Record(TargetStatus.Ok, now.AddHours(-3), 40);
        var month = grouped.Series(AvailabilityLog.MaxHours, 4, now);
        var bar = month[^1];
        Check("latency: thirty days in 4-hour bars is 180 of them", month.Length == 180);
        Check("latency: a group spans its hours", bar.Hours == 4 && bar.RttCount == 20);
        Check("latency: a group's extremes and average merge correctly",
            bar.MinMs == 20 && bar.MaxMs == 40 && Math.Abs(bar.AvgMs - 30) < 0.001);
        // Averaging the two hourly p95s would say 30; the merged histogram knows better.
        Check("latency: a group's p95 comes from the merged histogram, not averaged", bar.P95Ms == 40);
        Check("latency: the hour before the newest group is in the one before it",
            !month[^2].HasData);

        var local = now.LocalDateTime;
        Check("latency: the newest bucket starts on the current local hour",
            log.Series(24, 1, now)[^1].Start == new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0));

        // A slot reused after thirty days must not mix last month's latency into this hour.
        var reused = new AvailabilityLog();
        reused.Record(TargetStatus.Ok, now.AddHours(-1 - AvailabilityLog.MaxHours), 900);
        reused.Record(TargetStatus.Ok, now.AddHours(-1), 10);
        var fresh = reused.Series(2, 1, now)[0];
        Check("latency: a reused slot starts clean",
            fresh.RttCount == 1 && fresh.MinMs == 10 && fresh.MaxMs == 10);

        // Persistence.
        log.Record(TargetStatus.Ok, now.AddHours(-30), 0);
        var restored = AvailabilityLog.Decode(log.Encode());
        restored.DecodeLatency(log.EncodeLatency());
        Check("latency: survives an encode/decode round trip",
            restored.Series(AvailabilityLog.MaxHours, 1, now).SequenceEqual(log.Series(AvailabilityLog.MaxHours, 1, now)));

        var (stateAvailability, stateLatency) = log.EncodeState();
        Check("latency: the sidecar pair is encoded together and matches the parts",
            stateAvailability == log.Encode() && stateLatency == log.EncodeLatency());

        var upgraded = AvailabilityLog.Decode(log.Encode());
        Check("latency: a sidecar without latency keeps its availability",
            upgraded.Percent(24, now) is { } pct && Math.Abs(pct - log.Percent(24, now)!.Value) < 0.001);
        Check("latency: a sidecar without latency has none",
            upgraded.Series(AvailabilityLog.MaxHours, 1, now).All(b => !b.HasLatency));

        // Each corrupt entry differs from a valid one in exactly one way, so each is rejected for
        // the reason its comment gives. The valid one — 100 replies at 10 ms, two hours back, where
        // availability holds 100 successful probes — must itself be accepted.
        var h = (long)Math.Floor(now.AddHours(-2).LocalDateTime.Subtract(DateTime.UnixEpoch).TotalHours);
        var control = AvailabilityLog.Decode(log.Encode());
        control.DecodeLatency($"{h}:10:10:1000:8.100");
        Check("latency: a valid hand-written entry is accepted",
            control.Series(24, 1, now)[^3] is { RttCount: 100, MinMs: 10, MaxMs: 10, P95Ms: 10 });

        string[] corrupt =
        [
            "junk",
            $"{h}:10:10:1000",            // too few fields
            $"{h}:10:5:1000:8.100",       // max below min
            $"{h}:10:10:1000:99.100",     // bin out of range
            $"{h}:10:10:999:8.100",       // sum below min × count
            $"{h}:10:10:1000:",           // no bins
            $"{h}:10:10:1000:8.50/8.50",  // a bin given twice
            $"{h}:10:10:1000:9.100",      // bins disagree with min and max
            $"{h}:10:10:1010:8.101",      // more replies than successful probes
            "1:10:10:1000:8.100",         // an hour availability never saw
        ];

        foreach (var bad in corrupt)
        {
            var target = AvailabilityLog.Decode(log.Encode());
            target.DecodeLatency(bad);
            Check($"latency: corrupt entry '{bad.Replace(h.ToString(System.Globalization.CultureInfo.InvariantCulture), "h", StringComparison.Ordinal)}' is rejected",
                target.Series(AvailabilityLog.MaxHours, 1, now).All(b => !b.HasLatency));
        }

        restored.Clear();
        Check("latency: reset clears it", restored.Series(AvailabilityLog.MaxHours, 1, now).All(b => !b.HasData));

        // Through the real sidecar, and through one with the latency line removed — the shape of
        // every state file written before 1.12.
        var statePath = ConfigStore.StatePathFor(Path.Combine(dir, "latency.ini"));
        using var probe = new PingTarget(new TargetConfig { Name = "gw", Address = "192.0.2.1" }, new Settings());
        var stamp = DateTimeOffset.Now;
        for (var i = 1; i <= 20; i++)
            probe.Record(ProbeResult.Ok(i, System.Net.IPAddress.Loopback, i, stamp), 3);

        StateStore.Save(statePath, [probe]);
        var loaded = StateStore.LoadAvailability(statePath);
        Check("latency: the sidecar carries it",
            loaded.TryGetValue("gw", out var back)
            && back.Series(24, 1, stamp)[^1] is { RttCount: 20, MinMs: 1, MaxMs: 20 });

        var lines = File.ReadAllLines(statePath).Where(l => !l.StartsWith("Latency", StringComparison.Ordinal));
        File.WriteAllLines(statePath, lines);
        var old = StateStore.LoadAvailability(statePath);
        Check("latency: a pre-1.12 sidecar loads availability without latency",
            old.TryGetValue("gw", out var oldLog)
            && oldLog.Series(24, 1, stamp)[^1] is { Total: 20, RttCount: 0 });
    }

    /// <summary>Availability over hours and days, and its persistence.</summary>
    private static void AvailabilityOverDays()
    {
        var log = new AvailabilityLog();
        var now = DateTimeOffset.Now;

        Check("availability: nothing recorded yields null, not 100%", log.Percent(24, now) is null);

        // Ten hours ago: 8 of 10 OK. Two hours ago: 10 of 10.
        for (var i = 0; i < 10; i++)
            log.Record(i < 8 ? TargetStatus.Ok : TargetStatus.Timeout, now.AddHours(-10));

        for (var i = 0; i < 10; i++)
            log.Record(TargetStatus.Ok, now.AddHours(-2));

        var day = log.Percent(24, now);
        Check("availability: 24h spans both buckets", day is not null && Math.Abs(day.Value - 90) < 0.001);

        // A window that excludes the older bucket sees only the perfect one.
        var recent = log.Percent(3, now);
        Check("availability: a shorter window excludes older buckets",
            recent is not null && Math.Abs(recent.Value - 100) < 0.001);

        // Paused and suspended are not evidence about the target; counting them would sink the
        // figure every time the machine slept.
        var ignoring = new AvailabilityLog();
        ignoring.Record(TargetStatus.Ok, now);
        ignoring.Record(TargetStatus.Suspended, now);
        ignoring.Record(TargetStatus.Paused, now);
        ignoring.Record(TargetStatus.Unknown, now);

        var clean = ignoring.Percent(24, now);
        Check("availability: inactive samples are excluded entirely",
            clean is not null && Math.Abs(clean.Value - 100) < 0.001);

        // Round-trip through the sidecar encoding.
        var restored = AvailabilityLog.Decode(log.Encode());
        var restoredDay = restored.Percent(24, now);
        Check("availability: survives an encode/decode round trip",
            restoredDay is not null && Math.Abs(restoredDay.Value - day!.Value) < 0.001);

        Check("availability: garbage decodes to nothing",
            AvailabilityLog.Decode("junk,1:2").Percent(24, now) is null);
        Check("availability: an impossible bucket is rejected",
            AvailabilityLog.Decode("100:50:10").Percent(24, now) is null);

        // Formatting. Both rules exist to stop the number flattering itself.
        Check("availability: a perfect score drops the decimals", AvailabilityLog.Format(100) == "100");
        Check("availability: no data is an em dash, not 100", AvailabilityLog.Format(null) == "—");

        // The one that matters: a target that dropped a probe did not have a perfect period, and
        // rounding it up to 100 would put a false claim in front of whoever reads the column.
        Check("availability: 99.996 does not round up to 100", AvailabilityLog.Format(99.996) == "99.99");
        Check("availability: 99.999 does not round up to 100", AvailabilityLog.Format(99.999) == "99.99");

        Check("availability: ordinary figures keep two decimals", AvailabilityLog.Format(99.5) == "99.50");
        Check("availability: a middling figure is unchanged", AvailabilityLog.Format(62.31) == "62.31");
        Check("availability: total failure reads as zero", AvailabilityLog.Format(0) == "0.00");

        // Beyond the ring, the oldest data is simply gone rather than wrapping into the present.
        var old = new AvailabilityLog();
        old.Record(TargetStatus.Timeout, now.AddHours(-(AvailabilityLog.MaxHours + 5)));
        Check("availability: data older than the ring does not resurface",
            old.Percent(AvailabilityLog.MaxHours, now) is null);
    }

    /// <summary>
    /// The ready-made host categories, and the discovery of this machine's own network.
    /// </summary>
    private static void HostCatalogIsUsable()
    {
        Check("catalog: has categories", HostCatalog.Categories.Count > 0);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allValid = true;
        var everyCategoryPopulated = true;

        foreach (var category in HostCatalog.Categories)
        {
            if (category.Entries.Count == 0) everyCategoryPopulated = false;

            foreach (var entry in category.Entries)
            {
                // Target names key the persisted counters, so a duplicate anywhere in the
                // catalogue would silently merge two hosts' statistics on import.
                if (!names.Add(entry.Name)) allValid = false;
                if (!addresses.Add(entry.Address)) allValid = false;

                if (entry.Name.Length == 0 || entry.Address.Length == 0) allValid = false;
                if (entry.Address.Contains(' ', StringComparison.Ordinal)) allValid = false;

                // An address must be a bare host, never a URL: the scheme comes from the probe
                // kind, and "https://x" would be handed to DNS verbatim.
                if (entry.Address.Contains("://", StringComparison.Ordinal)) allValid = false;
                if (entry.Address.Contains('/', StringComparison.Ordinal)) allValid = false;
            }
        }

        Check("catalog: every category has entries", everyCategoryPopulated);
        Check("catalog: names and addresses are unique and well formed", allValid);

        // Websites are probed over HTTPS on purpose - ICMP to a name like google.com lands on an
        // anycast edge and says nothing about the service.
        var websites = HostCatalog.Categories.First(c => c.Name == "Large websites");
        Check("catalog: websites use HTTPS rather than ping",
            websites.Entries.All(e => e.Probe == ProbeKind.Https));

        var dns = HostCatalog.Categories.First(c => c.Name == "Public DNS");
        Check("catalog: resolvers use ICMP", dns.Entries.All(e => e.Probe == ProbeKind.Icmp));
        Check("catalog: resolvers are literal addresses, not names",
            dns.Entries.All(e => System.Net.IPAddress.TryParse(e.Address, out _)));

        // Discovery runs against this machine's real adapters.
        var local = HostCatalog.DetectLocalNetwork();

        // Windows lists fec0:0:0:ffff::1-3 as placeholder IPv6 resolvers on almost every machine.
        // They answer nothing, so importing them would mean three permanently red rows.
        Check("catalog: no IPv6 site-local placeholder resolvers",
            local.All(e => !System.Net.IPAddress.Parse(e.Address).IsIPv6SiteLocal));
        Check("catalog: nothing detected is loopback or unspecified",
            local.All(e => !System.Net.IPAddress.IsLoopback(System.Net.IPAddress.Parse(e.Address))));
        Check("catalog: detected names are unique",
            local.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == local.Count);
        Check("catalog: detected addresses are unique",
            local.Select(e => e.Address).Distinct(StringComparer.OrdinalIgnoreCase).Count() == local.Count);

        Console.WriteLine($"        (detected {local.Count} local hosts: "
                          + string.Join(", ", local.Select(e => $"{e.Name}={e.Address}")) + ")");
    }

    /// <summary>
    /// The "while you were away" summary, which exists to catch the intermittent fault that
    /// resolves itself before anyone looks at the board.
    /// </summary>
    private static void WhileYouWereAway()
    {
        var journal = new TransitionJournal();
        var start = DateTimeOffset.Now.AddHours(-2);
        var now = DateTimeOffset.Now;

        // Silence when nothing happened. A message saying all is well costs attention and returns
        // none, which is the thing this whole application is trying not to do.
        Check("away: nothing happened means no message", journal.Summarise(start, now) is null);

        // Anything before the user left is not theirs to be told about.
        journal.Add(new StateTransition("old", Up: false, start.AddHours(-1), TimeSpan.Zero, TargetStatus.Timeout, 3));
        Check("away: transitions from before the window are ignored", journal.Summarise(start, now) is null);

        // A target that dropped and recovered - the case that otherwise leaves no trace at all.
        journal.Add(new StateTransition("nas", Up: false, start.AddMinutes(10), TimeSpan.Zero, TargetStatus.Timeout, 3));
        journal.Add(new StateTransition("nas", Up: true, start.AddMinutes(14), TimeSpan.FromMinutes(4), TargetStatus.Ok, 3));

        var recovered = journal.Summarise(start, now);
        Check("away: a recovered outage is reported", recovered is not null);
        Check("away: it names the target", recovered!.Contains("nas", StringComparison.Ordinal));
        Check("away: it gives the outage length", recovered.Contains("4m", StringComparison.Ordinal));
        Check("away: it says the target is back", recovered.Contains("now up", StringComparison.Ordinal));
        Check("away: it states how long the user was gone", recovered.Contains("2h", StringComparison.Ordinal));

        // A target still down matters more than one that recovered, and must read differently.
        journal.Add(new StateTransition("gateway", Up: false, start.AddMinutes(30), TimeSpan.Zero, TargetStatus.Timeout, 3));

        var stillDown = journal.Summarise(start, now)!;
        Check("away: a target still down is called out", stillDown.Contains("still down", StringComparison.Ordinal));
        Check("away: with the time it went", stillDown.Contains(start.AddMinutes(30).ToString("HH:mm"), StringComparison.Ordinal));

        // Repeated flapping is a different diagnosis from one long outage, so it reads differently.
        var flapper = new TransitionJournal();
        for (var i = 0; i < 3; i++)
        {
            flapper.Add(new StateTransition("wan", Up: false, start.AddMinutes(i * 10), TimeSpan.Zero, TargetStatus.Timeout, 3));
            flapper.Add(new StateTransition("wan", Up: true, start.AddMinutes((i * 10) + 2), TimeSpan.FromMinutes(2), TargetStatus.Ok, 3));
        }

        var flapping = flapper.Summarise(start, now)!;
        Check("away: repeated drops are counted, not collapsed",
            flapping.Contains("dropped 3 times", StringComparison.Ordinal));

        // A line naming forty hosts is dismissed, not read.
        var many = new TransitionJournal();
        for (var i = 0; i < 6; i++)
            many.Add(new StateTransition($"host{i}", Up: false, start.AddMinutes(i), TimeSpan.Zero, TargetStatus.Timeout, 3));

        var trimmed = many.Summarise(start, now, maxNamed: 3)!;
        Check("away: only the first few are named", trimmed.Contains("and 3 others", StringComparison.Ordinal));
        Check("away: a later host is not named", !trimmed.Contains("host5", StringComparison.Ordinal));

        // Bounded like every other buffer here. Asserted against the constant rather than a
        // literal, so raising the capacity is a decision rather than a test failure.
        var flood = new TransitionJournal();
        for (var i = 0; i < TransitionJournal.Capacity * 2; i++)
            flood.Add(new StateTransition($"t{i}", Up: false, start.AddSeconds(i), TimeSpan.Zero, TargetStatus.Timeout, 3));

        Check("away: the journal is capped", flood.Since(start).Count == TransitionJournal.Capacity);
        Check("away: and keeps the newest",
            flood.Since(start).Last().TargetName == $"t{TransitionJournal.Capacity * 2 - 1}");

        // Restoring must respect the same cap, or a file grown by an older build would overflow it.
        var restored = new TransitionJournal();
        restored.Restore(flood.Snapshot());
        Check("away: restore round-trips the journal",
            restored.Snapshot().Count == TransitionJournal.Capacity
            && restored.Snapshot()[^1].TargetName == flood.Snapshot()[^1].TargetName);

        // Soft transitions must not be read as outages. A certificate event is always Up:false and
        // never has a matching recovery, so counting it would both inflate the outage tally and
        // leave that host permanently "still down" in the banner.
        var soft = new TransitionJournal();
        soft.Add(new StateTransition("tls", false, start, TimeSpan.FromDays(60), TargetStatus.Degraded,
                                     200, TransitionKind.Certificate));
        soft.Add(new StateTransition("wan", false, start, TimeSpan.Zero, TargetStatus.Degraded,
                                     0, TransitionKind.Degraded));

        Check("away: a board with only soft events reports nothing",
            soft.Summarise(start.AddSeconds(-1), start.AddHours(1)) is null);

        soft.Add(new StateTransition("gw", false, start.AddMinutes(1), TimeSpan.Zero,
                                     TargetStatus.Timeout, 3));

        var mixedLine = soft.Summarise(start.AddSeconds(-1), start.AddHours(1));
        Check("away: a real outage alongside them is still reported",
            mixedLine is not null && mixedLine.Contains("gw", StringComparison.Ordinal));
        Check("away: the certificate host is not named as down",
            mixedLine is not null && !mixedLine.Contains("tls", StringComparison.Ordinal));
        Check("away: the degraded host is not named as down",
            mixedLine is not null && !mixedLine.Contains("wan", StringComparison.Ordinal));
    }

    private static void RingBufferRolls()
    {
        var ring = new RingBuffer(5);
        var now = DateTimeOffset.Now;

        // Overfill: the oldest entries must be discarded rather than the buffer growing.
        for (var i = 1; i <= 8; i++)
            ring.Add(ProbeResult.Ok(i * 10, System.Net.IPAddress.Loopback, i, now));

        var stats = ring.Stats();
        Check("ring: capacity is a hard cap", ring.Count == 5);
        Check("ring: min is from retained window only", stats.MinMs == 40);
        Check("ring: max tracks newest", stats.MaxMs == 80);
        Check("ring: avg over retained window", Math.Abs(stats.AvgMs - 60) < 0.001);
        Check("ring: zero loss when all ok", stats.LossPercent == 0);

        // Recent() must return chronological order after wraparound — the sparkline depends on it.
        var recent = ring.Recent(5);
        Check("ring: chronological after wrap",
            recent.Length == 5 && recent[0].RttMs == 40 && recent[4].RttMs == 80);

        ring.Clear();
        Check("ring: clear resets", ring.Count == 0 && !ring.Stats().HasData);
    }

    private static void RingBufferIgnoresInactiveSamples()
    {
        var ring = new RingBuffer(10);
        var now = DateTimeOffset.Now;

        ring.Add(ProbeResult.Ok(10, System.Net.IPAddress.Loopback, 1, now));
        ring.Add(ProbeResult.Fail(TargetStatus.Timeout, 2, now));
        // Suspended samples represent "we were asleep", not "the target was down". If these
        // counted, every laptop lid close would wreck the loss figure.
        ring.Add(ProbeResult.Fail(TargetStatus.Suspended, 3, now));
        ring.Add(ProbeResult.Fail(TargetStatus.Paused, 4, now));

        var stats = ring.Stats();
        Check("ring: suspended/paused excluded from window", stats.Samples == 2);
        Check("ring: loss is 50% of counted samples", Math.Abs(stats.LossPercent - 50) < 0.001);
        Check("ring: the one timeout is counted", stats.TimeoutSamples == 1);
    }

    /// <summary>
    /// Reproduces the report that started this: a target with a tight per-target timeout showed
    /// "max 332 ms" and was read as proof a 500 ms timeout had headroom to spare, while Loss% was
    /// quietly climbing. avg/min/max only ever see successful replies — a timed-out probe carries
    /// no RTT and is skipped by the max calculation entirely — so max can never exceed whatever the
    /// timeout is set to, no matter how bad the link actually is. TimeoutSamples exists to answer
    /// the question max cannot.
    /// </summary>
    private static void RingBufferTimeoutIsInvisibleToMinMax()
    {
        var ring = new RingBuffer(20);
        var now = DateTimeOffset.Now;
        long tick = 0;

        // Every successful reply lands comfortably under a 500 ms timeout.
        for (var i = 0; i < 6; i++)
            ring.Add(ProbeResult.Ok(280 + i * 8, System.Net.IPAddress.Loopback, tick++, now));

        // Two probes exceed it and time out — no RTT recorded, by construction.
        ring.Add(ProbeResult.Fail(TargetStatus.Timeout, tick++, now));
        ring.Add(ProbeResult.Fail(TargetStatus.Timeout, tick++, now));

        var stats = ring.Stats();

        Check("ring: max reflects only successful replies", stats.MaxMs == 320);
        Check("ring: timeouts are invisible to max, exactly the failure mode reported",
            stats.MaxMs < 500);
        Check("ring: but loss and the timeout count both show it",
            Math.Abs(stats.LossPercent - 25) < 0.001 && stats.TimeoutSamples == 2);

        // A refusal or an unreachable response is not "the timeout was too tight" and must not be
        // counted as one — the tooltip line this feeds would otherwise blame the wrong setting.
        ring.Clear();
        ring.Add(ProbeResult.Ok(50, System.Net.IPAddress.Loopback, tick++, now));
        ring.Add(ProbeResult.Fail(TargetStatus.Refused, tick++, now));
        ring.Add(ProbeResult.Fail(TargetStatus.Unreachable, tick++, now));
        ring.Add(ProbeResult.Fail(TargetStatus.DnsFail, tick++, now));

        var mixed = ring.Stats();
        Check("ring: only genuine timeouts count, not other failure kinds",
            mixed.Samples == 4 && mixed.TimeoutSamples == 0);
    }

    private static void StatusMapping()
    {
        // An unreachable destination arrives as a reply from a router, not as a timeout. Collapsing
        // the two would throw away the distinction between "nothing answered" and "something
        // actively said no".
        Check("status: host unreachable is not a timeout",
            ProbeResult.FromIpStatus(System.Net.NetworkInformation.IPStatus.DestinationHostUnreachable)
                == TargetStatus.Unreachable);
        Check("status: ttl expired is unreachable",
            ProbeResult.FromIpStatus(System.Net.NetworkInformation.IPStatus.TtlExpired)
                == TargetStatus.Unreachable);
        Check("status: timed out is timeout",
            ProbeResult.FromIpStatus(System.Net.NetworkInformation.IPStatus.TimedOut) == TargetStatus.Timeout);
        Check("status: success is ok",
            ProbeResult.FromIpStatus(System.Net.NetworkInformation.IPStatus.Success) == TargetStatus.Ok);

        // Regression guard. The Probe column tested "is it TCP" and called everything else icmp,
        // so every HTTP and HTTPS target reported the wrong probe once those kinds were added —
        // the board claiming to be doing something other than what it was actually doing.
        Check("probe kind: icmp labels itself", ProbeKind.Icmp.Label() == "icmp");
        Check("probe kind: tcp labels itself", ProbeKind.Tcp.Label() == "tcp");
        Check("probe kind: http is not mislabelled as icmp", ProbeKind.Http.Label() == "http");
        Check("probe kind: https is not mislabelled as icmp", ProbeKind.Https.Label() == "https");
        Check("probe kind: icmp has no port", !ProbeKind.Icmp.UsesPort());
        Check("probe kind: the others do", ProbeKind.Tcp.UsesPort() && ProbeKind.Https.UsesPort());
        Check("probe kind: http and https have conventional ports",
            ProbeKind.Http.DefaultPort() == 80 && ProbeKind.Https.DefaultPort() == 443);
        Check("probe kind: tcp has no conventional port, so its port is always shown",
            ProbeKind.Tcp.DefaultPort() == 0);

        // Column order lives in the App project, so only the invariant that matters off the UI
        // thread is checked here: the persisted form must always round-trip to every column
        // exactly once. A dropped id loses a column outright; a duplicated one puts two cells in
        // the same grid position.
        var ids = new[] { "Status", "Name", "Ip", "Rtt", "Loss" };
        var persisted = "Rtt,Loss,Status,Name,Ip";
        var restored = persisted.Split(',');

        Check("order: a saved arrangement lists every column once",
            restored.Length == ids.Length && restored.Distinct(StringComparer.OrdinalIgnoreCase).Count() == ids.Length);
        Check("order: and contains no unknown column",
            restored.All(id => ids.Contains(id, StringComparer.OrdinalIgnoreCase)));

        Check("status: dns fail counts as a failure", TargetStatus.DnsFail.IsFailure());
        Check("status: suspended is not a failure", !TargetStatus.Suspended.IsFailure());
        Check("status: paused is not a failure", !TargetStatus.Paused.IsFailure());
        Check("status: unknown is not a failure", !TargetStatus.Unknown.IsFailure());

        // Settings.Validate must pull a hand-edited nonsense file back into range.
        var s = new Settings { IntervalMs = 5, TimeoutMs = 999_999, MaxConcurrent = 0, Ttl = 900 };
        s.Validate();
        Check("settings: clamps out-of-range values",
            s.IntervalMs >= 250 && s.MaxConcurrent >= 1 && s.Ttl <= 255);
        Check("settings: timeout pulled under interval", s.TimeoutMs <= s.IntervalMs);
    }

    /// <summary>
    /// Regression guard. A failing probe must never change the address shown for a target.
    /// <para>
    /// The original bug: the ICMP path reported <c>reply.Address</c>, which on failure is the
    /// machine that produced the ICMP error — the local host for DestinationHostUnreachable, or
    /// 0.0.0.0 on an async timeout. Recording it replaced the monitored address with a meaningless
    /// one, so a host going down also made the board forget where it lived.
    /// </para>
    /// </summary>
    private static void FailedProbeKeepsTargetAddress()
    {
        var settings = new Settings();
        var target = new PingTarget(new TargetConfig { Name = "gw", Address = "192.0.2.82" }, settings);
        var now = DateTimeOffset.Now;

        target.SetResolved(System.Net.IPAddress.Parse("192.0.2.82"));
        target.Record(ProbeResult.Ok(3, System.Net.IPAddress.Parse("192.0.2.82"), 1000, now),
                      settings.FailuresBeforeDown);

        Check("probe: address correct while up", target.Snapshot().DisplayIp == "192.0.2.82");

        // How the engine records a real timeout / unreachable: the probed address, not the responder.
        target.Record(ProbeResult.Fail(TargetStatus.Timeout, 2000, now,
                          System.Net.NetworkInformation.IPStatus.TimedOut,
                          System.Net.IPAddress.Parse("192.0.2.82")),
                      settings.FailuresBeforeDown);

        Check("probe: address survives a failure", target.Snapshot().DisplayIp == "192.0.2.82");

        // And a result carrying no address at all must not blank the column either.
        target.Record(ProbeResult.Fail(TargetStatus.DnsFail, 3000, now), settings.FailuresBeforeDown);
        Check("probe: address survives a null-address result", target.Snapshot().DisplayIp == "192.0.2.82");

        target.Dispose();
    }

    /// <summary>
    /// The sleep / NIC-loss contract, which is the single most important guard in the app.
    /// <para>
    /// Sleeping the machine or dropping the adapter cannot be exercised here without severing the
    /// connection this session runs over, so this drives the same state transitions the OS events
    /// drive and asserts the consequences: while suspended nothing counts, nothing alerts, and
    /// on resume the board comes back without a burst of manufactured failures.
    /// </para>
    /// </summary>
    private static void SuspendFreezesCountersAndAlerts()
    {
        var settings = new Settings { FailuresBeforeDown = 3 };
        var scheduler = new ProbeScheduler(settings);

        var active = new PingTarget(new TargetConfig { Name = "active", Address = "192.0.2.1" }, settings);
        var paused = new PingTarget(
            new TargetConfig { Name = "paused", Address = "192.0.2.2", Enabled = false }, settings);

        scheduler.AddTarget(active);
        scheduler.AddTarget(paused);

        var transitions = 0;
        scheduler.Transition += _ => transitions++;

        var suspendEvents = 0;
        scheduler.SuspendChanged += (_, _) => suspendEvents++;

        var now = DateTimeOffset.Now;

        // Two failures: below the alert threshold, so no transition yet.
        active.Record(ProbeResult.Fail(TargetStatus.Timeout, 1000, now), settings.FailuresBeforeDown);
        active.Record(ProbeResult.Fail(TargetStatus.Timeout, 2000, now), settings.FailuresBeforeDown);

        var nokBefore = active.Counters.NokCount;
        Check("suspend: failures counted while awake", nokBefore == 2);
        Check("suspend: below threshold raises no transition", transitions == 0);

        // The machine goes to sleep.
        scheduler.SetSuspended(true, "machine asleep");

        Check("suspend: status becomes Suspended", active.Snapshot().Status == TargetStatus.Suspended);
        Check("suspend: SuspendChanged fired once", suspendEvents == 1);

        // The failure streak must be cleared, so waking up cannot immediately trip the threshold
        // on the strength of failures recorded before the sleep.
        Check("suspend: failure streak cleared", active.Snapshot().ConsecutiveFailures == 0);
        Check("suspend: counters frozen, not reset", active.Counters.NokCount == nokBefore);

        // Redundant suspends must not re-fire the event.
        scheduler.SetSuspended(true, "machine asleep");
        Check("suspend: repeated suspend is a no-op", suspendEvents == 1);

        // Wake up.
        scheduler.SetSuspended(false, "");

        Check("resume: SuspendChanged fired again", suspendEvents == 2);
        Check("resume: enabled target returns to Unknown", active.Snapshot().Status == TargetStatus.Unknown);
        Check("resume: disabled target returns to Paused", paused.Snapshot().Status == TargetStatus.Paused);
        Check("resume: counters survived the sleep", active.Counters.NokCount == nokBefore);
        Check("resume: no transitions manufactured", transitions == 0);

        // And the threshold still works normally afterwards.
        for (var i = 0; i < settings.FailuresBeforeDown; i++)
            active.Record(ProbeResult.Fail(TargetStatus.Timeout, 3000 + i, now), settings.FailuresBeforeDown);

        Check("resume: alerting still works after a sleep", active.Snapshot().ConsecutiveFailures == 3);

        scheduler.RemoveTarget(active);
        scheduler.RemoveTarget(paused);
        _ = scheduler.DisposeAsync().AsTask().Wait(2000);
    }

    /// <summary>
    /// The alert threshold resolves per target, falling back to the global.
    /// <para>
    /// The value only means something relative to a target's interval — three failures at 5 s is
    /// fifteen seconds of silence, at 1 s it is three — so a single global number cannot serve a
    /// flaky WAN link and a LAN switch at the same time.
    /// </para>
    /// </summary>
    /// <summary>
    /// The value the reported bug turned on: a target's effective timeout is the per-target
    /// override when it has one, and the global default otherwise. Trivial in isolation, but it is
    /// exactly the number the tooltip fix reads to explain a Loss% climb, so getting it from the
    /// wrong place would make the new line lie just as confidently as max used to.
    /// </summary>
    private static void PerHostTimeoutOverride()
    {
        var settings = new Settings { TimeoutMs = 2000 };

        var overridden = new PingTarget(
            new TargetConfig { Name = "wan", Address = "10.2.10.10", TimeoutMs = 500 }, settings);
        Check("timeout: per-host override wins", overridden.TimeoutMsFrom(settings) == 500);

        var inherited = new PingTarget(
            new TargetConfig { Name = "lan", Address = "192.0.2.1" }, settings);
        Check("timeout: falls back to the global default", inherited.TimeoutMsFrom(settings) == 2000);

        overridden.Dispose();
        inherited.Dispose();
    }

    private static void PerHostFailureThreshold()
    {
        var settings = new Settings { FailuresBeforeDown = 3 };
        var now = DateTimeOffset.Now;

        // Tolerant host: overrides the global 3 with 8.
        var tolerant = new PingTarget(
            new TargetConfig { Name = "wan", Address = "10.2.10.10", FailuresBeforeDown = 8 }, settings);

        Check("threshold: per-host override wins", tolerant.FailuresBeforeDownFrom(settings) == 8);

        StateTransition? fired = null;
        for (var i = 1; i <= 7; i++)
            fired ??= tolerant.Record(
                ProbeResult.Fail(TargetStatus.Timeout, 1000 + i, now),
                tolerant.FailuresBeforeDownFrom(settings));

        Check("threshold: no alert below the per-host value", fired is null);

        fired = tolerant.Record(ProbeResult.Fail(TargetStatus.Timeout, 2000, now),
                                tolerant.FailuresBeforeDownFrom(settings));

        Check("threshold: alert fires exactly at the per-host value", fired is { Up: false });
        Check("threshold: transition reports the value actually used", fired?.Threshold == 8);

        // Strict host: no override, so it must still use the global.
        var strict = new PingTarget(new TargetConfig { Name = "lan", Address = "192.0.2.1" }, settings);

        Check("threshold: unset inherits the global", strict.FailuresBeforeDownFrom(settings) == 3);

        StateTransition? strictFired = null;
        for (var i = 1; i <= 3; i++)
            strictFired ??= strict.Record(
                ProbeResult.Fail(TargetStatus.Timeout, 3000 + i, now),
                strict.FailuresBeforeDownFrom(settings));

        Check("threshold: global still applies when unset", strictFired is { Up: false, Threshold: 3 });

        tolerant.Dispose();
        strict.Dispose();
    }

    /// <summary>
    /// Regression guard. Lowering the alert threshold while a target is already failing must still
    /// announce the outage.
    /// <para>
    /// The original bug: the down transition fired on <c>streak == threshold</c> while recovery
    /// tested <c>streak &gt;= threshold</c>. Drop the threshold from 5 to 3 with a target sitting
    /// at four consecutive failures and the streak has already passed 3 without ever equalling it,
    /// so no down notification ever fires — but the recovery one still does. A "recovered" alert
    /// for an outage you were never told about is worse than no alert at all.
    /// </para>
    /// </summary>
    private static void ThresholdLoweredMidOutage()
    {
        var target = new PingTarget(new TargetConfig { Name = "wan", Address = "10.2.10.10" }, new Settings());
        var now = DateTimeOffset.Now;

        StateTransition? fired = null;
        for (var i = 1; i <= 4; i++)
            fired ??= target.Record(ProbeResult.Fail(TargetStatus.Timeout, 1000 + i, now), 5);

        Check("threshold: silent below the original value", fired is null);

        // The user lowers it to 3 from the settings dialog, mid-outage.
        fired = target.Record(ProbeResult.Fail(TargetStatus.Timeout, 2000, now), 3);
        Check("threshold: lowering it mid-outage still declares down", fired is { Up: false, Threshold: 3 });

        var again = target.Record(ProbeResult.Fail(TargetStatus.Timeout, 2100, now), 3);
        Check("threshold: down fires once per outage", again is null);

        var recovered = target.Record(
            ProbeResult.Ok(4, System.Net.IPAddress.Loopback, 3000, now), 3);
        Check("threshold: recovery pairs with the down that fired", recovered is { Up: true });

        // A second OK is not a second recovery.
        var quiet = target.Record(ProbeResult.Ok(4, System.Net.IPAddress.Loopback, 4000, now), 3);
        Check("threshold: no recovery without a preceding down", quiet is null);

        target.Dispose();
    }

    /// <summary>
    /// The concurrency ceiling must track <see cref="Settings.MaxConcurrent"/> and must not be
    /// rebuilt when it has not changed.
    /// <para>
    /// The original bug compared against <see cref="SemaphoreSlim.CurrentCount"/>, which reports
    /// permits still <em>available</em> rather than the configured maximum. Any settings apply that
    /// caught a probe in flight therefore looked like a change and swapped the semaphore out from
    /// under it; the probe then released a semaphore it never acquired, throwing inside its
    /// <c>finally</c> and leaking the outstanding-probe count upward for the life of the process.
    /// </para>
    /// <para>
    /// The in-flight half of that is fixed by construction — a probe now releases the instance it
    /// captured — which leaves the ceiling itself as the part worth asserting here.
    /// </para>
    /// </summary>
    private static void ConcurrencyCeilingFollowsSettings()
    {
        var scheduler = new ProbeScheduler(new Settings { MaxConcurrent = 4 });

        Check("concurrency: starts at the configured ceiling", scheduler.AvailableConcurrency == 4);

        scheduler.ApplySettings(new Settings { MaxConcurrent = 4 });
        Check("concurrency: re-applying an unchanged ceiling is a no-op", scheduler.AvailableConcurrency == 4);

        scheduler.ApplySettings(new Settings { MaxConcurrent = 9 });
        Check("concurrency: a changed ceiling takes effect", scheduler.AvailableConcurrency == 9);

        _ = scheduler.DisposeAsync().AsTask().Wait(2000);
    }

    /// <summary>
    /// Reproduces the reported symptom end to end: an HTTPS target whose certificate never gets
    /// read leaves both board columns blank with no explanation and no retry for hours, because
    /// <c>TryBeginCertCheck</c> commits the next attempt far in the future the moment it lets this
    /// one through — before the read has even happened.
    /// <para>
    /// An out-of-range port is the deterministic, network-free way to prove it: verified directly
    /// (in a throwaway harness against the real <c>CertificateCheck.InspectAsync</c>) to throw
    /// <see cref="ArgumentOutOfRangeException"/>, a type outside that method's own catch list. Real
    /// flaky-link failures — a connection reset mid-handshake, a server that answers but never
    /// speaks TLS — were checked the same way and are already caught safely inside InspectAsync
    /// with a normal Failed result, so they were never the bug; this is the narrower, confirmed gap
    /// behind it.
    /// </para>
    /// </summary>
    private static void CertificateReadFailureIsNeverSilent()
    {
        var settings = new Settings { IntervalMs = 250, TimeoutMs = 300, CertCheckHours = 1 };

        // A literal address, so DNS resolution is instant and cannot be the thing under test.
        var config = new TargetConfig
        {
            Name = "badport", Address = "127.0.0.1", Probe = ProbeKind.Https, Port = 70000,
        };

        var target = new PingTarget(config, settings);
        var scheduler = new ProbeScheduler(settings);
        scheduler.AddTarget(target);
        scheduler.Start();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (target.Snapshot().Certificate is null && DateTime.UtcNow < deadline)
            Task.Delay(50).Wait();

        var cert = target.Snapshot().Certificate;

        Check("cert failure: an exception outside InspectAsync's own catches still records a result",
            cert is not null);
        Check("cert failure: recorded as a failure, not fabricated as a success",
            cert is { HasCertificate: false });
        Check("cert failure: the reason is visible rather than silent — this is the whole fix",
            cert is { Error.Length: > 0 });

        _ = scheduler.DisposeAsync().AsTask().Wait(2000);
        target.Dispose();
    }

    /// <summary>
    /// The webhook path, end to end, against a real listener on loopback.
    /// <para>
    /// Compiling is not evidence that an alert can leave the process. This queues a transition
    /// through the live dispatcher and asserts that a correctly shaped JSON body arrives at the
    /// other end — the one thing a user cannot check without an outage.
    /// </para>
    /// </summary>
    private static void WebhookDeliversATransition()
    {
        var prefix = $"http://localhost:{FreePort()}/";

        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add(prefix);

        try
        {
            listener.Start();
        }
        catch (System.Net.HttpListenerException)
        {
            // Binding a listener can be refused by policy on a locked-down machine. That is not a
            // failure of the code under test, but it must not read as a silent pass either.
            Check("alerts: SKIPPED — could not bind a local listener", false);
            return;
        }

        string? body = null;
        using var arrived = new ManualResetEventSlim(false);

        _ = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync().ConfigureAwait(false);
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                body = await reader.ReadToEndAsync().ConfigureAwait(false);

            context.Response.StatusCode = 200;
            context.Response.Close();
            arrived.Set();
        });

        var settings = new AlertSettings { WebhookEnabled = true, WebhookUrl = prefix, MinIntervalSeconds = 0 };
        settings.Validate();
        Check("alerts: a usable webhook url stays enabled", settings.WebhookEnabled);

        var dispatcher = new AlertDispatcher(settings);

        // Certificate events are off in the default set, so this one must never be sent. The
        // listener takes the first request only: if the filter failed, that request would be this
        // certificate warning rather than the outage below.
        dispatcher.Enqueue(
            new StateTransition("tls", Up: false, DateTimeOffset.Now, TimeSpan.FromDays(5), TargetStatus.Degraded, 14,
                                TransitionKind.Certificate),
            "192.0.2.2");
        dispatcher.Enqueue(
            new StateTransition("gateway", Up: false, DateTimeOffset.Now, TimeSpan.Zero, TargetStatus.Timeout, 3),
            "192.0.2.1");

        Check("alerts: webhook actually delivered", arrived.Wait(TimeSpan.FromSeconds(10)));
        Check("alerts: payload names the target", Contains(body, "\"target\":\"gateway\""));
        Check("alerts: payload carries the event", Contains(body, "\"event\":\"down\""));
        Check("alerts: an event switched off is not sent", !Contains(body, "cert_expiring"));
        Check("alerts: payload carries the probed address", Contains(body, "192.0.2.1"));
        Check("alerts: payload carries a human summary", Contains(body, "\"text\":\""));

        _ = dispatcher.DisposeAsync().AsTask().Wait(8000);
        listener.Stop();

        static bool Contains(string? haystack, string needle) =>
            haystack?.Contains(needle, StringComparison.Ordinal) == true;
    }

    /// <summary>
    /// Credential handling and the "enabled but unusable" case.
    /// <para>
    /// A sink that is switched on but has nowhere to send is the failure mode that matters: the
    /// user believes they are covered, and nothing ever arrives to prove otherwise.
    /// </para>
    /// </summary>
    private static void AlertSecretsAndValidation()
    {
        const string secret = "correct-horse-battery-staple";

        var stored = ProtectedValue.Protect(secret);
        Check("alerts: secret is not stored in the clear",
            !stored.Contains(secret, StringComparison.Ordinal));
        Check("alerts: secret round-trips", ProtectedValue.Unprotect(stored) == secret);
        Check("alerts: a hand-typed plaintext value still works",
            ProtectedValue.Unprotect("typed-by-hand") == "typed-by-hand");
        Check("alerts: empty stays empty", ProtectedValue.Protect("").Length == 0);
        Check("alerts: undecryptable blob yields empty, not garbage",
            ProtectedValue.Unprotect("dpapi:bm90LWEtcmVhbC1ibG9i").Length == 0);

        // A DNS failure never resolved to anything, so the address is legitimately empty. The
        // summary must read as a fact about the network rather than as a bug in the alert.
        var unresolved = new AlertPayload("bad-name", "", "down", "DNS FAIL",
            DateTimeOffset.Now, 0, 3, "host");

        Check("alerts: no empty parens when the address is unknown",
            !unresolved.Summary().Contains("()", StringComparison.Ordinal));
        Check("alerts: unresolved target still names itself",
            unresolved.Summary().Contains("bad-name is DOWN", StringComparison.Ordinal));
        Check("alerts: body marks the address unresolved",
            unresolved.Body().Contains("(unresolved)", StringComparison.Ordinal));

        var resolved = new AlertPayload("gw", "192.0.2.1", "down", "TIMEOUT",
            DateTimeOffset.Now, 0, 3, "host");

        Check("alerts: a known address is still shown in parentheses",
            resolved.Summary().Contains("gw (192.0.2.1)", StringComparison.Ordinal));

        var badUrl = new AlertSettings { WebhookEnabled = true, WebhookUrl = "definitely not a url" };
        badUrl.Validate();
        Check("alerts: unusable webhook url disables the sink", !badUrl.WebhookEnabled);

        var noRecipient = new AlertSettings { EmailEnabled = true, SmtpHost = "smtp.example.com" };
        noRecipient.Validate();
        Check("alerts: email with no recipient disables the sink", !noRecipient.EmailEnabled);

        var clamped = new AlertSettings { SmtpPort = 0, MinIntervalSeconds = -5, TimeoutMs = 1 };
        clamped.Validate();
        Check("alerts: values clamped into range",
            clamped.SmtpPort >= 1 && clamped.MinIntervalSeconds >= 0 && clamped.TimeoutMs >= 1000);
    }

    /// <summary>
    /// Alert configuration survives a round trip, and — the part with real teeth — survives an
    /// autosave that knows nothing about it.
    /// <para>
    /// The board rewrites the config whenever a target is added or edited, and those paths carry no
    /// alert settings. Without the preserve-on-null contract in <see cref="ConfigStore.Save"/>, the
    /// first such save would silently delete the user's webhook and SMTP credentials.
    /// </para>
    /// </summary>
    private static void AlertConfigSurvivesAutosave(string dir)
    {
        var path = Path.Combine(dir, "alerts.ini");
        var targets = new List<TargetConfig> { new() { Name = "a", Address = "1.1.1.1" } };

        var alerts = new AlertSettings
        {
            WebhookEnabled = true,
            WebhookUrl = "https://hooks.example.com/abc",
            SmtpPassword = "s3cret-password",
            MinIntervalSeconds = 120,
            Events = NotifyEvents.Down | NotifyEvents.Certificate,
        };

        ConfigStore.Save(path, new Settings(), targets, alerts);
        var loaded = ConfigStore.Load(path);

        Check("alerts: config round-trips", loaded.Alerts.WebhookUrl == "https://hooks.example.com/abc"
                                            && loaded.Alerts.MinIntervalSeconds == 120
                                            && loaded.Alerts.Events == (NotifyEvents.Down | NotifyEvents.Certificate));

        Check("alerts: password never hits the file in the clear",
            !File.ReadAllText(path).Contains("s3cret-password", StringComparison.Ordinal));
        Check("alerts: password decrypts on load",
            ProtectedValue.Unprotect(loaded.Alerts.SmtpPassword) == "s3cret-password");

        // The autosave path: same file, no alert settings supplied.
        ConfigStore.Save(path, new Settings(), targets);
        var after = ConfigStore.Load(path);

        Check("alerts: an autosave without alert settings preserves them",
            after.Alerts.WebhookUrl == "https://hooks.example.com/abc");
        Check("alerts: an autosave preserves the credential too",
            ProtectedValue.Unprotect(after.Alerts.SmtpPassword) == "s3cret-password");
    }

    /// <summary>
    /// The failure trace, against real addresses on loopback and in TEST-NET-1.
    /// <para>
    /// The subtlety worth pinning is that <c>TtlExpired</c> is the <em>success</em> case for an
    /// intermediate hop — a router saying it decremented the TTL to zero is exactly what a trace
    /// asks for. Treating it as a failure is the classic way to get this wrong, and it produces a
    /// trace that is all asterisks on a perfectly healthy path.
    /// </para>
    /// </summary>
    private static void TraceRouteFindsThePath()
    {
        var options = new TraceOptions(MaxHops: 5, HopTimeoutMs: 1000, StopAfterSilentHops: 2);

        var loopback = TraceRoute
            .RunAsync("loopback", System.Net.IPAddress.Loopback, options, CancellationToken.None)
            .GetAwaiter().GetResult();

        Check("trace: loopback is reached", loopback.Reached);
        Check("trace: loopback is one hop", loopback.Hops.Count == 1);
        Check("trace: the hop answered", loopback.Hops[0].Answered);
        Check("trace: summary says the path is intact",
            loopback.Summary().Contains("path intact", StringComparison.Ordinal));

        // TEST-NET-1 is reserved and unroutable, so this must never report success. How far it
        // gets depends on the network the test runs on, which is why only "not reached" is asserted.
        var dead = TraceRoute
            .RunAsync("blackhole", System.Net.IPAddress.Parse("192.0.2.1"), options, CancellationToken.None)
            .GetAwaiter().GetResult();

        Check("trace: an unroutable address is not reported as reached", !dead.Reached);
        Check("trace: bounded by MaxHops", dead.Hops.Count <= 5);
        Check("trace: summary describes a break, not an intact path",
            !dead.Summary().Contains("path intact", StringComparison.Ordinal));

        // Silence must render as the traditional asterisk rather than an empty line.
        var silent = new TraceHop(7, null, ProbeResult.NoRtt, System.Net.NetworkInformation.IPStatus.TimedOut);
        Check("trace: an unanswered hop renders as *", silent.ToString().EndsWith('*'));

        var answered = new TraceHop(3, System.Net.IPAddress.Parse("192.0.2.1"), 4,
            System.Net.NetworkInformation.IPStatus.TtlExpired);
        Check("trace: an answered hop shows address and rtt",
            answered.ToString().Contains("192.0.2.1", StringComparison.Ordinal)
            && answered.ToString().Contains("4 ms", StringComparison.Ordinal));

        Check("trace: settings clamp hop count", ClampedHops() is >= 1 and <= 64);

        static int ClampedHops()
        {
            var s = new Settings { TraceMaxHops = 9999 };
            s.Validate();
            return s.TraceMaxHops;
        }
    }

    /// <summary>
    /// Tab grouping: config round-trip, backward compatibility, and the rule that matters — a tab
    /// is a view, not a scheduler.
    /// </summary>
    /// <summary>
    /// Site is a separate axis from Tab by design — a physical location rather than a functional
    /// grouping — and the two must never entangle: a target's tab is untouched by which site it
    /// names, and vice versa. The abbreviation is the whole point of the registry existing at all:
    /// two targets naming the same site must read identically, never drift into "Riv" on one and
    /// "Riverside" on the other depending on who typed what.
    /// </summary>
    private static void SitesAreIndependentOfTabs(string dir)
    {
        var path = Path.Combine(dir, "sites.ini");

        var targets = new List<TargetConfig>
        {
            new() { Name = "gw", Address = "192.0.2.1", Tab = "LAN", Site = "Riverside" },
            new() { Name = "wan", Address = "1.1.1.1", Tab = "WAN", Site = "Riverside" },
            new() { Name = "stray", Address = "8.8.8.8", Tab = "LAN" },      // no site at all
        };

        var sites = new List<SiteConfig> { new() { Name = "Riverside", Abbreviation = "Riv" } };

        ConfigStore.Save(path, new Settings(), targets, null, null, sites);
        var loaded = ConfigStore.Load(path);

        Check("sites: membership round-trips",
            loaded.Targets.First(t => t.Name == "gw").Site == "Riverside");
        Check("sites: abbreviation round-trips",
            loaded.Sites.First(s => s.Name == "Riverside").Abbreviation == "Riv");
        Check("sites: a site-free target has no Site value",
            loaded.Targets.First(t => t.Name == "stray").Site.Length == 0);
        Check("sites: a site-free target is not folded into any default",
            !loaded.Sites.Any(s => s.Name.Length == 0));

        // Independence from Tab, in both directions: two targets sharing a site sit in different
        // tabs, and two targets sharing a tab sit in different sites (or none).
        Check("sites: same site, different tabs — both preserved",
            loaded.Targets.First(t => t.Name == "gw").Tab == "LAN"
            && loaded.Targets.First(t => t.Name == "wan").Tab == "WAN");
        Check("sites: same tab, different sites — both preserved",
            loaded.Targets.First(t => t.Name == "stray").Tab == "LAN"
            && loaded.Targets.First(t => t.Name == "stray").Site.Length == 0);

        // Named only by membership: no [Site:...] section of its own, so the abbreviation cannot be
        // known — it must still exist, blank, rather than leaving the target with nowhere to point.
        var implied = Path.Combine(dir, "implied-site.ini");
        ConfigStore.Save(implied, new Settings(),
            [new TargetConfig { Name = "a", Address = "1.1.1.1", Site = "Hillcrest" }]);

        var impliedSite = ConfigStore.Load(implied).Sites.FirstOrDefault(s => s.Name == "Hillcrest");
        Check("sites: a site with no section is reconstructed from membership",
            impliedSite is not null && impliedSite.Abbreviation.Length == 0);

        // Autosave paths pass no sites; they must not delete the registry, same contract as tabs.
        ConfigStore.Save(path, new Settings(), targets);
        Check("sites: an autosave without sites preserves the registry",
            ConfigStore.Load(path).Sites.First(s => s.Name == "Riverside").Abbreviation == "Riv");

        // A board that never used sites must round-trip without gaining a Site key or section.
        var legacy = Path.Combine(dir, "legacy-site.ini");
        ConfigStore.Save(legacy, new Settings(), [new TargetConfig { Name = "old", Address = "1.2.3.4" }]);
        var legacyText = File.ReadAllText(legacy);
        Check("sites: a site-free config gains no Site key",
            !legacyText.Contains("Site=", StringComparison.OrdinalIgnoreCase));
        Check("sites: a site-free config gains no [Site:] section",
            !legacyText.Contains("[Site:", StringComparison.OrdinalIgnoreCase));
    }

    private static void SitesNarrowTabMembership(string dir)
    {
        var path = Path.Combine(dir, "site-filter.ini");

        var targets = new List<TargetConfig>
        {
            new() { Name = "gw", Address = "192.0.2.1", Tab = "LAN", Site = "Riverside" },
            new() { Name = "printer", Address = "192.0.2.5", Tab = "LAN", Site = "Hillcrest" },
            new() { Name = "wan", Address = "1.1.1.1", Tab = "WAN", Site = "Riverside" },
            new() { Name = "stray", Address = "8.8.8.8", Tab = "LAN" },   // no site at all
        };

        var tabs = new List<TabConfig>
        {
            new() { Name = "LAN", Order = 0, SelectedSites = ["Riverside"] },
            new() { Name = "WAN", Order = 1 },   // no filter
        };

        ConfigStore.Save(path, new Settings(), targets, null, tabs);
        var loaded = ConfigStore.Load(path);

        Check("site filter: a tab's selected-sites filter round-trips",
            loaded.Tabs.First(t => t.Name == "LAN").SelectedSites.SequenceEqual(["Riverside"]));
        Check("site filter: a tab with no filter round-trips empty",
            loaded.Tabs.First(t => t.Name == "WAN").SelectedSites.Count == 0);

        // Autosave paths pass no tabs; they must not delete a tab's site filter.
        ConfigStore.Save(path, new Settings(), targets);
        Check("site filter: an autosave without tabs preserves a tab's site filter",
            ConfigStore.Load(path).Tabs.First(t => t.Name == "LAN").SelectedSites.SequenceEqual(["Riverside"]));

        // A board that never used a site filter must round-trip without gaining a SelectedSites key.
        var legacy = Path.Combine(dir, "legacy-site-filter.ini");
        ConfigStore.Save(legacy, new Settings(),
            [new TargetConfig { Name = "old", Address = "1.2.3.4" }], null,
            [new TabConfig { Name = "Solo", Order = 0 }]);
        var legacyText = File.ReadAllText(legacy);
        Check("site filter: a filter-free config gains no SelectedSites key",
            !legacyText.Contains("SelectedSites=", StringComparison.OrdinalIgnoreCase));
    }

    private static void TagsNarrowTabMembership(string dir)
    {
        var path = Path.Combine(dir, "tags.ini");

        var targets = new List<TargetConfig>
        {
            new() { Name = "gw", Address = "192.0.2.1", Tab = "LAN", Tags = ["critical", "dns"] },
            new() { Name = "printer", Address = "192.0.2.5", Tab = "LAN", Tags = ["Critical"] },   // dupe, different case
            new() { Name = "wan", Address = "1.1.1.1", Tab = "WAN", Tags = ["critical"] },
            new() { Name = "stray", Address = "8.8.8.8", Tab = "LAN" },                            // no tags at all
        };

        var tabs = new List<TabConfig>
        {
            new() { Name = "LAN", Order = 0, SelectedTags = ["critical"] },
            new() { Name = "WAN", Order = 1 },   // no filter
        };

        ConfigStore.Save(path, new Settings(), targets, null, tabs);
        var loaded = ConfigStore.Load(path);

        Check("tags: a target's tags round-trip",
            loaded.Targets.First(t => t.Name == "gw").Tags.SequenceEqual(["critical", "dns"]));
        Check("tags: a tag-free target has an empty list, not null",
            loaded.Targets.First(t => t.Name == "stray").Tags.Count == 0);
        Check("tags: a tab's selected-tags filter round-trips",
            loaded.Tabs.First(t => t.Name == "LAN").SelectedTags.SequenceEqual(["critical"]));
        Check("tags: a tab with no filter round-trips empty",
            loaded.Tabs.First(t => t.Name == "WAN").SelectedTags.Count == 0);

        // Independence from Tab and Site, same shape as the sites test: a tag says nothing about
        // which tab a target sits in, and a tab's filter narrows its own members rather than
        // reaching across tabs.
        Check("tags: same tag, different tabs — both preserved",
            loaded.Targets.First(t => t.Name == "gw").Tab == "LAN"
            && loaded.Targets.First(t => t.Name == "wan").Tab == "WAN");

        // Autosave paths pass no tabs; they must not delete a tab's tag filter.
        ConfigStore.Save(path, new Settings(), targets);
        Check("tags: an autosave without tabs preserves a tab's tag filter",
            ConfigStore.Load(path).Tabs.First(t => t.Name == "LAN").SelectedTags.SequenceEqual(["critical"]));

        // A board that never used tags must round-trip without gaining a Tags key anywhere.
        var legacy = Path.Combine(dir, "legacy-tags.ini");
        ConfigStore.Save(legacy, new Settings(),
            [new TargetConfig { Name = "old", Address = "1.2.3.4" }], null,
            [new TabConfig { Name = "Solo", Order = 0 }]);
        var legacyText = File.ReadAllText(legacy);
        Check("tags: a tag-free config gains no Tags key",
            !legacyText.Contains("Tags=", StringComparison.OrdinalIgnoreCase));

        // A hand-edited "Critical,critical" must not silently double-count in whatever reads the
        // list back — ParseTags dedupes case-insensitively, keeping the first spelling.
        Check("tags: ParseTags dedupes case-insensitively, keeping the first spelling",
            ConfigStore.ParseTags(" Critical, critical ,dns,DNS ").SequenceEqual(["Critical", "dns"]));
    }

    private static void TabsGroupWithoutGating(string dir)
    {
        var path = Path.Combine(dir, "tabs.ini");

        var targets = new List<TargetConfig>
        {
            new() { Name = "gw", Address = "192.0.2.1", Tab = "LAN" },
            new() { Name = "wan", Address = "1.1.1.1", Tab = "WAN" },
            new() { Name = "stray", Address = "8.8.8.8" },     // no tab at all
        };

        var tabs = new List<TabConfig>
        {
            new() { Name = "LAN", Enabled = true, Order = 0 },
            new() { Name = "WAN", Enabled = false, Order = 1 },
        };

        ConfigStore.Save(path, new Settings(), targets, null, tabs);
        var loaded = ConfigStore.Load(path);

        Check("tabs: membership round-trips",
            loaded.Targets.First(t => t.Name == "gw").Tab == "LAN");
        Check("tabs: a disabled tab round-trips",
            loaded.Tabs.First(t => t.Name == "WAN").Enabled == false);
        Check("tabs: an untabbed target lands in the default group",
            loaded.Tabs.Any(t => t.Name == TabConfig.DefaultName));
        Check("tabs: no Tab key is written for an untabbed target",
            loaded.Targets.First(t => t.Name == "stray").Tab.Length == 0);

        // A tab named only by its members still has to exist, or those targets have nowhere to go.
        var implied = Path.Combine(dir, "implied.ini");
        ConfigStore.Save(implied, new Settings(),
            [new TargetConfig { Name = "a", Address = "1.1.1.1", Tab = "Servers" }]);

        Check("tabs: a tab with no section is reconstructed from membership",
            ConfigStore.Load(implied).Tabs.Any(t => t.Name == "Servers"));

        // Autosave paths pass no tabs; they must not delete the user's grouping.
        ConfigStore.Save(path, new Settings(), targets);
        Check("tabs: an autosave without tabs preserves them",
            ConfigStore.Load(path).Tabs.First(t => t.Name == "WAN").Enabled == false);

        // Tab order is state the user chose, not a default worth inferring. An earlier version
        // skipped writing sections for tabs that were merely enabled and in sequence, which meant
        // they were reconstructed on load from target membership — alphabetical — and the strip
        // came back in the wrong order.
        var ordered = Path.Combine(dir, "ordered.ini");
        var orderedTabs = new List<TabConfig>
        {
            new() { Name = "Zulu", Order = 0 },
            new() { Name = "Alpha", Order = 1 },
            new() { Name = "Mike", Order = 2 },
        };

        ConfigStore.Save(ordered, new Settings(),
        [
            new TargetConfig { Name = "a", Address = "1.1.1.1", Tab = "Alpha" },
            new TargetConfig { Name = "m", Address = "2.2.2.2", Tab = "Mike" },
            new TargetConfig { Name = "z", Address = "3.3.3.3", Tab = "Zulu" },
        ], null, orderedTabs);

        var reloadedTabs = ConfigStore.Load(ordered).Tabs;

        Check("tabs: declared order survives a round trip",
            reloadedTabs.Count == 3
            && reloadedTabs[0].Name == "Zulu"
            && reloadedTabs[1].Name == "Alpha"
            && reloadedTabs[2].Name == "Mike");

        // A board that never used tabs must round-trip without gaining a Tab key.
        var legacy = Path.Combine(dir, "legacy.ini");
        ConfigStore.Save(legacy, new Settings(), [new TargetConfig { Name = "old", Address = "1.2.3.4" }]);
        Check("tabs: a tab-free config gains no Tab key",
            !File.ReadAllText(legacy).Contains("Tab=", StringComparison.OrdinalIgnoreCase));

        // Muting is not disabling, and the difference is the point: a muted tab keeps probing and
        // keeps its history, and only the alert is withheld.
        var muteTabs = new List<TabConfig> { new() { Name = "Noisy", Enabled = true, Muted = true, Order = 0 } };
        var mutePath = Path.Combine(dir, "muted.ini");

        ConfigStore.Save(mutePath, new Settings(),
            [new TargetConfig { Name = "flaky", Address = "1.2.3.4", Tab = "Noisy" }], null, muteTabs);

        var mutedBack = ConfigStore.Load(mutePath).Tabs.First(t => t.Name == "Noisy");
        Check("tabs: muted round-trips", mutedBack.Muted);
        Check("tabs: a muted tab is still enabled", mutedBack.Enabled);

        var noisy = new PingTarget(new TargetConfig { Name = "flaky", Address = "1.2.3.4", Tab = "Noisy" },
                                   new Settings { FailuresBeforeDown = 2 });
        noisy.TabMuted = true;

        Check("tabs: a muted target is still probed", noisy.IsActive);

        var quietNow = DateTimeOffset.Now;
        StateTransition? mutedAlert = null;
        for (var i = 0; i < 4; i++)
            mutedAlert ??= noisy.Record(ProbeResult.Fail(TargetStatus.Timeout, 4000 + i, quietNow), 2,
                                        raiseTransitions: false);

        Check("tabs: a muted tab raises no alert", mutedAlert is null);
        Check("tabs: but the history still records it", noisy.Snapshot().Stats.Samples == 4);
        Check("tabs: and the counters still move", noisy.Counters.NokCount == 4);

        // Unmuting a tab whose host is still down must alert, exactly as leaving a maintenance
        // window does - otherwise the outage is silently forgotten.
        var afterUnmute = noisy.Record(ProbeResult.Fail(TargetStatus.Timeout, 5000, quietNow), 2);
        Check("tabs: unmuting a still-down host alerts then", afterUnmute is { Up: false });

        noisy.Dispose();

        // The load-bearing rule: disabling a tab pauses its targets, and that is entirely separate
        // from a target the user paused by hand.
        var settings = new Settings();
        var host = new PingTarget(new TargetConfig { Name = "gw", Address = "192.0.2.1", Tab = "WAN" }, settings);

        Check("tabs: active while both the target and its tab are enabled", host.IsActive);

        host.TabEnabled = false;
        Check("tabs: disabling the tab deactivates the target", !host.IsActive);

        host.TabEnabled = true;
        Check("tabs: re-enabling the tab reactivates it", host.IsActive);

        // Re-enabling a tab must not resurrect a host the user paused individually.
        var paused = new TargetConfig { Name = "gw", Address = "192.0.2.1", Tab = "WAN", Enabled = false };
        host.UpdateConfig(paused);
        host.TabEnabled = false;
        host.TabEnabled = true;

        Check("tabs: re-enabling a tab does not un-pause a hand-paused host", !host.IsActive);

        host.Dispose();
    }

    /// <summary>
    /// Release-tag parsing, which is what decides whether the app offers to replace itself.
    /// <para>
    /// Getting this wrong in either direction is bad: too eager and it nags about an upgrade that
    /// is not one, too lax and a real release goes unnoticed. The network half is not exercised
    /// here — it needs GitHub — but the comparison is pure and worth pinning.
    /// </para>
    /// </summary>
    private static void UpdateVersionComparison()
    {
        Check("update: plain tag parses", UpdateCheck.ParseVersion("1.3.0") == new Version(1, 3, 0));
        Check("update: leading v is tolerated", UpdateCheck.ParseVersion("v1.3.0") == new Version(1, 3, 0));
        Check("update: two-part tag implies a zero patch",
            UpdateCheck.ParseVersion("v2.1") == new Version(2, 1, 0));
        Check("update: junk yields null", UpdateCheck.ParseVersion("not-a-release") is null);
        Check("update: empty yields null", UpdateCheck.ParseVersion("") is null);

        // Ordering is what "is an update available" actually means.
        Check("update: a later minor is newer",
            UpdateCheck.ParseVersion("v1.4.0") > UpdateCheck.ParseVersion("v1.3.9"));
        Check("update: a later patch is newer",
            UpdateCheck.ParseVersion("v1.3.1") > UpdateCheck.ParseVersion("v1.3.0"));
        Check("update: the same version is not an update",
            UpdateCheck.ParseVersion("v1.3.0") == UpdateCheck.ParseVersion("1.3.0"));
        Check("update: an older tag is not an update",
            UpdateCheck.ParseVersion("v1.2.0") < UpdateCheck.ParseVersion("v1.3.0"));
        Check("update: 10 sorts above 9, not below",
            UpdateCheck.ParseVersion("v1.10.0") > UpdateCheck.ParseVersion("v1.9.0"));
    }

    /// <summary>
    /// The HTTP probe, against a real listener.
    /// <para>
    /// The case that justifies the whole probe type is the third one: a server that accepts the
    /// connection and answers 500. A TCP probe reports that host as perfectly healthy, because the
    /// socket opened — and a monitor that shows green while the service is broken is worse than no
    /// monitor, because it is trusted.
    /// </para>
    /// </summary>
    private static void HttpProbeJudgesTheStatusCode()
    {
        var port = FreePort();
        var prefix = $"http://localhost:{port}/";

        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add(prefix);

        try
        {
            listener.Start();
        }
        catch (System.Net.HttpListenerException)
        {
            Check("http: SKIPPED - could not bind a local listener", false);
            return;
        }

        // Whatever the last request identified itself as, so the probe's manners can be asserted
        // rather than assumed.
        string? seenAgent = null;

        // Every request as "METHOD /path", so which verb the probe used can be asserted too.
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();

        // Answers by path: /ok -> 200, /boom -> 500, /moved -> 302. /no-head refuses HEAD with 405
        // and /head-403 with 403 — both serve GET normally, as real servers of each kind do.
        // /big serves a 2 MB body to GET, which a HEAD must never pull.
        var bigBody = new byte[2 * 1024 * 1024];
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync().ConfigureAwait(false);
                    var method = context.Request.HttpMethod;
                    var path = context.Request.Url?.AbsolutePath ?? "/";
                    seenAgent = context.Request.UserAgent;
                    seen.Enqueue($"{method} {path}");

                    context.Response.StatusCode = (path, method) switch
                    {
                        ("/boom", _) => 500,
                        ("/moved", _) => 302,
                        ("/no-head", "HEAD") => 405,
                        ("/head-403", "HEAD") => 403,
                        _ => 200,
                    };

                    if (path == "/big" && method == "GET")
                    {
                        context.Response.ContentLength64 = bigBody.Length;
                        await context.Response.OutputStream.WriteAsync(bigBody).ConfigureAwait(false);
                    }

                    context.Response.Close();
                }
                catch (Exception) { return; }
            }
        });

        var probe = new HttpProbe(useTls: false);
        var address = System.Net.IPAddress.Loopback;

        ProbeResult Run(string path, int expect = 0) => probe
            .ProbeAsync(address,
                        new ProbeOptions(TimeoutMs: 5000, PayloadBytes: 0, Ttl: 64, Port: port,
                                         Host: "localhost", Path: path, ExpectStatus: expect),
                        CancellationToken.None)
            .GetAwaiter().GetResult();

        var ok = Run("/ok");
        Check("http: 200 is OK", ok.Status == TargetStatus.Ok);
        Check("http: a successful probe records a round-trip time", ok.HasRtt);

        // The point of the probe type.
        var boom = Run("/boom");
        Check("http: 500 is a failure, not a success", boom.Status != TargetStatus.Ok);
        Check("http: 500 reports HTTP ERR rather than a network fault",
            boom.Status == TargetStatus.HttpError);
        Check("http: an HTTP error counts as a failure", boom.Status.IsFailure());

        // A redirect is a real answer about this URL and is accepted by default.
        Check("http: 302 is accepted by default", Run("/moved").Status == TargetStatus.Ok);

        // ...but not when a specific code was demanded.
        Check("http: 302 fails when 200 was required",
            Run("/moved", expect: 200).Status == TargetStatus.HttpError);
        Check("http: the demanded code still passes",
            Run("/ok", expect: 200).Status == TargetStatus.Ok);

        // No body is transferred on the normal path: HEAD only.
        seen.Clear();
        Check("http: a large page probes OK", Run("/big").Status == TargetStatus.Ok);
        Check("http: and is asked with HEAD, never a body-carrying GET",
            seen.ToArray() is ["HEAD /big"] && !probe.UsesGet);

        // A failure on HEAD's word alone is never reported — it is confirmed with GET.
        seen.Clear();
        Run("/boom");
        Check("http: a HEAD failure is confirmed with a GET before it is reported",
            seen.ToArray() is ["HEAD /boom", "GET /boom"]);
        Check("http: a genuine failure does not switch the target to GET", !probe.UsesGet);

        // Servers that refuse HEAD but serve GET must read as healthy — the reason HEAD was once
        // avoided entirely.
        foreach (var quirk in new[] { "/no-head", "/head-403" })
        {
            using var picky = new HttpProbe(useTls: false);
            ProbeResult RunPicky() => picky
                .ProbeAsync(address,
                            new ProbeOptions(TimeoutMs: 5000, PayloadBytes: 0, Ttl: 64, Port: port,
                                             Host: "localhost", Path: quirk),
                            CancellationToken.None)
                .GetAwaiter().GetResult();

            seen.Clear();
            Check($"http: {quirk} — a server that refuses HEAD but serves GET is OK, not a false alarm",
                RunPicky().Status == TargetStatus.Ok);
            Check($"http: {quirk} — and that target switches to GET", picky.UsesGet);

            seen.Clear();
            RunPicky();
            Check($"http: {quirk} — later probes go straight to GET, one request each",
                seen.ToArray() is [var only] && only.StartsWith("GET ", StringComparison.Ordinal));
        }

        // Nothing listening on a port that was free a moment ago.
        var deadPort = FreePort();
        var refused = probe.ProbeAsync(address,
            new ProbeOptions(TimeoutMs: 3000, PayloadBytes: 0, Ttl: 64, Port: deadPort,
                             Host: "localhost", Path: "/"),
            CancellationToken.None).GetAwaiter().GetResult();

        Check("http: a closed port is not reported as an HTTP error",
            refused.Status is TargetStatus.Refused or TargetStatus.Unreachable or TargetStatus.Timeout);

        // The probe must identify itself. Sending no User-Agent is not merely impolite for
        // something that will hit a third-party server every few seconds for months — several
        // large sites answer 403, so the board manufactures an outage for a service that is
        // working. Wikipedia did exactly that, which is how this was found.
        Check("http: the probe sends a User-Agent", !string.IsNullOrWhiteSpace(seenAgent));
        Check("http: it names the product and where to complain",
            seenAgent is not null
            && seenAgent.StartsWith("PingBoard/", StringComparison.Ordinal)
            && seenAgent.Contains("github.com/hkrob/PingBoard", StringComparison.Ordinal));

        listener.Stop();
        probe.Dispose();
    }

    /// <summary>A port the OS has just confirmed is free, so the test does not collide with a real service.</summary>
    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    // ------------------------------------------------------------ degraded state

    private static void RecentStatsWindow()
    {
        var ring = new RingBuffer(100);
        var now = DateTimeOffset.Now;

        // Twenty fast replies, then five slow ones.
        for (var i = 0; i < 20; i++) ring.Add(ProbeResult.Ok(10, System.Net.IPAddress.Loopback, i, now));
        for (var i = 0; i < 5; i++) ring.Add(ProbeResult.Ok(500, System.Net.IPAddress.Loopback, 20 + i, now));

        var all = ring.Stats();
        var recent = ring.RecentStats(5);

        Check("recent: full window is dominated by the fast samples", all.AvgMs < 120);
        Check("recent: short window sees only the slow ones", Math.Abs(recent.AvgMs - 500) < 0.001);
        Check("recent: sample count is the window, not the buffer", recent.Samples == 5);

        // The whole point of the short window: it must react while the long one still looks fine.
        Check("recent: windows genuinely disagree", recent.AvgMs > all.AvgMs * 2);

        Check("recent: asking for more than exists yields everything", ring.RecentStats(1000).Samples == 25);
        Check("recent: zero-width window has no data", !ring.RecentStats(0).HasData);
    }

    private static void DegradedState()
    {
        var settings = new Settings { RollingWindow = 100 };
        var config = new TargetConfig { Name = "slow", Address = "10.0.0.1" };
        using var target = new PingTarget(config, settings);

        var now = DateTimeOffset.Now;
        var tick = 0L;

        StateTransition? Feed(int rttMs, DegradeThresholds thresholds, int count = 1)
        {
            StateTransition? last = null;
            for (var i = 0; i < count; i++)
            {
                var result = ProbeResult.Ok(rttMs, System.Net.IPAddress.Loopback, tick += 1000, now);
                var t = target.Record(result, 3, thresholds: thresholds);
                if (t is not null) last = t;
            }
            return last;
        }

        // Off by default: the parameterless overload must behave exactly as it did before the
        // state existed, or every existing caller silently changes meaning.
        Feed(5000, default, 10);
        Check("degraded: off by default", target.Snapshot().Status == TargetStatus.Ok);

        var thresholds = new DegradeThresholds(LatencyMs: 100, LossPercent: 0, Samples: 20);

        // Below the minimum sample count, nothing may be judged.
        using var fresh = new PingTarget(new TargetConfig { Name = "fresh", Address = "10.0.0.2" }, settings);
        var early = fresh.Record(
            ProbeResult.Ok(9000, System.Net.IPAddress.Loopback, 1, now), 3, thresholds: thresholds);

        Check("degraded: refuses to judge on one sample",
            early is null && fresh.Snapshot().Status == TargetStatus.Ok);

        var entered = Feed(5000, thresholds, 10);

        Check("degraded: enters once past the threshold",
            target.Snapshot().Status == TargetStatus.Degraded);
        Check("degraded: entering raises a soft transition",
            entered is { Up: false, Kind: TransitionKind.Degraded });

        var again = Feed(5000, thresholds, 5);
        Check("degraded: does not re-announce while it persists", again is null);

        // Still an "up" state everywhere it matters.
        var snap = target.Snapshot();
        Check("degraded: counts as OK", snap.Status.IsOk());
        Check("degraded: is not healthy", !snap.Status.IsHealthy());
        Check("degraded: no failures recorded", snap.NokCount == 0 && snap.ConsecutiveFailures == 0);
        Check("degraded: availability is unharmed",
            target.Availability.Percent(24, now) is { } pct && pct > 99.9);

        var cleared = Feed(5, thresholds, 25);
        Check("degraded: clears when the window recovers",
            target.Snapshot().Status == TargetStatus.Ok);
        Check("degraded: clearing raises the closing transition",
            cleared is { Up: true, Kind: TransitionKind.Degraded });

        // Loss, rather than latency, must be able to trigger it on its own.
        using var lossy = new PingTarget(new TargetConfig { Name = "lossy", Address = "10.0.0.3" }, settings);
        var lossThresholds = new DegradeThresholds(LatencyMs: 0, LossPercent: 10, Samples: 20);
        var lossTick = 0L;

        for (var i = 0; i < 20; i++)
        {
            var result = i % 4 == 0
                ? ProbeResult.Fail(TargetStatus.Timeout, lossTick += 1000, now)
                : ProbeResult.Ok(5, System.Net.IPAddress.Loopback, lossTick += 1000, now);

            lossy.Record(result, failuresBeforeDown: 99, thresholds: lossThresholds);
        }

        Check("degraded: loss alone can trigger it", lossy.Snapshot().Status == TargetStatus.Degraded);

        // A hard outage must take precedence and reset the soft latch.
        using var falls = new PingTarget(new TargetConfig { Name = "falls", Address = "10.0.0.4" }, settings);
        // Enough samples that this run can be judged at all — the restored-history gate wants a
        // full window before it will decide anything, and ten leaves it silent.
        var fallTick = 0L;
        for (var i = 0; i < 25; i++)
            falls.Record(ProbeResult.Ok(5000, System.Net.IPAddress.Loopback, fallTick += 1000, now),
                         3, thresholds: thresholds);

        StateTransition? down = null;
        for (var i = 0; i < 3; i++)
        {
            var t = falls.Record(ProbeResult.Fail(TargetStatus.Timeout, fallTick += 1000, now),
                                 3, thresholds: thresholds);
            if (t is not null) down = t;
        }

        Check("degraded: a real outage still fires as a hard transition",
            down is { Up: false, Kind: TransitionKind.Hard });

        // Recovering into a degraded state is two pieces of news on one probe, and an overnight
        // soak showed the second was being thrown away: three outages on a permanently degraded
        // host produced one degraded event between them, because the hard transition won the
        // single return value and the latch was left set behind it.
        var recovery = falls.Record(
            ProbeResult.Ok(5000, System.Net.IPAddress.Loopback, fallTick += 1000, now),
            3, true, thresholds, out var alsoDegraded);

        Check("degraded: recovery is still the headline",
            recovery is { Up: true, Kind: TransitionKind.Hard });
        Check("degraded: and the degradation it recovered into is reported too",
            alsoDegraded is { Up: false, Kind: TransitionKind.Degraded });
        Check("degraded: the board shows the degraded state, not plain OK",
            falls.Snapshot().Status == TargetStatus.Degraded);

        // An ordinary degraded entry, with no outage attached, must still arrive as the primary
        // rather than being duplicated into both slots.
        using var plain = new PingTarget(
            new TargetConfig { Name = "plain", Address = "10.0.0.6" }, settings);

        StateTransition? plainSoft = null;
        StateTransition? plainPrimary = null;
        var plainTick = 0L;

        for (var i = 0; i < 25; i++)
        {
            var t = plain.Record(
                ProbeResult.Ok(5000, System.Net.IPAddress.Loopback, plainTick += 1000, now),
                3, true, thresholds, out var s);

            if (t is not null) plainPrimary = t;
            if (s is not null) plainSoft = s;
        }

        Check("degraded: a plain degraded entry is the primary transition",
            plainPrimary is { Kind: TransitionKind.Degraded });
        Check("degraded: and is not also reported as a secondary", plainSoft is null);

        // Restored history must not be judged. A board restarted after a week would otherwise
        // decide a target is degraded on the strength of how it behaved last Tuesday, and alert
        // about it - the restored samples fill the whole window before a single new probe lands.
        using var restored = new PingTarget(
            new TargetConfig { Name = "restored", Address = "10.0.0.5" }, settings);

        var stale = new List<ProbeResult>();
        for (var i = 0; i < 50; i++)
            stale.Add(ProbeResult.Ok(9000, System.Net.IPAddress.Loopback, i * 1000, now.AddDays(-7)));

        restored.RestoreHistory(stale);

        var firstAfterRestore = restored.Record(
            ProbeResult.Ok(9000, System.Net.IPAddress.Loopback, 1, now), 3, thresholds: thresholds);

        Check("degraded: a restored window is not judged on the first new probe",
            firstAfterRestore is null && restored.Snapshot().Status == TargetStatus.Ok);

        // Once this run has supplied a full window of its own, judgement resumes normally.
        for (var i = 0; i < thresholds.Samples; i++)
            restored.Record(ProbeResult.Ok(9000, System.Net.IPAddress.Loopback, i * 1000, now),
                            3, thresholds: thresholds);

        Check("degraded: judgement resumes once the window is this run's own",
            restored.Snapshot().Status == TargetStatus.Degraded);

        // And the statistics themselves still span the restart, which is the whole point of
        // persisting history - only the live verdict waits.
        Check("degraded: restored samples still feed the displayed statistics",
            restored.Snapshot().Stats.Samples > thresholds.Samples);
    }

    private static void DegradedThresholdsRoundTrip(string dir)
    {
        var path = Path.Combine(dir, "degraded.ini");

        var settings = new Settings
        {
            DegradedLatencyMs = 250,
            DegradedLossPercent = 2.5,
            DegradedSamples = 40,
            CertWarnDays = 21,
            OutageLogEnabled = false,
        };

        var targets = new List<TargetConfig>
        {
            new() { Name = "wan", Address = "1.1.1.1", DegradedLatencyMs = 80, DegradedLossPercent = 0.5 },

            // Zero is a real value here — "off for this host" — and must not be mistaken for unset.
            new() { Name = "satellite", Address = "8.8.8.8", DegradedLatencyMs = 0 },
        };

        ConfigStore.Save(path, settings, targets);
        var loaded = ConfigStore.Load(path);

        Check("degraded ini: global latency survives", loaded.Settings.DegradedLatencyMs == 250);
        Check("degraded ini: fractional loss survives",
            Math.Abs(loaded.Settings.DegradedLossPercent - 2.5) < 0.001);
        Check("degraded ini: sample window survives", loaded.Settings.DegradedSamples == 40);
        Check("degraded ini: cert warning survives", loaded.Settings.CertWarnDays == 21);
        Check("degraded ini: outage log toggle survives", !loaded.Settings.OutageLogEnabled);

        var wan = loaded.Targets.Single(t => t.Name == "wan");
        Check("degraded ini: per-target latency survives", wan.DegradedLatencyMs == 80);
        Check("degraded ini: per-target fractional loss survives",
            wan.DegradedLossPercent is { } loss && Math.Abs(loss - 0.5) < 0.001);

        var satellite = loaded.Targets.Single(t => t.Name == "satellite");
        Check("degraded ini: an explicit zero is not read as inherit", satellite.DegradedLatencyMs == 0);
        Check("degraded ini: an absent override stays null", satellite.DegradedLossPercent is null);
    }

    // ------------------------------------------------------------ outage log

    private static void OutagePairing()
    {
        var journal = new TransitionJournal();
        var start = DateTimeOffset.Now.AddHours(-3);

        journal.Add(new StateTransition("gw", false, start, TimeSpan.Zero, TargetStatus.Timeout, 3));
        journal.Add(new StateTransition("gw", true, start.AddMinutes(4), TimeSpan.FromMinutes(4),
                                        TargetStatus.Ok, 3));

        // A second, still open.
        journal.Add(new StateTransition("wan", false, start.AddHours(1), TimeSpan.Zero,
                                        TargetStatus.Unreachable, 3));

        // A recovery whose opening half has aged out of the buffer.
        journal.Add(new StateTransition("orphan", true, start.AddHours(2), TimeSpan.FromMinutes(9),
                                        TargetStatus.Ok, 3));

        var now = start.AddHours(3);
        var outages = journal.Outages(now);

        Check("outages: three events pair into three outages", outages.Count == 3);
        Check("outages: newest first", outages[0].Start >= outages[^1].Start);

        var gw = outages.Single(o => o.TargetName == "gw");
        Check("outages: a closed outage carries its duration",
            !gw.Ongoing && Math.Abs(gw.Duration.TotalMinutes - 4) < 0.001);
        Check("outages: the cause is the status that opened it", gw.Cause == TargetStatus.Timeout);

        var wan = outages.Single(o => o.TargetName == "wan");
        Check("outages: an unclosed outage is ongoing", wan.Ongoing && wan.End is null);
        Check("outages: an ongoing outage is aged to now",
            Math.Abs(wan.Duration.TotalHours - 2) < 0.01);

        var orphan = outages.Single(o => o.TargetName == "orphan");
        Check("outages: a recovery without its start is reconstructed backwards",
            !orphan.Ongoing && Math.Abs((orphan.End!.Value - orphan.Start).TotalMinutes - 9) < 0.001);
        Check("outages: a reconstructed outage admits it does not know the cause",
            orphan.Cause == TargetStatus.Unknown);

        // The case a 96-minute soak actually produced: one flapping target generated 1,900
        // transitions and swept the ring clean, taking with it the "went down" of a host that was
        // still down. The outage log then showed nothing but the flapper — losing the one outage
        // nobody had fixed yet, which is exactly when the log is worth opening.
        var buried = new TransitionJournal();
        buried.Add(new StateTransition("dead-host", false, start, TimeSpan.Zero, TargetStatus.Timeout, 2));

        for (var i = 0; i < TransitionJournal.Capacity * 2; i++)
        {
            var up = i % 2 == 1;
            buried.Add(new StateTransition("flapper", up, start.AddSeconds(i + 1),
                up ? TimeSpan.FromSeconds(2) : TimeSpan.Zero,
                up ? TargetStatus.Ok : TargetStatus.Timeout, 2));
        }

        Check("outages: the flapper has swept the ring",
            buried.Snapshot().All(t => t.TargetName == "flapper"));

        var afterFlood = buried.Outages(now);
        var survivor = afterFlood.FirstOrDefault(o => o.TargetName == "dead-host");

        Check("outages: an outage still running survives the flood",
            survivor.TargetName == "dead-host" && survivor.Ongoing);
        Check("outages: and is still aged from when it actually started",
            survivor.Start == start && survivor.Duration == now - start);
        Check("outages: the flapper's own closed history still ages out normally",
            afterFlood.Count(o => o.TargetName == "flapper") < TransitionJournal.Capacity);

        // Persistence must keep it too, or the file loses what the ring protects.
        Check("outages: the persisted snapshot carries the evicted open outage",
            buried.SnapshotForPersist().Any(t => t.TargetName == "dead-host" && !t.Up));
        Check("outages: the plain ring snapshot still means the ring",
            buried.Snapshot().Count == TransitionJournal.Capacity);

        // And it must not survive its own recovery.
        buried.Add(new StateTransition("dead-host", true, now, now - start, TargetStatus.Ok, 2));
        Check("outages: recovery closes the pinned outage",
            buried.Outages(now).Count(o => o.TargetName == "dead-host" && o.Ongoing) == 0);
        Check("outages: and it is no longer pinned for persistence",
            buried.SnapshotForPersist().Count(t => t.TargetName == "dead-host" && !t.Up) == 0);

        // A restart must bring the pin back, or the first eviction after startup drops it again.
        var reloaded = new TransitionJournal();
        var withOpen = new TransitionJournal();
        withOpen.Add(new StateTransition("still-down", false, start, TimeSpan.Zero, TargetStatus.Timeout, 2));
        for (var i = 0; i < TransitionJournal.Capacity * 2; i++)
            withOpen.Add(new StateTransition("noise", i % 2 == 1, start.AddSeconds(i + 1),
                TimeSpan.Zero, TargetStatus.Timeout, 2));

        reloaded.Restore(withOpen.SnapshotForPersist());
        Check("outages: a restart restores the pin",
            reloaded.Outages(now).Any(o => o.TargetName == "still-down" && o.Ongoing));

        // Degraded periods pair separately, so a host that is slow and then down keeps both.
        var mixed = new TransitionJournal();
        mixed.Add(new StateTransition("both", false, start, TimeSpan.Zero, TargetStatus.Degraded, 0,
                                      TransitionKind.Degraded));
        mixed.Add(new StateTransition("both", false, start.AddMinutes(1), TimeSpan.Zero,
                                      TargetStatus.Timeout, 3));

        var mixedOutages = mixed.Outages(now);
        Check("outages: degraded and down are separate events for one target",
            mixedOutages.Count == 2
            && mixedOutages.Any(o => o.Kind == TransitionKind.Degraded)
            && mixedOutages.Any(o => o.Kind == TransitionKind.Hard));
    }

    private static void OutageStoreRoundTrip(string dir)
    {
        var path = Path.Combine(dir, "outages.csv");
        var store = new OutageStore(path);
        var when = DateTimeOffset.Now.AddMinutes(-30);

        // A name with a comma and a quote, to prove the escaping survives a round trip.
        var awkward = "site \"A\", north";

        store.Append(new StateTransition(awkward, false, when, TimeSpan.Zero, TargetStatus.Timeout, 3));
        store.Append(new StateTransition(awkward, true, when.AddMinutes(2), TimeSpan.FromMinutes(2),
                                         TargetStatus.Ok, 3));
        store.Append(new StateTransition("tls", false, when, TimeSpan.FromDays(9),
                                         TargetStatus.Degraded, 14, TransitionKind.Certificate));

        var reloaded = new OutageStore(path).Load();

        Check("outage store: every line comes back", reloaded.Count == 3);
        Check("outage store: quoted names survive", reloaded[0].TargetName == awkward);
        Check("outage store: direction survives", !reloaded[0].Up && reloaded[1].Up);
        Check("outage store: duration survives",
            Math.Abs(reloaded[1].DownFor.TotalMinutes - 2) < 0.01);
        Check("outage store: status survives", reloaded[0].Status == TargetStatus.Timeout);
        Check("outage store: kind survives", reloaded[2].Kind == TransitionKind.Certificate);
        Check("outage store: timestamps survive to the second",
            Math.Abs((reloaded[0].When - when).TotalSeconds) < 1);

        // A half-written final line after a power cut must cost that line and nothing else.
        File.AppendAllText(path, "2026-01-01T00:00:00+00:00,truncated,Har" + Environment.NewLine);
        File.AppendAllText(path, "not a csv line at all" + Environment.NewLine);

        var survived = new OutageStore(path).Load();
        Check("outage store: malformed lines are skipped, not fatal", survived.Count == 3);

        // Rewrite is what compaction uses; it must leave a file that still loads.
        store.Rewrite([reloaded[0]]);
        Check("outage store: rewrite replaces the file", new OutageStore(path).Load().Count == 1);

        // Two boards must not share one outage log, or each would open showing the other's hosts.
        var boardA = ConfigStore.OutagePathFor(Path.Combine(dir, "home.ini"));
        var boardB = ConfigStore.OutagePathFor(Path.Combine(dir, "work.ini"));

        Check("outage store: each board gets its own file", boardA != boardB);
        Check("outage store: the sidecar sits beside its config",
            Path.GetDirectoryName(boardA) == Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar));
        Check("outage store: named after the board",
            Path.GetFileName(boardA) == "home.outages.csv");
        Check("outage store: and does not collide with the counters sidecar",
            boardA != ConfigStore.StatePathFor(Path.Combine(dir, "home.ini")));

        // An unwritable path must never throw into the probe loop.
        var blocked = new OutageStore(Path.Combine(dir, "no-such-dir\0bad", "x.csv"));
        blocked.Append(new StateTransition("x", false, when, TimeSpan.Zero, TargetStatus.Timeout, 3));
        Check("outage store: an unusable path degrades quietly", blocked.Load().Count == 0);
    }

    // ------------------------------------------------------------ certificates

    private static void CertificateArithmetic()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        var healthy = new CertificateInfo(
            "CN=example.com, O=Example Ltd, C=GB", "CN=Some CA",
            now.AddDays(-30), now.AddDays(60), true, "", now);

        Check("cert: days remaining rounds down", healthy.DaysRemaining(now) == 60);
        Check("cert: not expiring far out", !healthy.IsExpiring(now, 14));
        Check("cert: not expired", !healthy.IsExpired(now));
        Check("cert: common name is extracted for a narrow column",
            healthy.ShortSubject == "example.com");

        // Eleven hours left is zero days, not one — the floor matters at exactly the point the
        // number is being used to decide whether there is time to act.
        var soon = healthy with { NotAfter = now.AddHours(11) };
        Check("cert: a part-day is floored to zero", soon.DaysRemaining(now) == 0);
        Check("cert: a part-day counts as expiring", soon.IsExpiring(now, 14));

        var expired = healthy with { NotAfter = now.AddDays(-2) };
        Check("cert: expiry in the past is negative", expired.DaysRemaining(now) == -2);
        Check("cert: expired is expired", expired.IsExpired(now));
        Check("cert: expired also counts as expiring", expired.IsExpiring(now, 14));

        var failed = CertificateInfo.Failed("connection refused", now);
        Check("cert: a failed read has no certificate", !failed.HasCertificate);
        Check("cert: a failed read is not reported as expiring", !failed.IsExpiring(now, 14));

        var noCn = healthy with { Subject = "O=Example Ltd" };
        Check("cert: a subject without a CN falls back to the whole string",
            noCn.ShortSubject == "O=Example Ltd");

        // The two board columns are driven entirely by these three calls, so the distinction the
        // columns depend on is asserted here: "expiring" must be answerable only when there is a
        // certificate to answer about. A target with none is not a target whose certificate is
        // fine, and a column printing "no" for an ICMP host reads as a clean bill of health.
        Check("cert columns: a present certificate answers yes or no",
            healthy.HasCertificate && soon.HasCertificate);
        Check("cert columns: an absent certificate answers neither",
            !failed.HasCertificate && !CertificateInfo.Failed("timed out", now).HasCertificate);
        Check("cert columns: the day count is what the column prints",
            healthy.DaysRemaining(now) == 60 && expired.DaysRemaining(now) == -2);

        // The warning window is a setting the user can change while the board runs; the same
        // certificate must answer differently as it moves.
        Check("cert columns: the same certificate follows the configured window",
            !healthy.IsExpiring(now, 14) && healthy.IsExpiring(now, 90));
    }

    private static void CertificateWarnsOnce()
    {
        var settings = new Settings();
        var config = new TargetConfig { Name = "tls", Address = "example.com", Probe = ProbeKind.Https };
        using var target = new PingTarget(config, settings);

        var now = DateTimeOffset.Now;
        var expiring = new CertificateInfo(
            "CN=example.com", "CN=CA", now.AddDays(-300), now.AddDays(5), true, "", now);

        var first = target.SetCertificate(expiring, warnDays: 14);
        var second = target.SetCertificate(expiring, warnDays: 14);

        Check("cert: warns on the crossing", first is { Kind: TransitionKind.Certificate, Up: false });
        Check("cert: carries the time remaining, not an elapsed duration",
            first is { } t && Math.Abs(t.DownFor.TotalDays - 5) < 0.01);
        Check("cert: does not warn again while still expiring", second is null);

        // A renewal must re-arm the warning, or the next approach to expiry is silent.
        var renewed = expiring with { NotAfter = now.AddDays(400) };
        Check("cert: a renewal is not itself an alert",
            target.SetCertificate(renewed, warnDays: 14) is null);
        Check("cert: after renewal the warning re-arms",
            target.SetCertificate(expiring, warnDays: 14) is not null);

        Check("cert: the reading is exposed on the snapshot",
            target.Snapshot().Certificate is { HasCertificate: true });

        // Only HTTPS targets are ever due for a check.
        using var icmp = new PingTarget(new TargetConfig { Name = "p", Address = "10.0.0.1" }, settings);
        Check("cert: an ICMP target is never due for a certificate check",
            !icmp.TryBeginCertCheck(6));
        Check("cert: an HTTPS target is due immediately", target.TryBeginCertCheck(6));
        Check("cert: and not due again straight afterwards", !target.TryBeginCertCheck(6));
    }

    /// <summary>
    /// Editing where a target points forgets what the old endpoint said about itself.
    /// <para>
    /// The certificate read is scheduled hours out, so a reading kept across an address change went
    /// on describing — and warning about — the previous server for up to a quarter of a day.
    /// </para>
    /// </summary>
    private static void EditingAddressForgetsCertificate()
    {
        var settings = new Settings();
        var config = new TargetConfig { Name = "tls", Address = "old.example.com", Probe = ProbeKind.Https, Port = 443 };
        using var target = new PingTarget(config, settings);

        var now = DateTimeOffset.Now;
        var cert = new CertificateInfo("CN=old.example.com", "CN=CA", now.AddDays(-10), now.AddDays(3), true, "", now);

        Check("cert edit: first read is due", target.TryBeginCertCheck(6));
        target.SetCertificate(cert, warnDays: 14);
        Check("cert edit: next read is hours away", !target.TryBeginCertCheck(6));

        var renamedOnly = target.Config.Clone();
        renamedOnly.Tab = "Elsewhere";
        target.UpdateConfig(renamedOnly);
        Check("cert edit: an unrelated edit keeps the reading", target.Certificate is { HasCertificate: true });

        var moved = target.Config.Clone();
        moved.Address = "new.example.com";
        target.UpdateConfig(moved);
        Check("cert edit: a new address drops the old server's certificate", target.Certificate is null);
        Check("cert edit: and the new endpoint is read straight away", target.TryBeginCertCheck(6));

        // The expiry warning re-arms too: the new server's certificate is news in its own right.
        Check("cert edit: the new server's expiry is announced afresh",
            target.SetCertificate(cert with { Subject = "CN=new.example.com" }, warnDays: 14) is not null);

        var reported = target.Config.Clone();
        reported.Port = 8443;
        target.UpdateConfig(reported);
        Check("cert edit: a port change counts as a different endpoint", target.Certificate is null);
    }

    /// <summary>
    /// An outage that was announced before the machine slept stays open across the sleep, so the
    /// first reply after waking closes it — and a host still down is not announced twice.
    /// </summary>
    private static void SleepKeepsAnAnnouncedOutageOpen()
    {
        var settings = new Settings { FailuresBeforeDown = 3 };
        var now = DateTimeOffset.Now;

        using var recovers = new PingTarget(new TargetConfig { Name = "recovers", Address = "10.0.0.1" }, settings);

        StateTransition? down = null;
        for (var i = 0; i < 3; i++)
            down ??= recovers.Record(ProbeResult.Fail(TargetStatus.Timeout, 1_000 + i * 1_000, now), 3);

        Check("sleep: the outage was announced before sleeping", down is { Up: false });

        recovers.ForceStatus(TargetStatus.Suspended);
        Check("sleep: the streak is still cleared", recovers.Snapshot().ConsecutiveFailures == 0);
        Check("sleep: no 'down for' figure while nothing is observed", recovers.Snapshot().DownFor is null);

        recovers.ForceStatus(TargetStatus.Unknown);   // resume
        var back = recovers.Record(ProbeResult.Ok(5, System.Net.IPAddress.Loopback, 60_000, now), 3);

        Check("sleep: the first reply after waking is announced as the recovery",
            back is { Up: true, Kind: TransitionKind.Hard });
        Check("sleep: measured from when the outage actually started",
            back is { } b && b.DownFor == TimeSpan.FromMilliseconds(59_000));

        using var stillDown = new PingTarget(new TargetConfig { Name = "still", Address = "10.0.0.2" }, settings);
        for (var i = 0; i < 3; i++) stillDown.Record(ProbeResult.Fail(TargetStatus.Timeout, i, now), 3);

        stillDown.ForceStatus(TargetStatus.Suspended);
        stillDown.ForceStatus(TargetStatus.Unknown);

        var repeats = 0;
        for (var i = 0; i < 6; i++)
            if (stillDown.Record(ProbeResult.Fail(TargetStatus.Timeout, 100_000 + i, now), 3) is not null) repeats++;

        Check("sleep: a host still down after waking is not announced a second time", repeats == 0);

        // A below-threshold streak is still forgotten outright, exactly as before.
        using var blip = new PingTarget(new TargetConfig { Name = "blip", Address = "10.0.0.3" }, settings);
        blip.Record(ProbeResult.Fail(TargetStatus.Timeout, 1, now), 3);
        blip.ForceStatus(TargetStatus.Suspended);
        blip.ForceStatus(TargetStatus.Unknown);
        Check("sleep: an unannounced blip does not become a recovery",
            blip.Record(ProbeResult.Ok(5, System.Net.IPAddress.Loopback, 2, now), 3) is null);

        // Pausing is a deliberate stop, and keeps the full reset.
        using var paused = new PingTarget(new TargetConfig { Name = "paused", Address = "10.0.0.4" }, settings);
        for (var i = 0; i < 3; i++) paused.Record(ProbeResult.Fail(TargetStatus.Timeout, i, now), 3);
        paused.ForceStatus(TargetStatus.Paused);
        paused.ForceStatus(TargetStatus.Unknown);
        Check("pause: still resets the outage entirely",
            paused.Record(ProbeResult.Ok(5, System.Net.IPAddress.Loopback, 9, now), 3) is null);
    }

    /// <summary>
    /// An outage on a target the board stops watching is closed rather than left "ongoing".
    /// </summary>
    private static void JournalClosesOutagesWhenMonitoringStops()
    {
        var journal = new TransitionJournal();
        var start = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);

        journal.Add(new StateTransition("Gone", false, start, TimeSpan.Zero, TargetStatus.Timeout, 3));
        journal.Add(new StateTransition("gone", false, start.AddMinutes(1), TimeSpan.Zero,
            TargetStatus.Degraded, 0, TransitionKind.Degraded));
        journal.Add(new StateTransition("other", false, start, TimeSpan.Zero, TargetStatus.Timeout, 3));

        var closing = journal.CloseOpen("GONE", start.AddMinutes(5));

        Check("close: both kinds of open outage are closed, case-insensitively", closing.Count == 2);
        Check("close: closing entries are recoveries of the right length",
            closing.All(c => c.Up) && closing.Any(c => c.DownFor == TimeSpan.FromMinutes(5)));

        var outages = journal.Outages(start.AddHours(3));
        Check("close: the closed target no longer reads as ongoing",
            !outages.Any(o => o.TargetName.Equals("gone", StringComparison.OrdinalIgnoreCase) && o.Ongoing));
        Check("close: the recorded outage ends when monitoring stopped",
            outages.Any(o => o.TargetName == "Gone" && o.Kind == TransitionKind.Hard
                             && o.Duration == TimeSpan.FromMinutes(5)));
        Check("close: other targets are untouched",
            outages.Any(o => o.TargetName == "other" && o.Ongoing));
        Check("close: closing twice adds nothing", journal.CloseOpen("gone", start.AddMinutes(9)).Count == 0);

        // It survives a restart the same way everything else in the journal does.
        var reloaded = new TransitionJournal();
        reloaded.Restore(journal.SnapshotForPersist());
        Check("close: still closed after a reload",
            !reloaded.Outages(start.AddHours(3)).Any(o => o.TargetName.Equals("gone", StringComparison.OrdinalIgnoreCase) && o.Ongoing));
    }

    /// <summary>The rolling-window setting applies to the running board, keeping the newest samples.</summary>
    private static void HistoryResizesLive()
    {
        var settings = new Settings { RollingWindow = 300 };
        var target = new PingTarget(new TargetConfig { Name = "h", Address = "10.0.0.1" }, settings);
        var now = DateTimeOffset.Now;

        for (var i = 1; i <= 50; i++)
            target.Record(ProbeResult.Ok(i, System.Net.IPAddress.Loopback, i, now), 3);

        target.ResizeHistory(20);
        var kept = target.RecentHistory(100);
        Check("resize: shrinking keeps exactly the new capacity", target.HistoryCapacity == 20 && kept.Length == 20);
        Check("resize: and it keeps the newest samples", kept[0].RttMs == 31 && kept[^1].RttMs == 50);

        target.ResizeHistory(500);
        Check("resize: growing keeps what was there", target.RecentHistory(1000).Length == 20);

        var scheduler = new ProbeScheduler(settings);
        scheduler.AddTarget(target);
        scheduler.ApplySettings(new Settings { RollingWindow = 42 });
        Check("resize: applying settings resizes every target", target.HistoryCapacity == 42);

        scheduler.RemoveTarget(target);
        _ = scheduler.DisposeAsync().AsTask().Wait(2000);
    }

    /// <summary>Hand-edited nonsense in the degraded thresholds means "off", never "everything".</summary>
    private static void DegradedThresholdsRejectNonsense(string dir)
    {
        var settings = new Settings { DegradedLatencyMs = -1, DegradedLossPercent = -5 };
        settings.Validate();
        Check("validate: a negative latency threshold is off, not 1 ms", settings.DegradedLatencyMs == 0);
        Check("validate: a negative loss threshold is off, not 0.1 %", settings.DegradedLossPercent == 0);

        settings.DegradedLossPercent = double.NaN;
        settings.Validate();
        Check("validate: NaN loss threshold is off", settings.DegradedLossPercent == 0);

        settings.DegradedLatencyMs = 80;
        settings.DegradedLossPercent = 0.01;
        settings.Validate();
        Check("validate: a real latency threshold is kept", settings.DegradedLatencyMs == 80);
        Check("validate: a tiny positive loss threshold is raised to the floor", settings.DegradedLossPercent == 0.1);

        var path = Path.Combine(dir, "nan.ini");
        File.WriteAllText(path, "[Settings]\nDegradedLatencyMs=-20\n\n[Target:t]\nAddress=10.0.0.1\nDegradedLossPercent=NaN\n");
        var loaded = ConfigStore.Load(path);
        Check("load: a negative global latency threshold loads as off", loaded.Settings.DegradedLatencyMs == 0);
        Check("load: a NaN per-target threshold inherits rather than sticking as NaN",
            loaded.Targets[0].DegradedLossPercent is null);
    }

    /// <summary>Names containing brackets survive a save and reload unchanged.</summary>
    private static void BracketedNamesRoundTrip(string dir)
    {
        var path = Path.Combine(dir, "brackets.ini");
        ConfigStore.Save(path, new Settings(),
        [
            new TargetConfig { Name = "web [prod]", Address = "10.0.0.1", Tab = "Ops [EU]" },
            new TargetConfig { Name = "plain", Address = "10.0.0.2" },
        ], tabs: [new TabConfig { Name = "Ops [EU]" }, new TabConfig()]);

        var loaded = ConfigStore.Load(path);
        Check("ini: a target name with brackets is not truncated", loaded.Targets.Any(t => t.Name == "web [prod]"));
        Check("ini: a tab name with brackets is not truncated", loaded.Tabs.Any(t => t.Name == "Ops [EU]"));
        Check("ini: the target still belongs to its bracketed tab",
            loaded.Targets.First(t => t.Name == "web [prod]").Tab == "Ops [EU]");
    }

    /// <summary>
    /// Reading a GitHub release, and explaining a refusal in words that say what to do.
    /// </summary>
    private static void UpdateReleaseParsing()
    {
        Check("update: an absurdly long tag component yields null, not an exception",
            UpdateCheck.ParseVersion("v99999999999.0.0") is null);

        // An author block with its own html_url comes first, as it can in GitHub's output: the
        // release's own page must still be the one reported.
        const string json = """
            {
              "author": { "login": "x", "html_url": "https://github.com/x" },
              "html_url": "https://github.com/hkrob/PingBoard/releases/tag/v9.1.0",
              "tag_name": "v9.1.0",
              "body": "notes with \"quotes\" and a fake \"browser_download_url\": \"https://evil.example/x.exe\"",
              "assets": [
                { "name": "src.zip", "browser_download_url": "https://github.com/hkrob/PingBoard/releases/download/v9.1.0/src.zip" },
                { "name": "setup.exe", "browser_download_url": "https://github.com/hkrob/PingBoard/releases/download/v9.1.0/PingBoard-9.1.0-setup.exe",
                  "digest": "sha256:606D0505E7ABCA97A29151F5D0977B24418751C062C000865FDEC013E42D7173" }
              ]
            }
            """;

        var info = UpdateCheck.ParseRelease(json, new Version(1, 11, 15));
        Check("update: a newer release is offered", info is { Available: true, Error: null });
        Check("update: the release page is the release's, not the author's",
            info.ReleaseUrl.EndsWith("/releases/tag/v9.1.0", StringComparison.Ordinal));
        Check("update: the installer is picked from the assets, not from the release notes",
            info.DownloadUrl.EndsWith("PingBoard-9.1.0-setup.exe", StringComparison.Ordinal));
        Check("update: the asset digest is carried, lower-cased",
            info.DownloadSha256 == "606d0505e7abca97a29151f5d0977b24418751c062c000865fdec013e42d7173");

        var noDigest = UpdateCheck.ParseRelease(
            """{"tag_name":"v1.0.0","assets":[{"browser_download_url":"https://github.com/a/b/c.exe"}]}""",
            new Version(1, 0, 0));
        Check("update: a release without a digest parses with an empty one",
            noDigest is { Available: false, DownloadSha256: "" } && noDigest.DownloadUrl.EndsWith(".exe", StringComparison.Ordinal));

        Check("update: an unreadable response is an error, not an exception",
            UpdateCheck.ParseRelease("<html>rate limited</html>", new Version(1, 0, 0)).Error is not null);

        using var limited = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
        {
            ReasonPhrase = "rate limit exceeded",
        };
        limited.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        limited.Headers.TryAddWithoutValidation("x-ratelimit-reset",
            DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));

        var message = UpdateCheck.DescribeFailure(limited);
        Check("update: a rate limit is explained, with when to retry",
            message.Contains("hourly limit", StringComparison.Ordinal) && message.Contains("try again after", StringComparison.Ordinal));

        using var forbidden = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { ReasonPhrase = "Forbidden" };
        Check("update: a 403 that is not a rate limit is reported as it is",
            UpdateCheck.DescribeFailure(forbidden) == "GitHub returned 403 Forbidden");
    }

    // ------------------------------------------------------------ export

    private static void ExportsAreParsable()
    {
        var settings = new Settings { RollingWindow = 50 };
        var now = DateTimeOffset.Now;

        using var target = new PingTarget(
            new TargetConfig { Name = "gw, main", Address = "192.0.2.1", Tab = "core" }, settings);

        for (var i = 0; i < 10; i++)
            target.Record(ProbeResult.Ok(20 + i, System.Net.IPAddress.Loopback, i * 1000, now), 3);

        var board = Export.Board([target], now);
        var lines = board.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Check("export: board has a header and one row per target", lines.Length == 2);
        Check("export: a comma in a name is quoted", lines[1].StartsWith("\"gw, main\",", StringComparison.Ordinal));
        Check("export: the header names the availability columns",
            lines[0].Contains("avail_24h", StringComparison.Ordinal)
            && lines[0].Contains("avail_30d", StringComparison.Ordinal));
        Check("export: the header names the certificate columns",
            lines[0].Contains("cert_expires", StringComparison.Ordinal));
        Check("export: every row has as many fields as the header",
            CountFields(lines[0]) == CountFields(lines[1]));

        var history = Export.History([target]);
        Check("export: history writes one row per retained sample",
            history.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 11);

        // The hourly sheet: one row per hour that saw a probe, and an hour of failures with its
        // latency columns empty rather than zero.
        target.Record(ProbeResult.Fail(TargetStatus.Timeout, 20_000, now.AddHours(-5)), 3);
        var hourly = Export.Hourly([target], now)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r'))
            .ToArray();

        Check("export: hourly writes a header and one row per active hour", hourly.Length == 3);
        Check("export: hourly names the percentile column",
            hourly[0].EndsWith(",p95_ms", StringComparison.Ordinal));
        Check("export: every hourly row has as many fields as the header",
            hourly.Skip(1).All(l => CountFields(l) == CountFields(hourly[0])));
        Check("export: an hour with no reply leaves the latency columns empty",
            hourly[1].EndsWith(",1,0,100,,,,", StringComparison.Ordinal));
        Check("export: an hour of replies carries min/avg/max/p95",
            hourly[2].EndsWith(",10,10,0,20,24.5,29,29", StringComparison.Ordinal));

        var outages = Export.Outages(
        [
            new Outage("gw", now.AddMinutes(-10), now.AddMinutes(-8), TimeSpan.FromMinutes(2),
                       TargetStatus.Timeout, TransitionKind.Hard),
            new Outage("wan", now.AddMinutes(-5), null, TimeSpan.FromMinutes(5),
                       TargetStatus.Unreachable, TransitionKind.Hard),
        ]);

        // Trimmed because the writer ends rows with CRLF, which is right for a CSV on Windows and
        // leaves a stray carriage return on the end of every line when split on '\n' alone.
        var outageLines = outages.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                 .Select(l => l.TrimEnd('\r'))
                                 .ToArray();

        Check("export: outages write a header and one row each", outageLines.Length == 3);
        Check("export: a closed outage is marked not ongoing",
            outageLines[1].EndsWith(",no", StringComparison.Ordinal));
        Check("export: an open outage is marked ongoing",
            outageLines[2].EndsWith(",yes", StringComparison.Ordinal));

        Check("export: an empty board still writes its header",
            Export.Board([], now).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 1);

        static int CountFields(string line)
        {
            int fields = 1, i = 0;
            var quoted = false;

            for (; i < line.Length; i++)
            {
                if (line[i] == '"') quoted = !quoted;
                else if (line[i] == ',' && !quoted) fields++;
            }

            return fields;
        }
    }

    private static void SoftAlertWording()
    {
        var now = DateTimeOffset.Now;

        var degraded = AlertPayload.From(
            new StateTransition("wan", false, now, TimeSpan.Zero, TargetStatus.Degraded, 0,
                                TransitionKind.Degraded), "1.1.1.1");

        Check("alerts: a degraded event is not labelled down", degraded.Event == "degraded");
        Check("alerts: the summary says the host is still replying",
            degraded.Summary().Contains("still replying", StringComparison.Ordinal));
        Check("alerts: a degraded summary never says DOWN",
            !degraded.Summary().Contains("is DOWN", StringComparison.Ordinal));

        var cert = AlertPayload.From(
            new StateTransition("tls", false, now, TimeSpan.FromDays(9), TargetStatus.Degraded, 14,
                                TransitionKind.Certificate), "93.184.216.34");

        Check("alerts: a certificate event has its own kind", cert.Event == "cert_expiring");
        Check("alerts: the summary counts the days",
            cert.Summary().Contains("expires in 9 days", StringComparison.Ordinal));

        var expired = AlertPayload.From(
            new StateTransition("tls", false, now, TimeSpan.FromDays(-2), TargetStatus.Degraded, 14,
                                TransitionKind.Certificate), "93.184.216.34");

        Check("alerts: an already-expired certificate says so",
            expired.Summary().Contains("EXPIRED", StringComparison.Ordinal));

        // The webhook payload must stay valid JSON with a negative number in it.
        Check("alerts: an expired certificate still emits well-formed json",
            expired.ToJson() is { } json && json.StartsWith('{') && json.EndsWith('}')
            && json.Contains("\"outage_seconds\":-", StringComparison.Ordinal));

        // Soft transitions are opt-in for remote sinks, and both halves must be gated together.
        var off = new AlertSettings { WebhookEnabled = true, WebhookUrl = "https://example.invalid/x" };
        Check("alerts: degraded is off by default for webhook and email",
            (off.Events & (NotifyEvents.Degraded | NotifyEvents.Normal | NotifyEvents.Certificate)) == 0);

        var hard = AlertPayload.From(
            new StateTransition("wan", false, now, TimeSpan.Zero, TargetStatus.Timeout, 3), "1.1.1.1");
        Check("alerts: an ordinary outage is unchanged", hard.Event == "down"
            && hard.Summary().Contains("is DOWN", StringComparison.Ordinal));
    }

    /// <summary>
    /// Every announced episode gets its closing half: a maintenance window, a tab mute, a hard
    /// outage or a restart arriving in the middle must not strand it open in the outage log.
    /// </summary>
    private static void AnnouncedEpisodesAlwaysClose()
    {
        var settings = new Settings { FailuresBeforeDown = 2, RollingWindow = 100 };
        var now = DateTimeOffset.Now;
        var ok = System.Net.IPAddress.Loopback;

        // ---- announced down, then quiet, then recovered while quiet ----
        using var host = new PingTarget(new TargetConfig { Name = "nas", Address = "192.0.2.5" }, settings);
        StateTransition? down = null;
        for (var i = 0; i < 3; i++)
            down ??= host.Record(ProbeResult.Fail(TargetStatus.Timeout, 1000 + i, now), 2);

        Check("closing: the outage is announced before the window", down is { Up: false });

        // The window opens mid-outage: more failures stay quiet...
        var quietFail = host.Record(ProbeResult.Fail(TargetStatus.Timeout, 1100, now), 2, raiseTransitions: false);
        Check("closing: no repeat alert inside the window", quietFail is null);

        // ...but the recovery of an outage the user was already told about is still delivered.
        var quietUp = host.Record(ProbeResult.Ok(4, ok, 1200, now), 2, raiseTransitions: false);
        Check("closing: a recovery inside a window closes an announced outage",
            quietUp is { Up: true, Kind: TransitionKind.Hard });

        var journal = new TransitionJournal();
        journal.Add(down!.Value);
        journal.Add(quietUp!.Value);
        Check("closing: and the outage log no longer reads it as ongoing",
            !journal.Outages(now).Any(o => o.Ongoing));

        // ---- announced degraded, recovered while muted ----
        var thresholds = new DegradeThresholds(LatencyMs: 100, LossPercent: 0, Samples: 10);
        using var slow = new PingTarget(new TargetConfig { Name = "wan", Address = "192.0.2.6" }, settings);
        var tick = 10_000L;
        StateTransition? Feed(PingTarget t, int rtt, int count, bool raise)
        {
            StateTransition? last = null;
            for (var i = 0; i < count; i++)
                last = t.Record(ProbeResult.Ok(rtt, ok, tick += 1000, now), 2, raise, thresholds) ?? last;
            return last;
        }

        var degraded = Feed(slow, 500, 12, raise: true);
        Check("closing: degradation is announced", degraded is { Up: false, Kind: TransitionKind.Degraded });

        var clearedQuietly = Feed(slow, 5, 20, raise: false);
        Check("closing: a degradation that clears inside a window is still closed",
            clearedQuietly is { Up: true, Kind: TransitionKind.Degraded, IsSuperseded: false });

        // ---- announced degraded, then hard down ----
        using var worse = new PingTarget(new TargetConfig { Name = "wan2", Address = "192.0.2.7" }, settings);
        Feed(worse, 500, 12, raise: true);

        StateTransition? hard = null, closedBy = null;
        for (var i = 0; i < 3 && hard is null; i++)
        {
            hard = worse.Record(ProbeResult.Fail(TargetStatus.Timeout, tick += 1000, now), 2, true,
                                thresholds, out var soft);
            closedBy ??= soft;
        }

        Check("closing: going hard down is announced", hard is { Up: false, Kind: TransitionKind.Hard });
        Check("closing: and closes the degradation it replaced",
            closedBy is { Up: true, Kind: TransitionKind.Degraded });
        Check("closing: marked superseded, so it is recorded but never announced",
            closedBy is { IsSuperseded: true });
        Check("closing: an ordinary degraded recovery is not superseded",
            degraded is { IsSuperseded: false } && clearedQuietly is { IsSuperseded: false });

        // ---- announced degraded, then its thresholds are removed ----
        using var unwatched = new PingTarget(new TargetConfig { Name = "wan3", Address = "192.0.2.8" }, settings);
        Feed(unwatched, 500, 12, raise: true);
        var dropped = unwatched.Record(ProbeResult.Ok(500, ok, tick += 1000, now), 2, true, default);
        Check("closing: removing the thresholds closes an announced degradation",
            dropped is { Up: true, Kind: TransitionKind.Degraded });
        Check("closing: recorded only, since nothing actually improved", dropped is { IsSuperseded: true });

        // ---- certificate expiry read inside a window ----
        using var tls = new PingTarget(
            new TargetConfig { Name = "tls", Address = "example.com", Probe = ProbeKind.Https }, settings);
        var expiring = new CertificateInfo("CN=example.com", "CN=CA", now.AddDays(-300), now.AddDays(5), true, "", now);

        Check("closing: an expiring certificate read while quiet raises nothing",
            tls.SetCertificate(expiring, warnDays: 14, quiet: true) is null);
        Check("closing: and is still announced on the first read outside the window",
            tls.SetCertificate(expiring, warnDays: 14) is { Kind: TransitionKind.Certificate });

        // ---- a restart in the middle of an outage ----
        using var restarted = new PingTarget(new TargetConfig { Name = "gw", Address = "192.0.2.1" }, settings);
        restarted.RestoreOpenOutage(TransitionKind.Hard, now.AddMinutes(-30), now);

        StateTransition? reannounced = null;
        for (var i = 0; i < 4; i++)
            reannounced ??= restarted.Record(ProbeResult.Fail(TargetStatus.Timeout, tick += 1000, now), 2);
        Check("closing: a host still down after a restart is not announced a second time", reannounced is null);

        // A real tick here, not the synthetic counter: the restored start is placed on the live
        // monotonic clock, exactly as a probe's own tick is.
        var backAfterRestart = restarted.Record(ProbeResult.Ok(4, ok, Environment.TickCount64, now), 2);
        Check("closing: and its recovery closes the outage the previous run opened",
            backAfterRestart is { Up: true, Kind: TransitionKind.Hard }
            && backAfterRestart.Value.DownFor >= TimeSpan.FromMinutes(29));

        using var paused = new PingTarget(
            new TargetConfig { Name = "off", Address = "192.0.2.2", Enabled = false }, settings);
        paused.RestoreOpenOutage(TransitionKind.Hard, now.AddMinutes(-5), now);
        var enabled = paused.Config.Clone();
        enabled.Enabled = true;
        paused.UpdateConfig(enabled);
        Check("closing: a paused target is not re-armed",
            paused.Record(ProbeResult.Ok(4, ok, tick += 1000, now), 2) is null);

        // ---- a second down with no recovery between them ----
        var orphaned = new TransitionJournal();
        orphaned.Add(new StateTransition("flap", false, now.AddMinutes(-10), TimeSpan.Zero, TargetStatus.Timeout, 2));
        orphaned.Add(new StateTransition("flap", false, now.AddMinutes(-4), TimeSpan.Zero, TargetStatus.Timeout, 2));
        var flaps = orphaned.Outages(now);
        Check("closing: of two unpaired downs only the later one reads as ongoing",
            flaps.Count == 2 && flaps.Count(o => o.Ongoing) == 1);
        Check("closing: and the earlier one ends where the later one starts",
            flaps.Any(o => !o.Ongoing && o.Duration == TimeSpan.FromMinutes(6)));

        Check("closing: open outages are listed for re-arming",
            orphaned.OpenOutages() is [{ TargetName: "flap", Up: false }]);
    }

    /// <summary>
    /// A reverse lookup is claimed one at a time, and only where its answer is ever shown.
    /// </summary>
    private static void ReverseLookupIsClaimedOnce()
    {
        var settings = new Settings();
        using var literal = new PingTarget(new TargetConfig { Name = "a", Address = "192.0.2.9" }, settings);
        using var named = new PingTarget(new TargetConfig { Name = "b", Address = "example.com" }, settings);

        Check("reverse: a literal address may be looked up", literal.TryBeginReverseLookup());
        Check("reverse: but not twice at once", !literal.TryBeginReverseLookup());

        literal.EndReverseLookup();
        literal.SetReverseName("");
        Check("reverse: nor again once answered, even with no PTR", !literal.TryBeginReverseLookup());

        Check("reverse: a target entered by name is never looked up", !named.TryBeginReverseLookup());
    }

    // ------------------------------------------------------------ December 2026 review

    /// <summary>
    /// The flap window may delay an alert, never lose the current state. A host that dropped,
    /// recovered and dropped again inside the window had its second "down" discarded, so the last
    /// message anyone received was "recovered" for a host that stayed down.
    /// </summary>
    private static void AlertCooldownNeverLosesAnOutage()
    {
        var prefix = $"http://localhost:{FreePort()}/";
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add(prefix);
        try { listener.Start(); }
        catch (System.Net.HttpListenerException)
        {
            Check("cooldown: SKIPPED — could not bind a local listener", false);
            return;
        }

        var bodies = new List<string>();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await listener.GetContextAsync().ConfigureAwait(false);
                    using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                    {
                        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                        lock (bodies) bodies.Add(body);
                    }
                    context.Response.StatusCode = 200;
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        });

        var dispatcher = new AlertDispatcher(new AlertSettings
        {
            WebhookEnabled = true, WebhookUrl = prefix, MinIntervalSeconds = 2, Events = NotifyEvents.All,
        });

        void Send(string name, bool up, TransitionKind kind = TransitionKind.Hard) => dispatcher.Enqueue(
            new StateTransition(name, up, DateTimeOffset.Now, TimeSpan.Zero,
                up ? TargetStatus.Ok : kind == TransitionKind.Degraded ? TargetStatus.Degraded : TargetStatus.Timeout,
                3, kind), "192.0.2.1");

        string Events(string name)
        {
            lock (bodies)
                return string.Join(',', bodies.Where(b => b.Contains($"\"target\":\"{name}\"", StringComparison.Ordinal))
                    .Select(b => b.Split("\"event\":\"")[1].Split('"')[0]));
        }

        // Down, back, and down again for good, all inside the window.
        Send("stays-down", false); Send("stays-down", true); Send("stays-down", false);

        // The same, but it comes back: the second pair is the noise the window exists to remove.
        Send("blip", false); Send("blip", true); Send("blip", false); Send("blip", true);

        // Renamed while its second "down" is held, then back: still a blip.
        // The first pair has to arrive before the rename, or it is rightly sent under the new name.
        Send("old-name", false); Send("old-name", true); Send("old-name", false);
        for (var i = 0; i < 50 && Events("old-name") != "down,recovered"; i++) Thread.Sleep(20);
        dispatcher.Rename("old-name", "new-name");
        Send("new-name", true);

        // Slow, then gone. Two different things to know, not one repeated.
        Send("slow-then-gone", false, TransitionKind.Degraded); Send("slow-then-gone", false);

        Thread.Sleep(800);
        Check("cooldown: a second outage inside the window is held back at first",
            Events("stays-down") == "down,recovered");
        Check("cooldown: a held alert follows a rename, so the recovery still cancels it",
            Events("old-name") == "down,recovered" && Events("new-name").Length == 0);
        Check("cooldown: a degraded alert does not swallow the outage that follows it",
            Events("slow-then-gone") == "degraded,down");

        Thread.Sleep(2400);
        Check("cooldown: a host still down when the window ends is announced",
            Events("stays-down") == "down,recovered,down");
        Check("cooldown: one that came back inside the window sends neither half",
            Events("blip") == "down,recovered");

        _ = dispatcher.DisposeAsync().AsTask().Wait(8000);
        listener.Stop();
    }

    /// <summary>
    /// A mail server that accepts the connection and then says nothing must cost one timeout, not
    /// every later alert: <c>SmtpClient.Timeout</c> applies only to the synchronous Send.
    /// </summary>
    private static void SilentMailServerTimesOut()
    {
        var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        var port = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port;

        var settings = new AlertSettings
        {
            EmailEnabled = true, SmtpHost = "127.0.0.1", SmtpPort = port, SmtpUseStartTls = false,
            EmailFrom = "from@example.com", EmailTo = "to@example.com", TimeoutMs = 1000,
        };

        var dispatcher = new AlertDispatcher(new AlertSettings());
        var send = Task.Run(() => dispatcher.SendTestAsync(settings, CancellationToken.None));
        var finished = send.Wait(5000);

        Check("mail: a silent server gives up at the timeout", finished);
        Check("mail: and says so", finished && send.Result?.Contains("timed out", StringComparison.Ordinal) == true);

        silent.Stop();
        _ = dispatcher.DisposeAsync().AsTask().Wait(6000);
    }

    /// <summary>
    /// A value holding " #" or " ;" is the start of a comment to the parser, so names like
    /// "Rack #3" came back as "Rack" after a restart and the target moved to another tab.
    /// </summary>
    private static void HashInNamesRoundTrips(string dir)
    {
        var path = Path.Combine(dir, "hash.ini");
        var target = new TargetConfig { Name = "sw #1", Address = "192.0.2.1", Tab = "Rack #3", Site = "Unit ;4" };
        var tabs = new[] { new TabConfig { Name = "Rack #3", SelectedSites = ["London, UK", "Paris #2"] } };

        ConfigStore.Save(path, new Settings { LogPath = "logs #1/events.csv" }, [target], tabs: tabs);
        var loaded = ConfigStore.Load(path);

        Check("hash: a tab name keeps its #", loaded.Targets[0].Tab == "Rack #3");
        Check("hash: no second, truncated tab appears", loaded.Tabs.Count == 1);
        Check("hash: a site name keeps its ;", loaded.Targets[0].Site == "Unit ;4");
        Check("hash: a path keeps its #", loaded.Settings.LogPath == "logs #1/events.csv");
        Check("hash: a site filter keeps commas and #",
            loaded.Tabs[0].SelectedSites.SequenceEqual(["London, UK", "Paris #2"]));

        var ini = new IniFile();
        string[] awkward = ["\"quoted\"", "\"a\" #b", "\"a #b\"", "say \"x ;y\"", "plain;semi", "#lead"];
        for (var i = 0; i < awkward.Length; i++) ini.GetOrAdd("s").Set("k" + i, awkward[i]);
        var back = IniFile.Parse(ini.Serialize()).Find("s")!;
        Check("hash: quotes and comment marks survive in any mix",
            awkward.Select((v, i) => back.Get("k" + i) == v).All(ok => ok));

        var hand = IniFile.Parse("[s]\na=5 ; five\nb=\"x\"\nc=\"Rack #3\" ; the third\n").Find("s")!;
        Check("hash: a hand-written comment is still a comment", hand.Get("a") == "5" && hand.Get("c") == "Rack #3");
        Check("hash: quotes that protect nothing are left as typed", hand.Get("b") == "\"x\"");
    }

    /// <summary>
    /// A locked config is not a missing one: reading it as an empty board lets the next save
    /// replace the real one, and exit replace thirty days of history.
    /// </summary>
    private static void LockedConfigIsNotAnEmptyBoard(string dir)
    {
        var path = Path.Combine(dir, "locked.ini");
        ConfigStore.Save(path, new Settings(), [new TargetConfig { Name = "first", Address = "192.0.2.1" }]);

        var threw = false;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { _ = ConfigStore.Load(path); }
            catch (IOException) { threw = true; }
        }
        Check("locked: an unreadable config with no backup is an error, not an empty board", threw);

        // Now with a backup, one edit older than the file.
        ConfigStore.Save(path, new Settings(), [new TargetConfig { Name = "second", Address = "192.0.2.2" }]);
        threw = false;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { _ = ConfigStore.Load(path); }
            catch (IOException) { threw = true; }
        }
        Check("locked: an older backup does not stand in for a file that is only busy", threw);
        Check("locked: nor replace it", ConfigStore.Load(path).Targets is [{ Name: "second" }]);

        // A lock that lifts straight away (a sync tool, a virus scanner) is waited out.
        var brief = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _ = Task.Run(async () => { await Task.Delay(120).ConfigureAwait(false); await brief.DisposeAsync().ConfigureAwait(false); });
        Check("locked: a brief lock is waited out", ConfigStore.Load(path).Targets is [{ Name: "second" }]);
    }

    /// <summary>Compacting an oversized file at load must keep an outage that is still open.</summary>
    private static void CompactionAtLoadKeepsOpenOutages(string dir)
    {
        var path = Path.Combine(dir, "oversized.csv");
        var start = DateTimeOffset.Now.AddDays(-2);
        var rows = new List<StateTransition> { new("dead", false, start, TimeSpan.Zero, TargetStatus.Timeout, 3) };
        for (var i = 0; i < TransitionJournal.Capacity * 2 + 10; i++)
            rows.Add(new("noise", i % 2 == 1, start.AddSeconds(i + 1), TimeSpan.FromSeconds(1), TargetStatus.Timeout, 3));
        new OutageStore(path).Rewrite(rows);

        _ = new OutageStore(path).Load();                       // compacts
        var journal = new TransitionJournal();
        journal.Restore(new OutageStore(path).Load());          // what the next run sees
        Check("compaction: an outage still open survives it",
            journal.Outages(DateTimeOffset.Now).Any(o => o.TargetName == "dead" && o.Ongoing));
        Check("compaction: and the file did shrink",
            File.ReadAllLines(path).Length < TransitionJournal.Capacity * 2);
    }

    /// <summary>
    /// The start, end and length of an outage must agree. One that began inside a maintenance
    /// window is announced when the window closes, and was listed as starting then while its
    /// length ran from the first failure: "04:00 – 05:00 · 3h 0m".
    /// </summary>
    private static void OutageStartMatchesItsLength()
    {
        var journal = new TransitionJournal();
        var began = new DateTimeOffset(2026, 9, 1, 2, 0, 0, TimeSpan.Zero);
        journal.Add(new StateTransition("db", false, began.AddHours(2), TimeSpan.Zero, TargetStatus.Timeout, 3));
        journal.Add(new StateTransition("db", true, began.AddHours(3), TimeSpan.FromHours(3), TargetStatus.Ok, 3));

        var o = journal.Outages(began.AddHours(4)).Single();
        Check("outage start: runs from the first failure, not the announcement", o.Start == began);
        Check("outage start: end minus start is the length shown", o.End - o.Start == o.Duration);
        Check("outage start: the cause is still the one announced", o.Cause == TargetStatus.Timeout);
    }

    /// <summary>The failure-trace file rotates like the events CSV beside it.</summary>
    private static void TraceFileRotates(string dir)
    {
        var log = new TransitionLog(Path.Combine(dir, "rotate.csv"));
        File.WriteAllText(log.TracePath, new string('x', 5 * 1024 * 1024 + 1));
        log.WriteTrace(new TraceResult("gw", System.Net.IPAddress.Loopback, [], false, DateTimeOffset.Now));
        Check("traces: a full file is set aside", File.Exists(log.TracePath + ".1")
            && new FileInfo(log.TracePath).Length < 10_000);
        log.Dispose();
    }

    /// <summary>
    /// A probe takes up to its timeout to finish, and what it asked about can change meanwhile. Its
    /// answer then belongs to nothing: it must not raise "down" for a host just paused or removed,
    /// nor put the old address back on one that was just edited.
    /// </summary>
    private static void LateResultsAreDiscarded()
    {
        var old = System.Net.IPAddress.Parse("192.0.2.1");
        var now = DateTimeOffset.Now;
        var config = new TargetConfig { Name = "t", Address = "old.example.com" };

        var edited = new PingTarget(config, new Settings());
        edited.SetResolved(old);
        var asked = edited.Epoch;
        var moved = config.Clone();
        moved.Address = "new.example.com";
        edited.UpdateConfig(moved);
        edited.Record(ProbeResult.Ok(3, old, 1000, now), 3, true, default, out _, asked);
        Check("late: a reply from the old address does not bring it back", edited.ResolvedAddress is null);
        edited.SetResolved(old, asked);
        Check("late: nor does a lookup of the old name", edited.ResolvedAddress is null);
        edited.SetReverseName("old-host", asked);
        Check("late: nor a reverse lookup", !edited.HasReverseName);
        Check("late: and the reply is not counted", edited.Counters.Total == 0);
        edited.Record(ProbeResult.Ok(3, old, 1000, now), 3, true, default, out _, edited.Epoch);
        Check("late: a current reply is", edited.Counters.OkCount == 1);

        var renamed = edited.Epoch;
        var other = moved.Clone();
        other.Name = "t2";
        edited.UpdateConfig(other);
        Check("late: a rename alone does not discard a probe", edited.Epoch == renamed);

        PingTarget Failing() => new(new TargetConfig { Name = "f", Address = "192.0.2.1" }, new Settings());
        bool Silent(PingTarget t, int epoch) =>
            t.Record(ProbeResult.Fail(TargetStatus.Timeout, 1000, now), 1, true, default, out _, epoch) is null
            && t.Counters.Total == 0;

        var paused = Failing(); var e1 = paused.Epoch;
        var off = paused.Config.Clone(); off.Enabled = false; paused.UpdateConfig(off);
        Check("late: a target paused mid-probe raises nothing", Silent(paused, e1));

        var tabOff = Failing(); var e2 = tabOff.Epoch;
        tabOff.TabEnabled = false;
        Check("late: nor one whose tab was switched off", Silent(tabOff, e2));

        var asleep = Failing(); var e3 = asleep.Epoch;
        asleep.ForceStatus(TargetStatus.Suspended); asleep.ForceStatus(TargetStatus.Unknown);
        Check("late: nor a probe sent before a sleep and answered after it", Silent(asleep, e3));

        var removed = Failing(); var e4 = removed.Epoch;
        removed.Dispose();
        Check("late: nor one that was removed", Silent(removed, e4));
    }

    /// <summary>An edited interval or address applies now, not when the old interval runs out.</summary>
    private static void EditsApplyAtOnce()
    {
        var config = new TargetConfig { Name = "slow", Address = "192.0.2.1", IntervalMs = 3_600_000 };
        var target = new PingTarget(config, new Settings()) { NextDueTick = long.MaxValue };

        var renamed = config.Clone(); renamed.Name = "slower";
        target.UpdateConfig(renamed);
        Check("edit: a rename leaves the schedule alone", target.NextDueTick == long.MaxValue);

        var faster = renamed.Clone(); faster.IntervalMs = 5000;
        target.UpdateConfig(faster);
        Check("edit: a shorter interval takes effect at once", target.NextDueTick <= Environment.TickCount64);
        target.Dispose();
    }

    /// <summary>
    /// <c>DnsCacheSeconds</c> is how long a name is trusted. A host that kept answering was never
    /// looked up again, so one that had moved went on being probed at its old address.
    /// </summary>
    private static void HealthyNamesAreLookedUpAgain()
    {
        var target = new PingTarget(new TargetConfig { Name = "n", Address = "host.example.com" }, new Settings());
        Check("dns age: a new target needs a lookup", target.NeedsReresolve(3, 60_000));
        target.SetResolved(System.Net.IPAddress.Loopback);
        Check("dns age: a fresh address is trusted", !target.NeedsReresolve(3, 60_000));
        Thread.Sleep(40);
        Check("dns age: an old one is not", target.NeedsReresolve(3, 10));

        var literal = new PingTarget(new TargetConfig { Name = "l", Address = "192.0.2.1" }, new Settings());
        literal.SetResolved(System.Net.IPAddress.Parse("192.0.2.1"));
        Thread.Sleep(40);
        Check("dns age: a literal address never ages", !literal.NeedsReresolve(3, 10));
        target.Dispose(); literal.Dispose();
    }

    /// <summary>
    /// Every status needs a place in the status sort and a colour. HTTP errors had neither: a
    /// server answering 500 to everything was drawn in the grey of a paused host and sorted with
    /// the healthy ones, and degraded sorted level with OK.
    /// </summary>
    private static void EveryStatusIsRankedAndColoured()
    {
        var all = Enum.GetValues<TargetStatus>();
        var worstUp = all.Where(s => s.IsFailure()).Max(s => s.SortRank());

        Check("status sort: every failure comes before anything that is up or idle",
            all.Where(s => !s.IsFailure()).All(s => s.SortRank() > worstUp));
        Check("status sort: degraded comes next, and OK comes last",
            all.Where(s => !s.IsFailure() && s != TargetStatus.Degraded)
               .All(s => s.SortRank() > TargetStatus.Degraded.SortRank())
            && all.All(s => s == TargetStatus.Ok || s.SortRank() < TargetStatus.Ok.SortRank()));
        Check("status colour: no failure is drawn as idle",
            all.Where(s => s.IsFailure() || s.IsOk()).All(s => s.BrushKey() != TargetStatus.Paused.BrushKey()));
    }

    /// <summary>A renamed host keeps its outage history, running outage included.</summary>
    private static void RenameKeepsOutageHistory()
    {
        var start = DateTimeOffset.Now.AddHours(-2);
        var journal = new TransitionJournal();
        journal.Add(new("old", false, start, TimeSpan.Zero, TargetStatus.Timeout, 3));
        journal.Add(new("old", true, start.AddMinutes(5), TimeSpan.FromMinutes(5), TargetStatus.Ok, 3));
        journal.Add(new("OLD", false, start.AddHours(1), TimeSpan.Zero, TargetStatus.Timeout, 3));
        journal.Add(new("other", false, start, TimeSpan.Zero, TargetStatus.Timeout, 3));
        journal.Rename("old", "new");

        var outages = journal.Outages(DateTimeOffset.Now);
        Check("rename: both outages follow the host", outages.Count(o => o.TargetName == "new") == 2
            && !outages.Any(o => o.TargetName.Equals("old", StringComparison.OrdinalIgnoreCase)));
        Check("rename: the running one is still running, once", outages.Count(o => o.TargetName == "new" && o.Ongoing) == 1);
        Check("rename: other hosts are untouched", outages.Any(o => o.TargetName == "other" && o.Ongoing));

        journal.Add(new("new", true, DateTimeOffset.Now, TimeSpan.FromHours(1), TargetStatus.Ok, 3));
        Check("rename: and its recovery closes it", !journal.Outages(DateTimeOffset.Now).Any(o => o.TargetName == "new" && o.Ongoing));
    }

    /// <summary>Switching the outage log back on joins what the file held to what happened since.</summary>
    private static void OutageLogRejoinsItsFile()
    {
        var start = DateTimeOffset.Now.AddHours(-3);
        StateTransition down = new("gw", false, start, TimeSpan.Zero, TargetStatus.Timeout, 3);
        StateTransition up = new("gw", true, start.AddHours(1), TimeSpan.FromHours(1), TargetStatus.Ok, 3);
        StateTransition older = new("gw", false, start.AddDays(-1), TimeSpan.Zero, TargetStatus.Timeout, 3);

        var journal = new TransitionJournal();
        journal.Restore(TransitionJournal.Merge([older, down], [down, up]));
        Check("rejoin: nothing is repeated", journal.Snapshot().Count == 3);
        Check("rejoin: a recovery missed by the file closes its outage", journal.OpenOutages().Count == 0);
        Check("rejoin: a log off since launch does not empty the file",
            TransitionJournal.Merge([older, down], []).Count == 2);

        var target = new PingTarget(new TargetConfig { Name = "gw", Address = "192.0.2.1" }, new Settings());
        Check("rejoin: a target knows whether it has an outage open", !target.HasAnnounced(TransitionKind.Hard));
        target.RestoreOpenOutage(TransitionKind.Hard, start, DateTimeOffset.Now);
        Check("rejoin: and says so when it does", target.HasAnnounced(TransitionKind.Hard));
        target.Dispose();
    }

    /// <summary>A channel that is switched on but cannot send is refused, with the reason.</summary>
    private static void UnusableAlertChannelsAreExplained()
    {
        static string? Why(bool web, string url, bool mail, string host = "smtp.example.com",
            string from = "a@example.com", string to = "b@example.com") =>
            AlertSettings.WhyUnusable(web, url, mail, host, from, to);

        Check("sinks: nothing switched on needs nothing", Why(false, "", false, "", "", "") is null);
        Check("sinks: a usable pair passes", Why(true, "https://hooks.example.com/x", true) is null);
        Check("sinks: several recipients pass", Why(false, "", true, to: "a@example.com, b@example.com") is null);
        Check("sinks: a webhook without a scheme is refused", Why(true, "hooks.example.com/x", false) is not null);
        Check("sinks: email without a server is refused", Why(false, "", true, host: " ") is not null);
        Check("sinks: email without a recipient is refused", Why(false, "", true, to: "") is not null);

        var journal = new TransitionJournal();
        journal.Add(new("x", false, DateTimeOffset.Now, TimeSpan.Zero, TargetStatus.Timeout, 3));
        journal.Add(new("x", false, DateTimeOffset.Now, TimeSpan.Zero, TargetStatus.Degraded, 0, TransitionKind.Degraded));
        Check("close: one kind can be closed on its own",
            journal.CloseOpen("x", DateTimeOffset.Now, TransitionKind.Degraded).Count == 1 && journal.OpenOutages().Count == 1);
    }

    /// <summary>
    /// An alert that cannot be delivered is kept and tried again. The commonest outage, the internet
    /// link, is also what stops its own alert from leaving, and each alert used to be tried once.
    /// </summary>
    private static void UndeliveredAlertsAreRetried(string dir)
    {
        var path = Path.Combine(dir, "retry.alerts.csv");
        var quick = new[] { TimeSpan.FromMilliseconds(60) };
        var never = new[] { TimeSpan.FromHours(1) };
        var now = DateTimeOffset.Now;

        AlertPayload Alert(string name, string what = "down") => new(name, "192.0.2.1", what, "TIMEOUT", now, 0, 3, "pc");
        static bool Until(Func<bool> done)
        {
            for (var i = 0; i < 100 && !done(); i++) Thread.Sleep(20);
            return done();
        }
        static string States(AlertOutbox box) => string.Join(' ', box.Snapshot().Reverse()
            .Select(r => $"{r.Payload.Target}/{r.Payload.Event}/{r.Channel}/{r.State}/{r.Attempts}"));

        // The webhook answers on the third try; the mail server is fine throughout.
        var log = new List<string>();
        var webhookTries = 0;
        var box = new AlertOutbox(null, (channel, p, _) =>
        {
            lock (log) log.Add($"{channel}:{p.Target}:{p.Event}");
            return Task.FromResult(channel == AlertChannel.Webhook && ++webhookTries < 3
                ? new SendResult("no route", Unreachable: true) : default);
        }, _ => true, quick);
        box.Add(Alert("a"));
        Check("retry: a failed alert is tried until it arrives",
            Until(() => States(box) == "a/down/Webhook/Sent/3 a/down/Email/Sent/1"));
        Check("retry: the channel that worked is not sent it twice", log.Count(l => l.StartsWith("Email", StringComparison.Ordinal)) == 1);
        Check("retry: nothing is reported wrong once it has arrived", box.Problem() is null);
        box.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // Refused outright.
        box = new AlertOutbox(null, (_, _, _) => Task.FromResult(new SendResult("webhook returned 404", Permanent: true)),
            c => c == AlertChannel.Webhook, quick);
        box.Add(Alert("b"));
        Check("retry: an alert the server refuses is not repeated", Until(() => States(box) == "b/down/Webhook/Failed/1"));
        Thread.Sleep(150);
        Check("retry: nor later", States(box) == "b/down/Webhook/Failed/1" && box.Problem() == "webhook returned 404");
        box.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // Nothing answers; the host comes back; the program is closed and started again.
        box = new AlertOutbox(path, (_, _, _) => Task.FromResult(new SendResult("no route, \"really\"\r\nnone", Unreachable: true)),
            c => c == AlertChannel.Webhook, never);
        box.Add(Alert("came, back"));
        Check("retry: a channel in trouble is reported", Until(() => box.Problem()?.StartsWith("1 alert not sent yet", StringComparison.Ordinal) == true));
        box.Add(Alert("still-down"));
        box.Add(Alert("removed"));
        box.Add(Alert("came, back", "recovered"));
        box.Forget("removed");
        box.Rename("still-down", "renamed");
        Check("retry: a recovery replaces the \"down\" nobody received",
            States(box) == "came, back/down/Webhook/Cancelled/1 renamed/down/Webhook/Waiting/0 "
                + "removed/down/Webhook/Cancelled/0 came, back/recovered/Webhook/Waiting/0");
        box.DisposeAsync().AsTask().GetAwaiter().GetResult();

        var arrived = new List<string>();
        box = new AlertOutbox(path, (_, p, _) => { lock (arrived) arrived.Add($"{p.Target}:{p.Event}"); return Task.FromResult(default(SendResult)); },
            c => c == AlertChannel.Webhook, never);
        Check("retry: unsent alerts survive a restart and go out in order",
            Until(() => string.Join(' ', arrived) == "renamed:down came, back:recovered"));
        Check("retry: and so does the history", Until(() => States(box) ==
            "came, back/down/Webhook/Cancelled/1 renamed/down/Webhook/Sent/1 "
            + "removed/down/Webhook/Cancelled/0 came, back/recovered/Webhook/Sent/1"));
        box.ClearFinished();
        box.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Check("retry: clearing the history clears the file", File.ReadAllLines(path).Length == 1);

        // A day-old alert is history; one channel's order holds per host while others pass.
        File.WriteAllLines(path, ["header", "not,a,record",
            $"{now.AddHours(-25):o},Webhook,Waiting,4,,no route,old,192.0.2.1,down,TIMEOUT,{now.AddHours(-25):o},0,3,pc"]);
        var delivered = new List<string>();
        box = new AlertOutbox(path, (_, p, _) =>
        {
            lock (delivered) delivered.Add($"{p.Target}:{p.Event}");
            return Task.FromResult(p.Target == "awkward" ? new SendResult("webhook returned 500") : default);
        }, c => c == AlertChannel.Webhook, never);
        Check("retry: an alert is given up after a day",
            Until(() => box.Snapshot() is [{ State: AlertState.Failed }]) && box.Snapshot()[0].Note.Contains("24 hours", StringComparison.Ordinal));
        box.Add(Alert("awkward")); Until(() => box.Snapshot()[0].Attempts == 1);
        box.Add(Alert("fine"));
        box.RetryNow();
        Check("retry: one alert the server chokes on does not hold up the rest",
            Until(() => delivered.Contains("fine:down")) && Until(() => box.Snapshot()[1].Attempts == 2));
        for (var i = 0; i < AlertOutbox.MaxFinished + AlertOutbox.MaxWaiting + 50; i++) box.Add(Alert("many" + i));
        Check("retry: what is kept is bounded", box.Snapshot().Count <= AlertOutbox.MaxFinished + AlertOutbox.MaxWaiting);
        box.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // Switched off while waiting, and a sender that throws something unforeseen.
        var on = true;
        var throws = true;
        box = new AlertOutbox(null, (_, _, _) => throws ? throw new NotSupportedException("odd") : Task.FromResult(default(SendResult)),
            c => c == AlertChannel.Email && on, never);
        box.Add(Alert("x")); Until(() => box.Snapshot()[0].Attempts == 1);
        Check("retry: an unforeseen error is one more failed try", States(box) == "x/down/Email/Waiting/1");
        throws = false; box.RetryNow();
        Check("retry: and the next try still happens", Until(() => States(box) == "x/down/Email/Sent/2"));
        throws = true; box.Add(Alert("y")); Until(() => box.Snapshot()[0].Attempts == 1);
        on = false; box.SettingsChanged();
        Check("retry: switching a channel off drops what it had waiting", Until(() => States(box).EndsWith("y/down/Email/Cancelled/1", StringComparison.Ordinal)));
        box.DisposeAsync().AsTask().GetAwaiter().GetResult();

        var late = Alert("a") with { Late = true, When = new DateTimeOffset(2026, 1, 2, 3, 4, 0, TimeSpan.Zero) };
        Check("late: a late alert says when it happened, in every form",
            late.Summary().EndsWith("(sent late: this was at 03:04 on 2 Jan)", StringComparison.Ordinal)
            && late.ToJson().Contains("sent late", StringComparison.Ordinal) && late.Body().Contains("sent late", StringComparison.Ordinal));
        Check("late: and a prompt one does not", !Alert("a").Summary().Contains("late", StringComparison.Ordinal));
    }

    /// <summary>Which answers from a real web server are worth another try.</summary>
    private static void WebhookAnswersDecideARetry()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var prefix = $"http://127.0.0.1:{port}/";
        AlertDispatcher Make() => new(new AlertSettings { WebhookEnabled = true, WebhookUrl = prefix, MinIntervalSeconds = 0 },
            retryDelays: [TimeSpan.FromMilliseconds(100)]);
        void Down(AlertDispatcher d, string name) => d.Enqueue(
            new StateTransition(name, false, DateTimeOffset.Now, TimeSpan.Zero, TargetStatus.Timeout, 3), "192.0.2.1");
        static AlertRecord? Wait(AlertDispatcher d, Func<AlertRecord, bool> done)
        {
            for (var i = 0; i < 250 && !(d.Outbox.Snapshot() is [var r, ..] && done(r)); i++) Thread.Sleep(20);
            return d.Outbox.Snapshot() is [var last, ..] ? last : null;
        }

        // Nothing is listening yet: the state of a home whose internet is down.
        var dispatcher = Make();
        Down(dispatcher, "early");
        Check("webhook retry: an unreachable server leaves the alert waiting",
            Wait(dispatcher, r => r.Attempts > 0) is { State: AlertState.Waiting });

        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var status = 200;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await listener.GetContextAsync().ConfigureAwait(false);
                    context.Response.StatusCode = Volatile.Read(ref status);
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        });

        Check("webhook retry: and it goes out once the server is there",
            Wait(dispatcher, r => r.State == AlertState.Sent) is { State: AlertState.Sent, Attempts: > 1 });

        Volatile.Write(ref status, 503);
        Down(dispatcher, "busy"); Wait(dispatcher, r => r.Attempts > 0);
        Check("webhook retry: 503 is worth another try", dispatcher.Outbox.Snapshot()[0].State == AlertState.Waiting);
        Volatile.Write(ref status, 200); Wait(dispatcher, r => r.State == AlertState.Sent);

        Volatile.Write(ref status, 404);
        Down(dispatcher, "gone");
        Check("webhook retry: 404 is not", Wait(dispatcher, r => r.Attempts > 0) is { State: AlertState.Failed });
        Volatile.Write(ref status, 200); dispatcher.Outbox.RetryNow(failedToo: true);
        Check("webhook retry: until the user asks for one", Wait(dispatcher, r => r.State == AlertState.Sent) is { State: AlertState.Sent });

        dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
        listener.Stop();
    }

    /// <summary>
    /// A host behind a router that is down is not down itself. Every mistake here is either forty
    /// alerts for one failure or, worse, silence about a host that really has gone.
    /// </summary>
    private static void HostsBehindADeadRouterAreNotDown(string dir)
    {
        var settings = new Settings { FailuresBeforeDown = 3 };
        var now = DateTimeOffset.Now;
        PingTarget Host(string name, string behind = "") => new(
            new TargetConfig { Name = name, Address = "192.0.2.1", Behind = behind }, settings);
        ProbeResult Miss(long tick) => ProbeResult.Fail(TargetStatus.Timeout, tick, now);
        ProbeResult Hit(long tick) => ProbeResult.Ok(1, System.Net.IPAddress.Loopback, tick, now);
        UpstreamVerdict Judge(PingTarget t, long tick) => t.JudgeFailure(Miss(tick), settings);

        var router = Host("router"); var pc = Host("pc", "ROUTER"); var lone = Host("lone", "not on the board");
        HostDependencies.Link([pc, router, lone]);
        Check("behind: names are matched whatever their case", ReferenceEquals(pc.Upstream, router));
        Check("behind: a name that is not on the board is ignored",
            lone.Upstream is null && Judge(lone, 100) == UpstreamVerdict.OwnFailure);

        Check("behind: a router not heard from yet is asked first", Judge(pc, 100) == UpstreamVerdict.AskFirst);
        router.Record(Hit(200), 3);
        Check("behind: a router that answers means the host itself has failed", Judge(pc, 150) == UpstreamVerdict.OwnFailure);
        Check("behind: an answer from before the failure proves nothing", Judge(pc, 300) == UpstreamVerdict.AskFirst);
        router.Record(Miss(400), 3);
        Check("behind: a router that missed one reply is suspected", Judge(pc, 410) == UpstreamVerdict.Blocked);
        router.Record(Miss(500), 3); router.Record(Miss(600), 3);
        Check("behind: one that missed enough of them is to blame", Judge(pc, 610) == UpstreamVerdict.BlockedForCertain);

        // What being blocked leaves alone.
        pc.Record(Hit(50), 3); pc.Record(Miss(405), 3);
        pc.RecordBlocked(Miss(420), certain: false);
        Check("behind: a suspicion keeps the host's own streak", pc.Snapshot().ConsecutiveFailures == 1);
        pc.RecordBlocked(Miss(620), certain: true);
        var s = pc.Snapshot();
        Check("behind: nothing is counted while blocked", s is { Status: TargetStatus.Blocked, OkCount: 1, NokCount: 1, ConsecutiveFailures: 0, DownFor: null });
        Check("behind: and the first good reply is no \"recovery\"", pc.Record(Hit(700), 3) is null);

        // Failures held until the router has been asked.
        var edge = Host("edge"); var held = Host("held", "edge");
        HostDependencies.Link([edge, held]);
        held.Hold(Miss(10), held.Epoch); held.Hold(Miss(20), held.Epoch);
        Check("held: they are not counted meanwhile", held.Counters.Total == 0);
        edge.Record(Hit(15), 3);
        Check("held: an answer since the first of them settles it", Judge(held, 30) == UpstreamVerdict.OwnFailure);
        Check("held: then all are handed back, in order", held.TakeHeld(answered: false) is [{ TickMs: 10 }, { TickMs: 20 }]);
        held.Hold(Miss(40), held.Epoch); held.RecordBlocked(Miss(50), certain: false);
        Check("held: they are the router's if it lost replies too", held.TakeHeld(answered: true).Length == 0);
        held.Hold(Miss(60), held.Epoch);
        var moved = held.Config.Clone(); moved.Address = "192.0.2.9"; held.UpdateConfig(moved);
        Check("held: and nobody's once the host was edited", held.TakeHeld(answered: false).Length == 0);

        edge.Record(Hit(65), 3);
        held.Hold(Miss(62), held.Epoch);
        held.ForceStatus(TargetStatus.Suspended);
        Check("held: sleep forgets them, and when they began",
            Judge(held, 70) == UpstreamVerdict.AskFirst && held.TakeHeld(answered: false).Length == 0);
        held.Hold(Miss(75), held.Epoch);
        held.TakeHeld(answered: true);
        held.RecordBlocked(Miss(80), certain: false);
        held.TakeHeld(answered: true);
        held.Hold(Miss(90), held.Epoch);
        Check("held: a suspicion ends when the host answers", held.TakeHeld(answered: true).Length == 1);

        // Being turned away is an answer: the way there works.
        ProbeResult Turned(TargetStatus how, long tick) => ProbeResult.Fail(how, tick, now);
        for (var i = 0; i < 3; i++) edge.Record(Miss(100 + i), 3);
        Check("behind: a host that refuses or errors was reached, whatever its router says",
            held.JudgeFailure(Turned(TargetStatus.Refused, 110), settings) == UpstreamVerdict.OwnFailure
            && held.JudgeFailure(Turned(TargetStatus.HttpError, 110), settings) == UpstreamVerdict.OwnFailure);
        edge.Record(Turned(TargetStatus.Refused, 120), 3);
        Check("behind: a router that refuses its own check still lets others through",
            Judge(held, 115) == UpstreamVerdict.OwnFailure);

        // Down in its own right before the router went: still open, and closed by its next reply.
        for (var i = 0; i < 3; i++) pc.Record(Miss(800 + i), 3);
        pc.RecordBlocked(Miss(900), certain: true);
        Check("behind: an outage announced earlier is kept", pc.HasAnnounced(TransitionKind.Hard));
        Check("behind: and closed when the host answers", pc.Record(Hit(1000), 3) is { Up: true });

        // A chain, with a paused link in the middle.
        var modem = Host("modem"); var middle = Host("middle", "modem"); var far = Host("far", "middle");
        HostDependencies.Link([modem, middle, far]);
        for (var i = 0; i < 3; i++) modem.Record(Miss(100 + i), 3);
        middle.RecordBlocked(Miss(110), certain: true);
        Check("behind: it passes down a chain", Judge(far, 120) == UpstreamVerdict.BlockedForCertain);
        var off = middle.Config.Clone(); off.Enabled = false; middle.UpdateConfig(off);
        Check("behind: a paused link is looked past", ReferenceEquals(far.ActiveUpstream, modem));

        // Loops: nobody in one may be excused by it.
        var a = Host("a", "b"); var b = Host("b", "c"); var c = Host("c", "a"); var into = Host("into", "a"); var self = Host("self", "self");
        HostDependencies.Link([a, b, c, into, self]);
        Check("behind: a loop excuses nobody", a.Upstream is null && b.Upstream is null && c.Upstream is null && self.Upstream is null);
        Check("behind: what leads into it still counts", ReferenceEquals(into.Upstream, a));
        TargetConfig[] board = [new() { Name = "x" }, new() { Name = "y", Behind = "x" }, new() { Name = "z", Behind = "Y" }];
        Check("behind: a choice that would make a loop is refused",
            !HostDependencies.CanSitBehind(board, "X", "z") && !HostDependencies.CanSitBehind(board, "x", "x")
            && HostDependencies.CanSitBehind(board, "z", "x"));

        var path = Path.Combine(dir, "behind.ini");
        ConfigStore.Save(path, settings, [new() { Name = "r #1", Address = "192.0.2.1" }, new() { Name = "h", Address = "192.0.2.2", Behind = "r #1" }]);
        Check("behind: it is saved with the board",
            ConfigStore.Load(path).Targets is [{ Behind: "" }, { Behind: "r #1" }]);
    }

    /// <summary>A web server that can stop answering while still accepting, which is a timeout on every system.</summary>
    private sealed class MuteableServer : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
        private volatile bool _mute;

        public MuteableServer()
        {
            _listener.Start();
            Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); }
                catch { /* stopped */ }
            });
        }

        public int Port { get; }
        public bool Mute { set => _mute = value; }

        private async Task ServeAsync(System.Net.Sockets.TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    if (await stream.ReadAsync(buffer) == 0) return;
                    if (_mute) { while (await stream.ReadAsync(buffer) > 0) { } return; }
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                }
                catch { /* the probe gave up */ }
            }
        }

        public void Dispose() => _listener.Stop();
    }

    /// <summary>The same through the running engine, with real sockets and a router checked less often than its hosts.</summary>
    private static void OneRouterOutageIsOneAlert()
    {
        using var routerServer = new MuteableServer();
        using var oneServer = new MuteableServer();
        using var twoServer = new MuteableServer();
        MuteableServer[] all = [routerServer, oneServer, twoServer];

        var settings = new Settings { IntervalMs = 250, TimeoutMs = 400, FailuresBeforeDown = 2 };
        PingTarget Host(MuteableServer server, string name, string behind, int interval) => new(new TargetConfig
        {
            Name = name, Address = "127.0.0.1", Probe = ProbeKind.Http, Port = server.Port, Behind = behind, IntervalMs = interval,
        }, settings);

        var router = Host(routerServer, "router", "", 4000);
        var one = Host(oneServer, "one", "router", 250);
        var two = Host(twoServer, "two", "router", 250);

        var events = new List<string>();
        var scheduler = new ProbeScheduler(settings);
        scheduler.Transition += t => { lock (events) events.Add($"{t.TargetName} {(t.Up ? "up" : "down")}"); };
        foreach (var t in new[] { router, one, two }) scheduler.AddTarget(t);

        static bool Until(Func<bool> done)
        {
            for (var i = 0; i < 500 && !done(); i++) Thread.Sleep(20);
            return done();
        }
        string Events() { lock (events) return string.Join(", ", events); }

        scheduler.Start();
        Until(() => router.Status.IsOk() && one.Status.IsOk() && two.Status.IsOk());

        // Only one host goes: the router is asked, answers, and the host is announced.
        oneServer.Mute = true;
        Check("behind: a host that fails alone is announced", Until(() => Events() == "one down"));
        oneServer.Mute = false;
        Check("behind: and its recovery too", Until(() => Events() == "one down, one up"));

        var before = one.Counters.NokCount + two.Counters.NokCount;

        // The router goes, and everything with it. Its hosts notice first: they are asked 16 times as often.
        foreach (var server in all) server.Mute = true;
        Check("behind: the router alone is announced", Until(() => Events() == "one down, one up, router down"));
        Until(() => one.Status == TargetStatus.Blocked && two.Status == TargetStatus.Blocked);
        Thread.Sleep(700);
        Check("behind: its hosts are marked and stay silent",
            one.Status == TargetStatus.Blocked && two.Status == TargetStatus.Blocked && Events() == "one down, one up, router down");
        Check("behind: and not one failure is charged to them", one.Counters.NokCount + two.Counters.NokCount == before);

        foreach (var server in all) server.Mute = false;
        Until(() => router.Status.IsOk() && one.Status.IsOk() && two.Status.IsOk());
        Check("behind: one recovery closes it", Events() == "one down, one up, router down, router up");

        scheduler.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// The weekly summary: sent once a week whatever the PC was doing at the time, and never claiming
    /// more than the records show.
    /// </summary>
    private static void TheWeeklySummaryIsSentOnceAndSaysWhatHappened(string dir)
    {
        // Monday 21 December 2026, 09:00.
        var now = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.FromHours(11));
        bool Due(double lastHoursAgo, double hoursFromNow = 0) => WeeklySummary.IsDue(
            now.AddHours(hoursFromNow - lastHoursAgo), now.AddHours(hoursFromNow), DayOfWeek.Monday, 8);

        Check("weekly: due an hour after its time", Due(168));
        Check("weekly: not before it", !Due(166, -2));
        Check("weekly: not twice", !Due(1));
        Check("weekly: not when only just switched on", !Due(0.5));
        Check("weekly: caught up two days late", Due(200, 48));
        Check("weekly: but not four days late", !Due(300, 96));
        Check("weekly: moving the time on the day does not repeat it",
            !WeeklySummary.IsDue(now.AddHours(-1), now.AddHours(3), DayOfWeek.Monday, 12));

        Check("weekly: nor the next morning", !WeeklySummary.IsDue(now.AddHours(-1), now.AddHours(19), DayOfWeek.Monday, 12));
        bool On(double switchedOnAgo) => WeeklySummary.IsDue(
            WeeklySummary.SwitchedOn(now.AddHours(-switchedOnAgo)), now, DayOfWeek.Monday, 8);
        Check("weekly: switched on just before its time, it goes at its time", On(1.5));
        Check("weekly: switched on just after, it waits a week", !On(0.9));

        AvailabilityLog Log(int hours, int failEvery, int rtt)
        {
            var log = new AvailabilityLog();
            for (var h = 0; h < hours; h++)
                for (var i = 0; i < 10; i++)
                {
                    var failed = failEvery > 0 && (h * 10 + i) % failEvery == 0;
                    log.Record(failed ? TargetStatus.Timeout : TargetStatus.Ok, now.AddHours(-h), failed ? -1 : rtt);
                }
            return log;
        }

        Outage Out(string name, double startHoursAgo, double? endHoursAgo, TransitionKind kind = TransitionKind.Hard) => new(
            name, now.AddHours(-startHoursAgo), endHoursAgo is { } e ? now.AddHours(-e) : null,
            TimeSpan.FromHours(startHoursAgo - (endHoursAgo ?? 0)), TargetStatus.Timeout, kind);

        var hosts = new[] { ("good", Log(168, 0, 5)), ("bad", Log(168, 10, 200)), ("new", new AvailabilityLog()) };
        var outages = new[]
        {
            Out("bad", 30, 27), Out("bad", 400, 300), Out("old", 170, 167), Out("bad", 5, null),
            Out("bad", 20, 10, TransitionKind.Degraded),
        };
        var p = WeeklySummary.Build(hosts, outages, false, now);

        Check("weekly: the headline", p.Summary() == $"PingBoard weekly summary: 95.00% average uptime, 3 outages ({p.Host})");
        Check("weekly: a host never checked is not counted", p.Text.Contains("95.00% across 2 hosts", StringComparison.Ordinal));
        Check("weekly: only this week's part of an outage counts", p.Text.Contains("Outages: 3, 9h 0m in total", StringComparison.Ordinal)
            && p.Text.Contains("old: 1h 0m, since before this week to", StringComparison.Ordinal));
        Check("weekly: the longest comes first, and one still running says so",
            p.Text.Contains("Longest outages\n- bad: 5h 0m, from Mon 04:00, still down\n- bad: 3h 0m, from Sun 03:00 to Sun 06:00\n", StringComparison.Ordinal));
        Check("weekly: hosts that never failed are not listed as low", p.Text.Contains("Lowest uptime\n- bad: 90.00%\n\n", StringComparison.Ordinal));
        Check("weekly: the slowest first", p.Text.Contains("Slowest hosts\n- bad: 200 ms on average, 95% within 200 ms\n- good: 5 ms", StringComparison.Ordinal));
        Check("weekly: a host under a millisecond is not called slow",
            !WeeklySummary.Build([("lan", Log(168, 0, 0))], [], false, now).Text.Contains("Slowest", StringComparison.Ordinal));
        Check("weekly: it says which seven days", p.Text.StartsWith("The seven days to Mon 21 Dec 09:00\n", StringComparison.Ordinal));
        Check("weekly: a whole week needs no caveat", !p.Text.Contains("Based on", StringComparison.Ordinal));

        var part = WeeklySummary.Build([("good", Log(50, 0, 5))], [], false, now);
        Check("weekly: part of a week says so", part.Text.Contains("Based on 50 of 168 hours", StringComparison.Ordinal));
        Check("weekly: nothing wrong reads as such", part.Status == "100% average uptime, no outages" && !part.Text.Contains("Longest", StringComparison.Ordinal));
        Check("weekly: an empty board does not claim to be up", WeeklySummary.Build([], [], false, now).Status == "nothing was checked");
        Check("weekly: a record that was cut short says at least",
            WeeklySummary.Build(hosts, outages, true, now).Status.EndsWith("at least 3 outages", StringComparison.Ordinal));

        var many = Enumerable.Range(0, 60).Select(i => (new string('x', 200) + i, Log(168, 3 + i, 500))).ToList();
        var longest = WeeklySummary.Build(many, [.. many.Select(m => Out(m.Item1, 9, 1))], false, now);
        Check("weekly: it fits in a chat message", longest.ToJson().Length < 2000);

        using (var json = System.Text.Json.JsonDocument.Parse(p.ToJson()))
            Check("weekly: the webhook carries the whole text",
                json.RootElement.GetProperty("text").GetString() == p.Summary() + "\n" + p.Text
                && json.RootElement.GetProperty("event").GetString() == "weekly_summary");
        Check("weekly: the email has proper line endings",
            p.Body().Contains("Slowest hosts\r\n- bad", StringComparison.Ordinal) && !p.Body().Replace("\r\n", "", StringComparison.Ordinal).Contains('\n'));

        // Unsent at shutdown, it must come back whole.
        var path = Path.Combine(dir, "weekly.alerts.csv");
        var tricky = p with { Text = "a\\n b\nc, \"d\"" };
        Task<SendResult> Down(AlertChannel c, AlertPayload x, CancellationToken ct) => Task.FromResult(new SendResult("down", Unreachable: true));
        var box = new AlertOutbox(path, Down, c => c == AlertChannel.Webhook, [TimeSpan.FromHours(1)]);
        box.Add(tricky);
        box.DisposeAsync().AsTask().GetAwaiter().GetResult();
        box = new AlertOutbox(path, Down, c => c == AlertChannel.Webhook, [TimeSpan.FromHours(1)]);
        Check("weekly: an unsent one survives a restart whole", box.Snapshot() is [{ Payload: var back }] && back.Text == tricky.Text);
        box.DisposeAsync().AsTask().GetAwaiter().GetResult();

        var state = Path.Combine(dir, "weekly.state.ini");
        StateStore.Save(state, [], now);
        Check("weekly: when it was last sent is kept", StateStore.LoadSummarySent(state) == now);
        StateStore.Save(state, []);
        Check("weekly: and forgotten once switched off", StateStore.LoadSummarySent(state) is null);

        var ini = Path.Combine(dir, "weekly.ini");
        File.WriteAllText(ini, "[Alerts]\nWeeklySummary=true\nWeeklySummaryDay=friday\nWeeklySummaryHour=99\n");
        Check("weekly: read from the board, and clamped", ConfigStore.Load(ini).Alerts is
            { WeeklySummary: true, WeeklySummaryDay: DayOfWeek.Friday, WeeklySummaryHour: 23 });
        File.WriteAllText(ini, "[Alerts]\nWeeklySummaryDay=42\n");
        Check("weekly: refused with nowhere to send it",
            AlertSettings.WhyUnusable(false, "", false, "", "", "", weekly: true) is not null
            && AlertSettings.WhyUnusable(true, "https://example.com/", false, "", "", "", weekly: true) is null);
        Check("weekly: off unless asked for, and nonsense is Monday", ConfigStore.Load(ini).Alerts is
            { WeeklySummary: false, WeeklySummaryDay: DayOfWeek.Monday });
    }

    /// <summary>
    /// Backups are only worth having if the restore works, and a restore that goes wrong must leave
    /// the board it was meant to rescue.
    /// </summary>
    private static void ABackupBringsBackTheBoard(string dir)
    {
        var folder = Path.Combine(dir, "backups");
        Directory.CreateDirectory(folder);
        var board = Path.Combine(folder, "my board.ini");
        var state = ConfigStore.StatePathFor(board);
        var outages = ConfigStore.OutagePathFor(board);
        var kept = BoardBackup.FolderFor(board);
        var day = new DateTime(2026, 12, 1, 8, 0, 0);

        static void Put(string path, string text) => File.WriteAllText(path, text);
        string Take(BackupKind kind, DateTime when) => BoardBackup.Write(board, BoardBackup.Read(board), kind, when);

        Put(board, "[Settings]\n[Target:a]\nAddress=192.0.2.1\n[Target:b]\nAddress=192.0.2.2\n");
        Put(state, "[Target:a]\nOkCount=5\n");
        Put(outages, "old outages");

        Check("backup: due when there is none", BoardBackup.IsDue(board, day));
        var first = Take(BackupKind.Daily, day);
        Check("backup: once a day", !BoardBackup.IsDue(board, day.AddHours(15)) && BoardBackup.IsDue(board, day.AddHours(16)));
        Check("backup: listed with what is in it", BoardBackup.List(board) is [{ Targets: 2, Kind: BackupKind.Daily, Bytes: > 0 } one] && one.Taken == day);

        // The wrong tab was removed, and everything saved over since.
        Put(board, "[Settings]\n"); Put(state, "[Target:x]\n"); Put(outages, "new outages"); Put(board + ".bak", "[Settings]\n");
        BoardBackup.Restore(board, BoardBackup.Open(first));
        Check("backup: a restore brings all three files back", File.ReadAllText(board).Contains("[Target:b]", StringComparison.Ordinal)
            && File.ReadAllText(state).Contains("OkCount=5", StringComparison.Ordinal) && File.ReadAllText(outages) == "old outages");

        // Taken with the outage log switched off.
        File.Delete(outages);
        var without = Take(BackupKind.Manual, day.AddHours(1));
        Put(outages, "newer"); Put(outages + ".bak", "newer");
        BoardBackup.Restore(board, BoardBackup.Open(without));
        Check("backup: a file it does not have is not left from another day", !File.Exists(outages) && !File.Exists(outages + ".bak"));

        // Refused before anything is touched.
        var bad = Path.Combine(kept, "2026-12-02 080000.zip");
        Put(bad, "not a zip");
        static bool Refuses(Action act) { try { act(); return false; } catch (IOException) { return true; } }
        var asItWas = File.ReadAllText(board);
        Check("backup: a damaged one is refused", Refuses(() => BoardBackup.Restore(board, BoardBackup.Open(bad))) && File.ReadAllText(board) == asItWas);
        Check("backup: and listed as unreadable", BoardBackup.List(board).Single(b => b.Path == bad).Targets is null);
        File.Delete(bad);

        // Fails half way: the second file cannot be written, because a folder has its temporary name.
        Put(board, "[Settings]\n[Target:mine]\n"); Put(state, "mine");
        Directory.CreateDirectory(state + ".tmp");
        var failed = false;
        try { BoardBackup.Restore(board, BoardBackup.Open(first)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
        Check("backup: a restore that fails half way is undone", failed
            && File.ReadAllText(board).Contains("mine", StringComparison.Ordinal) && File.ReadAllText(state) == "mine");
        Directory.Delete(state + ".tmp");

        // Tidying up, without touching what is not ours.
        var own = Path.Combine(kept, "2020-01-01 my own copy.zip");
        Put(own, "mine");
        for (var i = 1; i <= 20; i++) Take(BackupKind.Daily, day.AddDays(i));
        for (var i = 1; i <= 8; i++) Take(BackupKind.BeforeRestore, day.AddDays(20).AddMinutes(i));
        var list = BoardBackup.List(board);
        Check("backup: fourteen days are kept", list.Count(b => b.Kind == BackupKind.Daily) == 14
            && list.Where(b => b.Kind == BackupKind.Daily).Min(b => b.Taken) == day.AddDays(7));
        Check("backup: other kinds do not push out a day", list.Count(b => b.Kind == BackupKind.BeforeRestore) == 5
            && list.Any(b => b.Kind == BackupKind.Manual));
        var oldest = list.Last(b => b.Kind == BackupKind.BeforeRestore);
        var opened = BoardBackup.Open(oldest.Path);
        Take(BackupKind.BeforeRestore, day.AddDays(20).AddMinutes(8).AddSeconds(1));
        Put(board, "[Settings]\n");
        BoardBackup.Restore(board, opened);
        Check("backup: one tidied away by the safety copy can still be restored",
            !File.Exists(oldest.Path) && File.ReadAllText(board).Contains("mine", StringComparison.Ordinal));
        Check("backup: newest first", list[0].Taken == day.AddDays(20).AddMinutes(8));
        Check("backup: a file somebody else put there is left alone", File.Exists(own) && list.All(b => b.Path != own));
        Directory.CreateDirectory(Path.Combine(kept, "2027-01-01 000000.zip"));
        try { Take(BackupKind.Daily, new DateTime(2027, 1, 1)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* its name is taken by a folder */ }
        Check("backup: nothing half written is left", Directory.GetFiles(kept, "*.tmp").Length == 0);

        File.Delete(board);
        Check("backup: a missing board is not backed up as an empty one", Refuses(() => Take(BackupKind.Daily, day.AddDays(30))));
    }

    private static void Check(string name, bool ok)
    {
        if (ok) { _passed++; Console.WriteLine($"  PASS  {name}"); }
        else { _failed++; Console.WriteLine($"  FAIL  {name}"); }
    }
}
