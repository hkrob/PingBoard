# PingBoard

[![CI](https://github.com/hkrob/PingBoard/actions/workflows/ci.yml/badge.svg)](https://github.com/hkrob/PingBoard/actions/workflows/ci.yml)

An always-on ping monitor for Windows 11. Watches a list of hosts, shows what is up and what is
down, and keeps enough history to tell you *how* something is failing rather than just that it is.

ICMP, TCP and HTTP(S) probes. Per-host history and latency graphs, jitter, rolling 24h/7d/30d
availability, and thirty days of hourly min/avg/max/~p95 round-trip times. A traceroute captured automatically at the moment something goes down, so the
evidence exists before you go looking. Hosts grouped into tabs that can be muted or disabled
independently, maintenance windows that suppress expected outages, and webhook or email alerts for
the ones that aren't. Lives in the tray and can start with Windows.

![The board](docs/screenshots/board-dark.png)

A live board: healthy hosts, one target past its latency threshold, and one that is not
answering. Every figure is real — this is eight public hosts probed for a few minutes, not a
mock-up.

Right-click a row for the commands that act on it — edit, duplicate, pause, the graph, a path
trace, copy, reset and remove:

![The right-click menu](docs/screenshots/board-menu.png)

Expanding a row opens its latency graph, and the failure trace if there is one. The graph can show
the live window or the last 24 hours, 7 days or 30 days:

![The latency graph over seven days](docs/screenshots/board-detail.png)

*This one is illustrative.* A demo board cannot build a week of history in a few minutes, so the
7-day graph, its outage history and the 30-day availability column here come from seeded history
files; the live columns are real.

There is also a terminal theme, for those who want one:

![The Matrix theme](docs/screenshots/board-matrix.png)

---

## Install

Download the installer from the
[latest release](https://github.com/hkrob/PingBoard/releases/latest).

It installs per user into `%LocalAppData%\Programs`, so there is no UAC prompt to install or to
update, and it carries its own runtime — there is no .NET to install first. From then on the app
checks GitHub for new versions on startup and can update itself in place.

The installer is unsigned, so SmartScreen will warn on first run: *More info* → *Run anyway*. That
is a property of the certificate, not of the packaging; no installer format avoids it.

The board you have open - its targets, tabs, history and settings - lives beside the `.ini` you
opened, which by default is `%AppData%\PingBoard`. It survives updates and uninstalls; Setup never
touches it. To move to a new machine, see [docs/MIGRATION.md](docs/MIGRATION.md).

---

## Build and run

Built on **WinUI 3** (Windows App SDK 2.3.1) and **.NET 10**, deployed unpackaged and
self-contained.

Requires the .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`). No Visual Studio needed.

```bash
dotnet run --project src/PingBoard.App
```

Release build you can copy anywhere:

```bash
dotnet publish src/PingBoard.App -c Release -r win-x64 -o dist
```

Point it at a specific board:

```bash
dist/PingBoard.App.exe --config C:\path\to\board.ini
```

`--config` also keys the single-instance guard, so two different boards can run side by side while
relaunching the same one just surfaces the window already open. `--minimized` starts in the tray
with no window, which is what the autostart entry uses.

### Building the installer

`dist/` runs as-is if you just copy it. For something to hand to someone else, there is an
[Inno Setup](https://jrsoftware.org/isinfo.php) script:

```bash
dotnet publish src/PingBoard.App -c Release -r win-x64 -o dist
"%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" installer\PingBoard.iss
```

The installer's optional "start when I sign in" checkbox writes the same `HKCU` value the in-app
toggle does — one setting, not two that can disagree. Re-running it over an existing install
detects the installed version and skips the questions already answered, rather than presenting a
routine update as a fresh install.

### The headless engine

All the networking lives in `PingBoard.Core`, which references no UI type at all. That is enforced
structurally — it is a separate project — so the part that has to be correct can be driven and
stress-tested without XAML in the way.

```bash
dotnet run --project src/PingBoard.Harness -- --selftest        # 720 assertions
dotnet run --project src/PingBoard.Harness -- board.ini --seconds 300
```

The harness prints the same columns as the UI, plus a forced-GC memory line every 60s.

---

## Configuration

A plain `.ini` you can hand-edit and copy between machines.

```ini
[Settings]
IntervalMs=2000
TimeoutMs=2000
RollingWindow=300          ; probes kept per target for Loss %, avg/min/max and History
FailuresBeforeDown=3       ; consecutive failures before alerting
MaxConcurrent=32
PreferIPv4=true
DnsCacheSeconds=300
LogEnabled=true
LogPath=pingboard-events.csv

[Target:gateway]
Address=192.0.2.1

[Target:homeassistant]
Address=192.0.2.12
Probe=tcp
Port=8123
IntervalMs=5000            ; any [Settings] key can be overridden per target

[Target:old-nas]
Address=nas.local
Enabled=false              ; paused
```

Every key, with its default and the range it is clamped to, is in the
[configuration reference](docs/CONFIGURATION.md).

Counters *and probe history* live in a sidecar (`board.state.ini`), so the file you edit stays free
of churning numbers. Deleting the sidecar resets all statistics; there is a menu item for the same
thing.

History is persisted as compact `status:rtt` pairs, so the sparkline and the latency graph come
back populated after a restart rather than spending the next five minutes filling in. Only status
and round-trip time are kept, because only those are read back — the timestamps are dropped
deliberately, since a monotonic tick from a process that has exited means nothing and both charts
plot by index anyway.

Each hour of the thirty-day availability record also carries that hour's round-trip times — reply
count, min, max, sum and a 32-bin histogram — under a separate `Latency` key, so the 24h/7d/30d
latency views and the Hourly export survive a restart too. A sidecar from before 1.12 simply has
no such key and loads with its availability intact.

`Probe=tcp` exists because plenty of hosts and most corporate firewalls drop ICMP silently, which
would otherwise read as a permanently dead target. A completed TCP handshake also proves more than
an echo reply does, and a *refused* connection is reported separately from a timeout — it means the
host is up and the port is closed.

### Well-known hosts

⚙ → **Add well-known hosts…** populates a board in one click. Each group lands in its own tab:

**Local network** — this machine's own gateway and resolvers, discovered rather than guessed. The
most useful group by far, because the first question during an outage is whether the fault is local
or everything past it. Windows' placeholder `fec0::/10` IPv6 resolvers are filtered out; importing
them would mean three permanently red rows on a healthy machine.

**Public DNS · Large websites · Social media · Cloud platforms · Developer services · Streaming and
gaming · Email providers.**

Resolvers are probed with ICMP — they answer it, and it is the lightest check. Websites are probed
over **HTTPS**, because a ping to a name like `google.com` lands on whichever anycast edge is
nearest: it proves the internet works and says nothing about the service, and many of them drop
ICMP outright.

The lists are deliberately short. A category with forty entries is not a starting point, it is a
chore to prune — and every target is real traffic on every interval, forever. Hosts already on the
board are skipped.

### Tabs

Targets can be grouped into tabs. Membership lives on the target; the section carries the tab's own
state, so renaming a tab does not mean editing every member.

```ini
[Tab:LAN]
Enabled=true
Order=0

[Tab:WAN]
Enabled=false              ; every target in this tab stops being probed
Order=1

[Target:gateway]
Address=192.0.2.1
Tab=LAN
```

**A tab is a view, not a scheduler.** Targets are probed regardless of which tab is on screen — the
tabs you are *not* watching are exactly where an outage goes unnoticed. `Enabled=false` is the
separate, explicit way to stop probing a group, and it reuses `Paused`, which is already excluded
from the rolling loss figures. Disabling a tab overnight therefore does not corrupt its statistics
the way counting the silence would.

Each tab shows a live tally (`WAN · 2 down`) so a problem cannot hide behind an unselected tab, and
the strip is hidden entirely while there is only one group. A board that never used tabs
round-trips unchanged.

Right-click a tab to **mute** or **disable** it, and note that these are different things. Muting
(`Muted=true`) silences that group's alerts while it carries on being probed — for hosts you want on
the board but not in your face. Disabling stops the probes and loses the record of what those hosts
did. A muted tab carries a permanent mark, because a silenced group you have forgotten about is
worse than one that never alerted: you are still trusting it. Unmuting a host that is still down
alerts then, exactly as leaving a maintenance window does.

Muting a tab suppresses webhook and email too, unlike the global mute button which is deliberately
desktop-only. Muting a tab is a statement about those hosts; muting the app is a statement about
this machine, and something meant to reach you elsewhere should survive the latter.

The same right-click menu can **rename** or **delete** a tab. Renaming repoints every member target
and renames the section in place, keeping its position in the strip. Deleting moves its targets to
`General` rather than taking them with it — a tab is a grouping, and losing the grouping must never
be a surprise way to stop monitoring something. `General` itself refuses both: it is where an
ungrouped target lands by definition, so renaming or deleting it would not make it go away, only
leave an empty one to reappear the next time something needs the default.

**Column choices (⚙ → Columns) are per tab.** A tab of ICMP hosts has no use for `Cert days`; a tab
of public HTTPS sites wants it in view. The first time you hide or show a column on a given tab it
starts keeping its own set, independent of every other tab; until then it shares the one set every
board already had. Column *order*, zoom and auto-fit stay a single setting across the whole board —
those are about screen space, not about what a particular group of hosts needs shown.

### Sites

A physical location — `Riverside`, `Hillcrest` — kept deliberately separate from a tab. A tab is a
functional grouping chosen for the board; a site is a place. A tab can span several sites and a site
can span several tabs, so the two are orthogonal rather than one being a kind of the other.

```ini
[Site:Riverside]
Abbreviation=Riv

[Target:core-switch]
Address=192.0.2.1
Site=Riverside
```

Set from the target dialog: pick an existing site from the dropdown and its abbreviation fills in
from the registry; type a new one and it starts blank. The abbreviation lives once per site, not
once per target — editing it on any one target at a site updates every other target there
immediately, on disk and on the board, rather than drifting into `Riv` on one and `Riverside` on
another depending on who typed what.

Two columns carry it, `Site` and `Site Abbreviation`, hidden by default like the certificate
columns. Both read `—` for a target with no site — never blank-as-in-empty-string, and never `no`:
a target without one is not a target whose site is known to be nothing, and answering a question
that was never asked is how a column ends up read as more certain than it is.

Unlike a tab, a target with no site is a normal, common state rather than falling back to a default
group — most targets are not tied to a physical location worth naming, and there is nothing for
them to fall back to.

### Tags and saved views

Tags are free-form labels on a target — as many as you like, comma-separated in the target
dialog's **Tags (optional)** box, which suggests tags already in use. A `Tags` column (hidden by
default) shows them on the board.

```ini
[Target:core-switch]
Address=192.0.2.1
Tab=LAN
Site=Main office
Tags=core, switching
```

A target still belongs to exactly **one** tab, and that is what governs probing, muting and
disabling. Tags and sites add what a tab cannot: a view *across* tabs. Right-click a tab and choose
**Filter by tags…** or **Filter by site…**, and that tab stops being a plain membership group and
becomes a **saved view** over the whole board — it shows every target carrying at least one of the
chosen tags (or at one of the chosen sites), wherever that target's own `Tab=` points. Set both
filters and a target must match both. **Clear filter** returns the tab to its own members.

```ini
[Tab:Core]
SelectedTags=core
SelectedSites=Main office
```

A filter changes what the tab *displays*, nothing else. A tag that no tab is watching for costs
nothing and needs no cleanup.

### HTTP probes

`Probe=http` and `Probe=https` go one layer further and judge the status code:

```ini
[Target:intranet]
Address=intranet.example.com
Probe=https
Path=/health
ExpectStatus=200          ; optional; blank accepts any 2xx or 3xx
```

This is the difference between *the socket opens* and *the service works*. A TCP connect to 443
succeeds against a wedged application server that returns 500 to every request, and the board would
show it green indefinitely — which is precisely the failure a monitor exists to catch. A bad status
reports as `HTTP ERR`, kept distinct from a timeout because everything below the application layer
worked and calling it a network fault sends you to look in the wrong place.

Ports default to 80 and 443 by scheme. **Redirects are not followed** — a 301 is a real answer
about *this* URL, and chasing it would silently measure a different endpoint than the one
configured. The configured hostname is used for the request even though the address is resolved
separately, because connecting by IP alone sends no SNI and the wrong `Host` header, and a virtual
host would answer for the wrong site.

**Probes ask with `HEAD`, so no page is downloaded.** Earlier versions sent a `GET` and ignored the
body, which does not make it free: .NET drains an unread body to reuse the connection, and a board of
thirty well-known sites at the default interval was measured pulling about 4 MB/s around the clock.
Because some servers refuse `HEAD` while serving `GET` normally, a failing `HEAD` is always confirmed
with a `GET` before anything is reported — such a server can never cause a false alarm — and that
target then sticks to `GET`, asking for a compressed body and reading at most 64 KB of it.

### Maintenance windows

Scheduled quiet hours, per target:

```ini
[Target:nas]
Address=192.0.2.5
Maintenance=Sat 22:00-02:00, Sun 03:00-05:00
```

Days are optional (`02:00-04:00` means every day), ranges work (`Mon-Fri`), and a window whose end
precedes its start runs through midnight.

**Probing carries on; only the alert is held back.** A maintenance window says "I already know
about this", not "stop watching" — the board still shows the outage and the history still records
it, so afterwards you can see whether the host came back when it was supposed to.

The part that matters: a host **still down when the window closes alerts then**. If the window
simply swallowed the transition, a host that died during maintenance and never returned would be
marked as already-announced and you would never be told. Quiet while you expected the outage; loud
the moment you did not.

The reverse holds too: a host that was **already announced down before the window opened** still
sends its recovery if it comes back during the window. Quiet holds back new news, not the end of
news you have already been given, so the outage log never keeps an outage open that is actually
over. The same rule carries outages across a restart: one still open when PingBoard closed is
closed by the first good reply after it starts again, and is not announced a second time.

### Hosts behind a router

When a router fails, everything behind it stops answering too. Tell PingBoard what sits behind what
and you get **one alert, for the router**, instead of one for every host.

Set it with **Behind** in the target dialog, or select any number of rows, right-click and choose
**Set what … are behind…**. Chains work (a host behind a switch behind a router), and a choice that
would make a loop is not offered. In the file it is `Behind=core-router` under the target.

While the router is down, a host behind it that does not answer reads **BEHIND** and the router's name. It sends no alert,
opens no outage, and the time does not count against its availability. A host that still answers
stays OK. When the router comes back, everything behind it is checked at once.

- **A host that fails while its router answers is reported as usual.** If the router has not been
  checked since the host stopped answering, it is checked first, so an alert can come a moment later.
  Failed checks wait for that answer too, and are counted only if they were the host's own.
- **A refused connection or an HTTP error is always the host's own.** It was reached, so its router is
  not to blame. Nor does a router that refuses its own check hold anything back.
- **A paused router excuses nobody**, though one further up still can. A router in a maintenance
  window or on a muted tab sends no alert, and neither do the hosts behind it while it is down.

### Availability

`24h %`, `7d %` and `30d %` columns, from hourly buckets kept for thirty days. The rolling window
is the last few hundred probes — right for "is something wrong now", useless for "was this link
reliable this week" — and lifetime `Uptime` is the opposite failure, dragged down forever by one
outage three days ago. These fill the gap.

A period with no data reads `—` rather than 100%. A target added this morning genuinely has no
thirty-day figure, and showing a perfect one would be a lie of exactly the kind that ends up in
reports. Paused, suspended and maintenance samples are excluded, so a laptop that sleeps nightly
does not accumulate fake downtime.

### The outage log

⚙ → **Outage log…**: every drop, when it started, how long it lasted and what caused it, newest
first, surviving restarts.

This is the question the availability columns provoke and could not answer. `99.2%` over seven days
invites exactly one follow-up — *which outages made up the 0.8%* — and until now nothing could say.
Transitions were recorded in two places, both of which lost them: a CSV nobody opens, and an
in-memory journal that surfaced once as a line of banner text and was discarded at the next launch.

Stored beside the board's config — `config.ini` → `config.outages.csv`, where the counters and
history sidecars already live, so two boards running side by side keep separate records. Appended a
line at a time so a power cut costs the last transition rather than the file, and compacted when it
outgrows the journal. A down and the recovery that closed it are stored as two rows and read as one
event, because an outage that has not ended yet cannot be stored as a pair.

**An outage still in progress is never discarded.** The journal is a fixed ring like every other
buffer here, and a 96-minute soak showed why that is not sufficient on its own: one flapping target
produced 1,900 transitions, swept the ring clean, and took with it the "went down" of a host that
was *still down*. The log ended up showing nothing but the flapper — having dropped the one outage
nobody had fixed yet, which is exactly when you would open it. Open outages are now held outside the
ring, in memory and in the file, until the recovery that closes them arrives. Closed outages still
age out normally: they are history, and history is what a bounded buffer is allowed to forget.

Kept separate from the events CSV on purpose. That one is written for a person — it rotates, it
prints `UNREACHABLE` rather than an enum, and its path is configurable so it can live on a share and
be opened in a spreadsheet next year. Parsing it back would make a human-facing format load-bearing
for program behaviour, which is the reliable way to guarantee that improving the wording breaks the
feature.

### Degraded

Status used to be binary: up or down. A link sitting at 900 ms with 30% loss was **green** — and
real networks degrade well before they fail, which is the part worth catching early.

Set `DegradedLatencyMs` or `DegradedLossPercent` and a target that is still replying, but past
either, reads `DEGRADED` instead of `OK`. It is an *up* state everywhere it matters: counters,
availability figures and recovery from a real outage all behave exactly as before. Only the display
and the log differ.

Assessed over the last 20 probes rather than the full rolling window, which is ten minutes and far
too slow for something you watch, and never on fewer than five samples — one slow reply after a
restart is not evidence.

**Both default to off, and should.** Any global default is a guess about someone else's network:
60 ms is a broken LAN and an excellent path to Frankfurt, and plenty of routers deprioritise ICMP
while forwarding traffic perfectly. Set them per target, where the number means something:

```ini
[Target:office-wan]
Address=203.0.113.9
DegradedLatencyMs=120
DegradedLossPercent=2
```

Notifications for it are opt-in, and off by default — a slow link is something to notice, not to
be woken for. See [Choosing notifications](#choosing-notifications).

### Certificate expiry

HTTPS targets have their TLS certificate read every few hours, on its own connection rather than on
every probe: a certificate changes a handful of times a year, and re-reading it every two seconds to
watch a date not move is pure cost. Crossing `CertWarnDays` raises one alert — on the desktop, by
webhook/email, both or neither, as chosen under [Choosing notifications](#choosing-notifications);
it is off by default.

Two columns carry it, alongside the target's tooltip and the board export:

| Column | Shows |
|---|---|
| `Expiring` | `yes` inside the warning window or already past it, `no` otherwise |
| `Cert days` | whole days until expiry, negative once past |

Both read `—` for a target with no certificate — an ICMP host, or one whose read failed. A target
without a certificate is not a target whose certificate is fine, and printing `no` there would read
as a clean bill of health for something that was never checked.

They are hidden on a fresh install, since they say nothing for a board of pings, and appear
automatically on an existing board — the saved column state names what was hidden when it was
written, and cannot mention a column that did not exist yet. ⚙ → **Columns** toggles them either
way.

The read deliberately records the trust verdict rather than acting on it, which is what lets it
report an expired or self-signed certificate at all — validating normally would abort the handshake
and yield "TLS failed", telling you the one thing you already suspected and none of the detail you
need.

### Export

⚙ → **Export…**, in four shapes, because they answer different questions and merging them would
give a spreadsheet that cannot usefully be sorted by anything:

| | |
|---|---|
| **Board** | one row per target — status, latency, jitter, loss, 24h/7d/30d availability, certificate |
| **Outages** | one row per outage, with start, end and duration |
| **History** | one row per retained probe sample |
| **Hourly** | one row per target per hour for thirty days — probes, loss, min/avg/max/~p95 round-trip time |

The point is usually not analysis, it is evidence: an ISP or a supplier disputing that anything was
ever wrong, answered with a file listing every drop and its duration rather than a screenshot of a
board showing the present moment.

### Alerting

A tray balloon only reaches you while you are sitting in front of the machine — which is exactly
when you would have noticed the board turn red anyway. An optional `[Alerts]` section sends
transitions somewhere that reaches you when you are not.

```ini
[Alerts]
WebhookEnabled=true
WebhookUrl=https://hooks.example.com/abc      ; POSTs JSON; ntfy, Home Assistant, Discord, Slack
MinIntervalSeconds=60                          ; suppress repeat alerts per target; 0 disables
NotifyEvents=Down,Recovered,Certificate        ; which events are sent; see below

EmailEnabled=false
SmtpHost=smtp.example.com
SmtpPort=587
SmtpUser=me@example.com
SmtpPassword=                                  ; DPAPI-encrypted on the next save
EmailFrom=me@example.com
EmailTo=me@example.com
```

Delivery happens on a background worker behind a bounded queue that drops oldest. That is the
whole point: an unreachable SMTP server blocks for its full TCP timeout, and sending inline from
the probe path would mean an outage on the *alerting* side degrading the thing raising the alerts.

`SmtpPassword` and `WebhookAuthorization` are encrypted with DPAPI under the current Windows user,
so a config that ends up in a sync folder, a backup or a repo carries no usable credential. The
flip side is deliberate: copy the file to another machine and the secret must be re-entered there.
A password typed in as plaintext by hand still works, and is encrypted the next time the board
saves.

**An alert that cannot be delivered is tried again.** The commonest thing to be told about is the
internet link going down, and that is exactly when a webhook or mail server cannot be reached. A
failed alert is retried after 30 seconds, then less often, up to every 15 minutes, for 24 hours, and
again as soon as the network returns or the machine wakes. Webhook and email are retried separately,
so the one that worked does not repeat itself. Unsent alerts survive a restart, and one that
arrives late says when it happened. If the host recovers first, you get one message ("recovered
after 12m") instead of two. An alert the server refuses outright (a `4xx` answer, an unknown
mailbox) is not repeated.

⚙ → **Alert history…** lists every webhook and email alert: sent, waiting for another try, or not
sent and why. **Try again now** retries at once, including alerts refused in the last day, for
when you have just corrected a password. The last 500 are kept, in `config.alerts.csv` beside the
board.

A sink that fails is also reported in the status bar. An alerting path that breaks quietly is the
worst state this app can be in — the board looks healthy and you believe you will be told when it
is not.

### Backups

Once a day PingBoard copies the board, its statistics and its outage log into one zip file, in a
folder beside the board (`config.backups`), and keeps the 14 newest. ⋯ → **Backups…**
lists them; pick one and press **Restore** to go back to it. **Back up now** makes an extra one,
which is worth doing before a big change.

The board as it is gets backed up before every restore, so a restore can be undone the same way. An
outage still running in the backup is ended at the time the backup was made, and a host that is down
while you restore is announced again if it stays down, but not if it comes back meanwhile. Passwords stay encrypted
for your Windows account, as they are in the board. The alert history is not included, because it
holds alerts still waiting to be sent, and neither is the events CSV.

The folder is on the same disk as the board. For protection against losing the disk, include it in
whatever backs up your PC.

### Weekly summary

⚙ → **Settings…** → *Send alerts to a webhook or by email* → **Send a weekly summary** sends one
message a week with the average uptime, the hosts with the lowest, the longest outages and the
slowest hosts. Choose the day and hour (Monday 08:00 to begin with), and press **Send one now** to
see what it looks like. It is off until you switch it on, and goes to the same webhook and email as
the alerts, with the same retries and a line in the alert history.

If the PC was off or asleep at that time, it is sent when PingBoard next runs, up to three days
late. When part of the week was not watched, the message says how much was. Outages come from the
outage log; with that switched off, or after a very eventful week, it says "at least". Uptime counts
every missed check and an outage only begins after several in a row, so the two need not add up.

---

## What the columns mean

**Status · IP · Hostname · Last OK · Last NOK · OK/NOK** are shown by default, along with **RTT**,
**Loss %** and **History**. Right-click the Columns button for avg/min/max, consecutive failures,
uptime and probe type.

**Jitter** is mean absolute successive difference across consecutive replies — a better feel for
link quality than standard deviation, and the number that moves first when a connection starts to
degrade while loss is still zero.

**Loss %** is the one worth reading day to day. It is a rolling window over the last N probes; the
lifetime OK/NOK count is dragged down forever by an outage three days ago and stops describing the
present.

**History** is a sparkline of recent probes — bar height is RTT, failures are full-height blocks.
It is what turns a number into a diagnosis: "Loss 4%" tells you something is wrong, but four evenly
spaced drops means periodic, and one solid block means a single outage. Different problems.

Status is never conveyed by colour alone — every row carries a glyph, a text label and a colour.
Hovering shows the raw `IPStatus`, which distinguishes "nothing answered" from "a router actively
said it could not deliver".

Closing the window hides to the tray; **Exit** is on the tray menu. Notifications fire only on
transitions (down / recovered with duration), never on individual failed probes, and each one
replaces the last rather than stacking up a transcript of how you got here.

### Choosing notifications

**Settings → Notifications** has a switch for each event, in two columns: **Desktop** (the popup on
this PC) and **Webhook / email** (the `[Alerts]` sinks, once one is set up).

| Event | Raised when | Default |
|---|---|---|
| Host down | a target fails `FailuresBeforeDown` probes in a row | on |
| Host recovered | a down target answers again | on |
| Degraded | a target crosses its latency or loss threshold while still replying | off |
| Back to normal | a degraded target is within its thresholds again | off |
| Certificate expiring | an HTTPS target's certificate is within `CertWarnDays` of expiry | off |

The two columns are independent on purpose: a certificate warning by email and never as a popup is a
reasonable choice, and so is the reverse. In the file they are `NotifyEvents` under `[Settings]`
(desktop) and under `[Alerts]`, for example `NotifyEvents=Down,Recovered,Certificate`, or `None`.
A board saved by an earlier version keeps the choices its old switches made.

**Start with Windows** is in the ⚙ menu — a per-user `HKCU\...\Run` entry, so no elevation and no
scheduled task. It launches with `--minimized`, straight to the tray. A monitor you have to
remember to start is a monitor that is not running on the morning something breaks.

The **Theme** submenu carries Follow Windows / Light / Dark, plus **Matrix** — green phosphor on a
black plate, monospaced throughout. Failure states stay chromatically distinct there rather than
collapsing into shades of green, because a board you cannot read at a glance has lost the one
thing it is for.

**While you were away.** Restore the window after it has been in the tray or minimised for a couple
of minutes and, *if anything transitioned*, the banner says what: which targets dropped, for how
long, and which are still down. Nothing is shown when nothing happened — silence already means all
was well, and a message confirming it would spend attention and return none.

This exists for the case nothing else catches: a target that dropped for four minutes while the
window was in the tray and then recovered leaves no trace anyone will ever see. The notification
came and went, the CSV goes unread, and the board only ever shows the present. An intermittent
fault is the hard kind to catch, and it is the one this reports.

Losing focus does not count as being away — alt-tabbing for ten seconds is not absence, and
treating it as such would fire the summary until you learned to ignore it.

**Mute** silences desktop notifications for an hour, twelve hours, or until switched back on. It
does *not* touch webhook or email alerting: those exist to reach you when you are away from this
machine, and silencing them because someone quietened a popup would invert the intent. The mute
survives a restart — an indefinite one that quietly lifted itself would be the worst kind of bug —
and shows in the status bar throughout, because a monitor you forgot you silenced is more dangerous
than one that never alerted.

**Zoom** is Ctrl+scroll, or Ctrl+`+` / Ctrl+`-` / Ctrl+`0`. It scales the column widths, row height
and font sizes that layout already reads rather than applying a render transform — WinUI has no
`LayoutTransform`, and scaling pixels would blur the text and drift the header out of alignment with
the rows.

**Columns fit their content** by default, remeasured every couple of seconds and only moved when a
width changes by more than a few pixels. Both guards matter: latency and "Last OK" change several
times a second, and a column that resizes on every tick moves under the cursor and makes the board
unusable. Text is measured rather than estimated per character — the board runs in three faces and
scales with zoom, so an estimate would be wrong by a different amount in each. **Arrange columns…**
in the same menu reorders them; the order is data, so a cell's position and the width of the slot it
sits in both follow one list rather than being written into the markup twice. Toggle it, or fit
once, from the ⚙ menu.

**About** (the ⓘ button) carries the version and a link to the project, and checks GitHub for a
newer release. It also checks quietly at startup, at most once a day, and says nothing unless there
is something to say — a tool that interrupts you at launch to report it is already up to date has
spent your attention on nothing. Turn it off in the ⚙ menu.

An update is **offered, never installed**. Silently replacing the binary of something you are
relying on to watch your network is not a decision this code gets to make: it tells you, and you
choose. The download URL is restricted to GitHub over HTTPS, because it arrives in a network
response and a downloader that will run whatever it is handed is a remote code execution
primitive.

**Filtering** is a text box over name, IP and hostname plus a status filter. Filtered-out targets
keep being probed and keep alerting; the status bar always says how many of the total you are
seeing, because counts that silently describe a subset are how someone concludes all is well while
looking at three of forty hosts.

### Failure traces

When a target crosses the down threshold, PingBoard traces the path and stores where it broke.
Expanding a row shows the latency graph and, beneath it, the hops:

```
path breaks after hop 2 (38.34.167.2), 7 probed
 1  10.4.0.1  49 ms
 2  38.34.167.2  49 ms
 3  *
```

That is the difference between knowing something broke and knowing whose problem it is — and it has
to be captured at the moment of failure, because by the time anyone reaches the machine the path has
usually healed. Right-click a row to trace on demand. Traces also append to a sibling
`<log>.traces.txt`; a dozen hop lines crammed into one CSV cell would ruin the thing the CSV is good
at. `TraceOnFailure`, `TraceMaxHops` and `TraceHopTimeoutMs` are in `[Settings]`.

Two guards worth knowing: only down transitions trace, so a permanently dead host costs one trace
rather than one per second; and at most two run at once, skipped rather than queued, because when an
uplink drops every target crosses the threshold within seconds of the others and forty simultaneous
traces would flood a network already in trouble.

### The right-click menu

Right-click any row for **Edit…** (F2), **Duplicate…**, **Pause**/**Resume**, **Show**/**Hide
latency graph**, **Trace path now**, **Copy** (address, IP or hostname), **Reset statistics** and
**Remove…** (Del). It follows Explorer's rule: right-click a row that is part of the selection and
pause, graph, copy, reset and remove act on the whole selection (the labels say how many);
right-click any other row and they act on that row alone, so a right-click on one host can never
remove others that happened to be highlighted. Edit and Duplicate always act on the row clicked.
Duplicate opens the target dialog pre-filled, named `<name> (copy)` — numbered if that is taken.
Reset statistics asks first, because it also clears thirty days of availability and latency.

### Sorting and filtering by status

Sorted by **Status**, the board puts failures first, then degraded hosts, then those not being
watched or are behind a dead router, then healthy ones, and keeps itself in that order as hosts fail and recover (it waits
while the mouse is moving over the board). The
**Problems** filter shows failing and degraded hosts, and those behind a dead router.

### The latency graph

Expanding a row also plots the rolling window: one bar per probe scaled to that target's own peak,
failures as full-height blocks, with min/avg/max gridlines. The sparkline tells you the *shape* of a
problem in 44 bars; the graph tells you *how much*, against what baseline. A link that normally sits
at 8 ms and is now at 40 ms is not down and loses no packets — every other column reads healthy, and
only a plot scaled to its own history shows it.

A selector above the graph switches it from **Live** to **24 hours**, **7 days** or **30 days**,
drawn from the hourly record: one bar per hour (per four hours at 30 days), the solid part the
average, a lighter extension up to the ~95th percentile and a tick at the maximum. A red strip
marks an hour that lost probes; an hour with no reply at all is a full-height failure bar, and an
hour with no probes — the machine was off — is left empty. The scale is the period's highest p95,
not its highest maximum, so one 2-second spike cannot flatten a month of 10 ms bars; the caption
gives the period's own average, p95, maximum and loss. The choice is per row and resets to Live
on restart.

The p95 is approximate: it is read from a fixed histogram whose bins are roughly 25–35% apart
above 10 ms, and reported as the upper edge of the bin it falls in, so it errs high by up to one
step and never exceeds the observed maximum. Hours are local wall-clock hours, so the hour
repeated when the clocks go back is merged into one bucket, as it already is for availability.

### Outage history per host

Under the graph, an expanded row lists that host's own outages and degraded periods, newest first:

```
Outage history · latest 10 of 13   Open the outage log
Thu 10 Dec 04:45:45 – 04:46:25 · 40s · UNREACHABLE
Wed 9 Dec 18:15:45 – 21:37:45 · 3h 22m · TIMEOUT
Wed 9 Dec 03:45:45 – 04:45:45 · 1h 0m · DEGRADED
```

It shows the latest ten. When there are more, **Open the outage log** has the rest, for every
host. An outage still running ends in `now` and its duration reads "so far". In the 24-hour,
7-day and 30-day views, the graph shades the same periods: red for an outage and blue for a
degraded period, with the times on hover. A band is never narrower than two pixels, so a
40-second outage still shows on a 30-day view. The Live view needs no shading, because its bars
already show every failed probe.

It reads the outage log, so it holds what the outage log holds. That log keeps the last
500 transitions across the whole board, and it is kept across restarts only when
`OutageLogEnabled` is on, which is the default. A host on a quiet board keeps months of history;
a host beside one that flaps keeps less. History is filed under the host's name, and
renaming a host in the app takes its history with it.

---

## Design notes

The decisions that matter, and why.

**Sleep, resume and NIC loss never count as failures.** The single most important guard here.
`SystemWatcher` watches `PowerModeChanged` and `NetworkAvailabilityChanged`; while suspended every
target reads `Suspended`, counters freeze and no notification fires. Without it, closing a laptop
lid for an hour manufactures thousands of failures, wrecks the rolling loss figures and produces an
alert storm on wake — and a monitor that cries wolf after every sleep gets ignored.

**Fixed-size ring buffers, never a growing list.** A `List<ProbeResult>` appended at 1 Hz across 40
targets grows ~100 MB/day. Measured over 7 minutes at ~48 probes/sec (≈20,000 probes) the managed
heap stayed flat at 0.6 MB and handle count was unchanged.

**One scheduler, staggered — not N timers.** A single `PeriodicTimer` drives everything, each
target phase-offset across its interval. Probes that are still outstanding are skipped rather than
stacked, so a dead host with a long timeout cannot accumulate work; a `SemaphoreSlim` caps total
concurrency.

**Monotonic clock for durations, wall clock only for display.** Mixing them means an NTP correction
or a DST rollover silently corrupts every elapsed time on screen.

**DNS is a separate failure mode.** Names resolve once and cache with a TTL, re-resolving on expiry
or after repeated failures so a DHCP change is still picked up. A name that stops resolving shows
`DNS FAIL`, not `TIMEOUT` — a different problem at a different layer.

**Probe rate is decoupled from render rate.** Probes complete on threadpool threads and mutate the
engine; a single 4 Hz timer pulls immutable snapshots to the UI. Marshalling every result to the
dispatcher would mean 40+ hops/sec to redraw text nobody can read that fast.

**Atomic config writes.** Content goes to a temp file, is flushed to disk, then renamed over the
destination with `File.Move(overwrite: true)` — `MoveFileEx`, a true atomic rename. `File.Replace`
was tried first and rejected: it moves the destination to the backup and *then* renames the temp
in, so a kill between those steps leaves no config at all. A torture test that hard-killed a writer
mid-save hit exactly that window. Loading also recovers from `.bak` and clears orphaned `.tmp`.

### WinUI 3 rough edges worth knowing

Three cost real time and are easy to hit again:

1. **A `Window` is not a `FrameworkElement`.** `x:Bind` with a converter inside a `DataTemplate`
   cannot compile when the XAML root is a Window. The board therefore lives in `BoardView`, a
   `UserControl`, and `MainWindow` is an empty shell.

2. **`dotnet publish` drops the app's `resources.pri`.** Compiled XAML lives there, so the
   published app dies at `InitializeComponent` while the identical build in `bin\` runs perfectly.
   `PingBoard.App.csproj` has an explicit copy target with an `Error` guard so this fails loudly at
   build time rather than silently at startup.

3. **A custom `Panel` must not touch layout state from inside layout.** Adding children, calling
   `Measure`, or setting `TextBlock.Text` from `ArrangeOverride` invalidates layout from within
   layout. WinUI responds with `LayoutCycleException` and *abandons the pass*, which freezes the
   entire window and kills hit-testing — while the process still reports `Responding = true` and
   sits at idle CPU. There is no spinning to give it away, and if `UnhandledException` marks it
   handled the app limps on looking merely broken. `LatencyGraph` therefore creates its shapes and
   computes all its text in a property-changed callback, and `ArrangeOverride` only assigns brushes
   and calls `Arrange`. Cost: two wrong diagnoses before reading the crash log properly.

4. **Toast registration fails under self-contained deployment.**
   `AppNotificationManager.Register()` needs `Microsoft.WindowsAppRuntime.Insights.Resource.dll`,
   which ships with the installed framework runtime and is not in the self-contained payload or any
   NuGet package. Rather than give up portability, notifications fall back to a tray balloon —
   which Windows 10/11 renders as an ordinary toast in the notification centre anyway.

There is also no `DataGrid` in WinUI 3 (the Community Toolkit dropped it at v8.0), so the board is
a virtualized `ListView` with a hand-built header. `ColumnLayout` is a single shared object both
the header and the row template bind to, which makes header/row misalignment structurally
impossible. Hidden columns collapse to zero width *and* `Visibility.Collapsed` — zero width alone
is not enough, because a `TextBlock` arranged into it still paints and bleeds over its neighbour.

Similarly there is no tray support, so `TrayIcon` builds on `Shell_NotifyIcon` directly rather than
taking `H.NotifyIcon.WinUI`, whose latest stable release predates the Windows App SDK 2.0 breaking
changes.

---

## Layout

```
src/PingBoard.Core/      engine — no UI references, ever
src/PingBoard.App/       WinUI 3 front end
src/PingBoard.Harness/   headless driver and the self-test suite
installer/               Inno Setup script
tools/                   window capture and screenshot regeneration
docs/                    reference documentation, the demo board and screenshots
```

### Documentation

| | |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | How it is put together: the source map, data flow, threading, and the invariants not to break |
| [docs/CONFIGURATION.md](docs/CONFIGURATION.md) | Every config key, its default and its range |
| [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) | Build, test, release, and how to check UI changes |
| [docs/MIGRATION.md](docs/MIGRATION.md) | Moving a board or the source to another machine |
| [docs/STATUS.md](docs/STATUS.md) | What is verified, what is not, known limits, and decisions already made |
| [CLAUDE.md](CLAUDE.md) | The entry point for coding agents and new contributors |

## Not included

SNMP, a service mode, and multi-machine sync. Each is a reasonable next step; none belonged in the
first build. Traceroute, latency graphing and webhook/email alerting were on this list and have
since landed.

## Licence

MIT — see [LICENSE](LICENSE).
