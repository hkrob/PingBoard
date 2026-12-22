namespace PingBoard.Core;

/// <summary>What a failed probe means for a host that sits behind another one.</summary>
public enum UpstreamVerdict
{
    /// <summary>It is the host's own failure: nothing in front of it, or what is in front answers.</summary>
    OwnFailure,

    /// <summary>What it sits behind has not been probed since this began. Ask it before blaming anyone.</summary>
    AskFirst,

    /// <summary>What it sits behind has missed a reply too, though not yet enough of them to be down.</summary>
    Blocked,

    /// <summary>What it sits behind is down.</summary>
    BlockedForCertain,
}

/// <summary>
/// Which host sits behind which, from <see cref="TargetConfig.Behind"/>.
/// <para>
/// When a router fails, everything behind it stops answering as well. Forty hosts then went down in
/// the log and forty alerts went out, with the one that mattered somewhere among them.
/// </para>
/// </summary>
public static class HostDependencies
{
    /// <summary>
    /// Points every target at the one it sits behind. A name that is not on the board is ignored,
    /// and so is every link of a loop: hosts that each blamed the next would never be reported.
    /// </summary>
    public static void Link(IReadOnlyList<PingTarget> targets)
    {
        var byName = new Dictionary<string, PingTarget>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets) byName.TryAdd(target.Config.Name, target);

        foreach (var target in targets)
        {
            byName.TryGetValue(target.Config.Behind, out var upstream);
            target.Upstream = upstream is null || Reaches(upstream, target) ? null : upstream;
        }

        bool Reaches(PingTarget from, PingTarget to)
        {
            // Bounded by the size of the board: the chain may run into a loop that misses `to`.
            var at = from;
            for (var i = 0; i <= targets.Count; i++)
            {
                if (ReferenceEquals(at, to)) return true;
                if (!byName.TryGetValue(at.Config.Behind, out var next)) return false;
                at = next;
            }

            return false;
        }
    }

    /// <summary>Whether <paramref name="host"/> can be put behind <paramref name="other"/> without making a loop.</summary>
    public static bool CanSitBehind(IEnumerable<TargetConfig> board, string host, string other)
    {
        var behind = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var config in board) behind.TryAdd(config.Name, config.Behind);

        for (var (at, i) = (other, 0); at.Length > 0 && i <= behind.Count; i++)
        {
            if (string.Equals(at, host, StringComparison.OrdinalIgnoreCase)) return false;
            if (!behind.TryGetValue(at, out at!)) break;
        }

        return true;
    }
}
