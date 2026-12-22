using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace PingBoard.Core;

public enum BackupKind { Daily, Manual, BeforeRestore }

/// <param name="Taken">Local time, from the file's name: a copied file keeps its name, not its dates.</param>
/// <param name="Targets">How many targets the board had, or null when the file cannot be read.</param>
public sealed record BackupInfo(string Path, DateTime Taken, BackupKind Kind, long Bytes, int? Targets);

/// <summary>
/// Dated copies of a board: its configuration, statistics and outage log, one zip each, in a folder
/// beside it.
/// <para>
/// The <c>.bak</c> beside every file is one save old, which the next autosave replaces: no help a
/// day after removing the wrong tab. The alert history is left out on purpose. It holds alerts
/// still waiting to be sent, and putting an old one back would send them again.
/// </para>
/// </summary>
public static class BoardBackup
{
    /// <summary>Days kept.</summary>
    public const int KeepDaily = 14;

    /// <summary>Kept of each other kind, counted apart so that they never push out a day.</summary>
    public const int KeepOther = 5;

    private const string BoardEntry = "board.ini";
    private const long MaxEntryBytes = 256L * 1024 * 1024;

    private static (string Entry, string Path)[] FilesOf(string configPath) =>
    [
        (BoardEntry, Path.GetFullPath(configPath)),
        ("state.ini", ConfigStore.StatePathFor(configPath)),
        ("outages.csv", ConfigStore.OutagePathFor(configPath)),
    ];

    public static string FolderFor(string configPath) => ConfigStore.BackupFolderFor(configPath);

    /// <summary>What there is to back up, read at once so that the slow part can happen elsewhere.</summary>
    public static IReadOnlyList<(string Entry, byte[] Data)> Read(string configPath) =>
        [.. FilesOf(configPath).Where(f => File.Exists(f.Path)).Select(f => (f.Entry, ReadShared(f.Path)))];

    /// <summary>Writes one backup and removes those past their time. Returns its path.</summary>
    public static string Write(
        string configPath, IReadOnlyList<(string Entry, byte[] Data)> files, BackupKind kind, DateTime now)
    {
        if (!files.Any(f => f.Entry == BoardEntry)) throw new IOException("There is no board file to back up.");

        var folder = FolderFor(configPath);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, now.ToString(Stamp, CultureInfo.InvariantCulture) + SuffixOf(kind) + ".zip");

        // Finished before it gets its name, so whatever has the name is whole.
        var temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                    foreach (var (entry, data) in files)
                    {
                        using var to = zip.CreateEntry(entry).Open();
                        to.Write(data);
                    }

                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // On a full disk every attempt would leave another.
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* locked */ }
            throw;
        }

        Prune(folder);
        return path;
    }

    /// <summary>True when there is no copy from today yet.</summary>
    public static bool IsDue(string configPath, DateTime now) =>
        !Files(FolderFor(configPath)).Any(f => f.Kind == BackupKind.Daily && f.Taken.Date == now.Date);

    /// <summary>Newest first.</summary>
    public static IReadOnlyList<BackupInfo> List(string configPath) =>
        [.. Files(FolderFor(configPath)).Select(f => new BackupInfo(f.Path, f.Taken, f.Kind, SizeOf(f.Path), CountTargets(f.Path)))];

    /// <summary>
    /// Puts a backup in place of the board. The engine must be stopped. A file the backup does not
    /// have is removed, or this board's outages would be shown with another day's hosts. If any of
    /// it fails, everything is put back as it was and the error is thrown.
    /// </summary>
    /// <param name="contents">From <see cref="Open"/>, which refuses a damaged one.</param>
    public static void Restore(string configPath, IReadOnlyList<(string Entry, byte[] Data)> contents)
    {
        var before = Read(configPath);

        try { Replace(configPath, contents); }
        catch
        {
            Replace(configPath, before);
            throw;
        }
    }

    private static void Replace(string configPath, IReadOnlyList<(string Entry, byte[] Data)> contents)
    {
        foreach (var (entry, path) in FilesOf(configPath))
        {
            var data = contents.FirstOrDefault(c => c.Entry == entry).Data;
            if (data is null)
            {
                File.Delete(path);
                File.Delete(path + ".bak");      // or the next start would bring it back from there
                continue;
            }

            if (File.Exists(path) && ReadShared(path).AsSpan().SequenceEqual(data)) continue;

            var temp = path + ".tmp";
            File.WriteAllBytes(temp, data);
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>
    /// The files in a backup, checked, so that a damaged one is refused before anything is touched.
    /// Read before the safety copy is made: that one tidies up, and may remove this very file.
    /// </summary>
    public static IReadOnlyList<(string Entry, byte[] Data)> Open(string backup)
    {
        try
        {
            using var zip = ZipFile.OpenRead(backup);
            var contents = new List<(string, byte[])>();

            foreach (var (name, _) in FilesOf("board.ini"))
            {
                if (zip.GetEntry(name) is not { } entry) continue;
                if (entry.Length > MaxEntryBytes) throw new InvalidDataException();

                using var from = entry.Open();
                using var to = new MemoryStream();
                from.CopyTo(to);
                contents.Add((name, to.ToArray()));
            }

            if (!contents.Any(c => c.Item1 == BoardEntry && CountTargets(c.Item2) is not null)) throw new InvalidDataException();
            return contents;
        }
        catch (InvalidDataException)
        {
            throw new IOException($"{Path.GetFileName(backup)} is damaged, or is not a PingBoard backup.");
        }
    }

    // ---------------------------------------------------------------- the folder

    private const string Stamp = "yyyy-MM-dd HHmmss";

    private static string SuffixOf(BackupKind kind) => kind switch
    {
        BackupKind.Manual => " manual",
        BackupKind.BeforeRestore => " before restore",
        _ => "",
    };

    /// <summary>
    /// The backups in a folder, newest first. Only names this class writes: anything else in there
    /// is somebody's own, and must not be listed, counted or deleted.
    /// </summary>
    private static List<(string Path, DateTime Taken, BackupKind Kind)> Files(string folder)
    {
        var found = new List<(string Path, DateTime Taken, BackupKind Kind)>();
        if (!Directory.Exists(folder)) return found;

        foreach (var path in Directory.EnumerateFiles(folder, "*.zip"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length < Stamp.Length
                || !DateTime.TryParseExact(name[..Stamp.Length], Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var taken))
            {
                continue;
            }

            foreach (var kind in Enum.GetValues<BackupKind>())
                if (name[Stamp.Length..] == SuffixOf(kind)) found.Add((path, taken, kind));
        }

        found.Sort(static (a, b) => b.Taken.CompareTo(a.Taken));
        return found;
    }

    private static void Prune(string folder)
    {
        foreach (var group in Files(folder).GroupBy(f => f.Kind))
            foreach (var (path, _, _) in group.Skip(group.Key == BackupKind.Daily ? KeepDaily : KeepOther))
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
            }
    }

    private static long SizeOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (IOException) { return 0; }
    }

    private static int? CountTargets(string backup)
    {
        try
        {
            using var zip = ZipFile.OpenRead(backup);
            if (zip.GetEntry(BoardEntry) is not { Length: <= MaxEntryBytes } entry) return null;

            using var from = entry.Open();
            using var to = new MemoryStream();
            from.CopyTo(to);
            return CountTargets(to.ToArray());
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Null when it is not a board at all: every board has at least one section.</summary>
    private static int? CountTargets(byte[] board)
    {
        var sections = Encoding.UTF8.GetString(board).Split('\n').Select(l => l.Trim('\r', ' ', '\uFEFF'))
            .Where(l => l.StartsWith('[')).ToList();
        return sections.Count == 0 ? null
            : sections.Count(l => l.StartsWith("[" + ConfigStore.TargetPrefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Lets the outage log go on being appended to meanwhile.</summary>
    private static byte[] ReadShared(string path)
    {
        using var from = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var to = new MemoryStream();
        from.CopyTo(to);
        return to.ToArray();
    }
}
