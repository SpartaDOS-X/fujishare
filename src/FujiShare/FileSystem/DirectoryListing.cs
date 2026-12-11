using FujiShare.Protocol;

namespace FujiShare.FileSystem;

/// <summary>One entry of a directory listing, as sent in a READDIRX reply.</summary>
public sealed record DirEntry(string Name, bool IsDirectory, uint Size, uint MTime, uint CTime, bool IsHidden = false, bool IsSpecial = false)
{
    /// <summary>The name on disk; <see cref="Name"/> is the one clients see (they differ with name mapping).</summary>
    public string HostName { get; init; } = Name;

    /// <summary>The --atr image: listed, but not on disk.</summary>
    public bool IsVirtual { get; init; }

    /// <summary>READDIRX entry flags: 0x01 directory, 0x02 hidden, 0x04 special.</summary>
    public byte Flags => (byte)((IsDirectory ? 0x01 : 0) | (IsHidden ? 0x02 : 0) | (IsSpecial ? 0x04 : 0));
}

/// <summary>Options of an OPENDIRX request (see tnfsd directory.c).</summary>
public readonly record struct DirListOptions(byte DirOpts, byte SortOpts, ushort MaxResults, string? Pattern);

/// <summary>
/// Reads a host directory into a snapshot list, applying the OPENDIRX filters and sort order.
/// Behaviour follows tnfsd: hidden and special entries are skipped unless asked for, directories
/// come first, names are sorted without regard to case, the pattern applies to files only.
/// </summary>
public static class DirectoryListing
{
    public const byte OptNoFoldersFirst = 0x01;
    public const byte OptNoSkipHidden = 0x02;
    public const byte OptNoSkipSpecial = 0x04;
    public const byte OptDirPattern = 0x08;
    public const byte OptTraverse = 0x10;     // newer FujiNet clients; not supported, ignored
    public const byte OptNoFolders = 0x20;

    public const byte SortNone = 0x01;
    public const byte SortCase = 0x02;
    public const byte SortDescending = 0x04;
    public const byte SortModified = 0x08;
    public const byte SortSize = 0x10;

    /// <summary>Longest name (in encoded bytes) that is listed; longer names could not be opened by FujiNet.</summary>
    public const int MaxNameBytes = 255;

    /// <param name="extra">A virtual entry (the --atr image) listed like a file unless a real entry has its name.</param>
    public static TnfsStatus Load(string directory, PathResolver paths, DirListOptions opt, out List<DirEntry> entries,
        Func<DirEntry?>? extra = null, string? extraName = null)
    {
        entries = [];
        var dirs = new List<DirEntry>();
        var files = new List<DirEntry>();
        bool foldersFirst = (opt.DirOpts & OptNoFoldersFirst) == 0;
        if (paths.Names is { ShowHidden: true })
            opt = opt with { DirOpts = (byte)(opt.DirOpts | OptNoSkipHidden) };
        var table = paths.Names?.ForDirectory(directory, extraName);

        try
        {
            bool extraShadowed = false;
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (extraName is not null && string.Equals(item.Name, extraName, StringComparison.OrdinalIgnoreCase))
                    extraShadowed = true;
                var entry = MakeEntry(item, paths, opt.DirOpts);
                if (entry is null) continue;
                if (table is not null)
                    entry = entry with { Name = table.Client(entry.HostName) };
                if (TnfsText.Encoding.GetByteCount(entry.Name) > MaxNameBytes)
                {
                    Log.Debug($"Name too long, not listed: {item.FullName}");
                    continue;
                }

                bool patternApplies = !entry.IsDirectory || (opt.DirOpts & OptDirPattern) != 0;
                if (patternApplies && !string.IsNullOrEmpty(opt.Pattern) && !WildcardMatch(entry.Name, opt.Pattern))
                    continue;
                if (entry.IsDirectory && (opt.DirOpts & OptNoFolders) != 0)
                    continue;

                (entry.IsDirectory && foldersFirst ? dirs : files).Add(entry);
            }
            if (extra is not null && !extraShadowed && extra() is { } virtualEntry0 &&
                (table is null ? virtualEntry0 : virtualEntry0 with { Name = table.Client(virtualEntry0.HostName) })
                    is var virtualEntry &&
                (string.IsNullOrEmpty(opt.Pattern) || WildcardMatch(virtualEntry.Name, opt.Pattern)))
                files.Add(virtualEntry);
        }
        catch (UnauthorizedAccessException) { return TnfsStatus.EACCES; }
        catch (DirectoryNotFoundException) { return TnfsStatus.ENOENT; }
        catch (IOException) { return TnfsStatus.EIO; }

        if ((opt.SortOpts & SortNone) == 0)
        {
            dirs = Sort(dirs, opt.SortOpts);
            files = Sort(files, opt.SortOpts);
        }

        entries = [.. dirs, .. files];
        int limit = opt.MaxResults > 0 ? opt.MaxResults : ushort.MaxValue; // the entry count is a 16-bit field
        if (entries.Count > limit)
            entries.RemoveRange(limit, entries.Count - limit);
        return TnfsStatus.Success;
    }

    private static DirEntry? MakeEntry(FileSystemInfo item, PathResolver paths, byte dirOpts)
    {
        string name = item.Name;

        FileSystemInfo target = item;
        try
        {
            if (item.LinkTarget is not null)
            {
                // Same rule as PathResolver: a link is listed only if its final target stays inside the root.
                string real = PathResolver.RealPath(item.FullName);
                if (!paths.IsInsideRoot(real)) return null;
                target = Directory.Exists(real) ? new DirectoryInfo(real) : new FileInfo(real);
                if (!target.Exists) return null; // broken link
            }

            var attributes = item.Attributes;
            bool hidden = (attributes & FileAttributes.Hidden) != 0 || name.StartsWith('.');
            bool special = (attributes & FileAttributes.System) != 0;
            if (hidden && (dirOpts & OptNoSkipHidden) == 0) return null;
            if (special && (dirOpts & OptNoSkipSpecial) == 0) return null;

            bool isDir = target is DirectoryInfo;
            uint size = isDir ? 0 : (uint)Math.Min(((FileInfo)target).Length, uint.MaxValue);
            return new DirEntry(name, isDir, size, UnixTime(target.LastWriteTimeUtc), UnixTime(target.CreationTimeUtc),
                hidden, special);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static List<DirEntry> Sort(List<DirEntry> list, byte sortOpts)
    {
        IOrderedEnumerable<DirEntry> sorted;
        bool desc = (sortOpts & SortDescending) != 0;
        IComparer<string> nameCmp = (sortOpts & SortCase) != 0 ? StringComparer.Ordinal : AsciiLowerComparer.Instance;

        if ((sortOpts & SortSize) != 0)
            sorted = desc ? list.OrderByDescending(e => e.Size) : list.OrderBy(e => e.Size);
        else if ((sortOpts & SortModified) != 0)
            sorted = desc ? list.OrderByDescending(e => e.MTime) : list.OrderBy(e => e.MTime);
        else
            sorted = desc ? list.OrderByDescending(e => e.Name, nameCmp) : list.OrderBy(e => e.Name, nameCmp);

        // Ties (same size or date, or names differing only in case) in a fixed order.
        return sorted.ThenBy(e => e.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Case-insensitive order of tnfsd (strcasecmp in the C locale): A-Z count as a-z, so "_" sorts before letters.
    /// OrdinalIgnoreCase folds to upper case instead and would put "_" after them.
    /// </summary>
    private sealed class AsciiLowerComparer : IComparer<string>
    {
        public static readonly AsciiLowerComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (x is null || y is null) return x is null ? (y is null ? 0 : -1) : 1;
            int n = Math.Min(x.Length, y.Length);
            for (int i = 0; i < n; i++)
            {
                int d = Lower(x[i]) - Lower(y[i]);
                if (d != 0) return d;
            }
            return x.Length - y.Length;
        }

        private static int Lower(char c) => c is >= 'A' and <= 'Z' ? c + 32 : c;
    }

    public static uint UnixTime(DateTime utc)
    {
        long seconds = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        return (uint)Math.Clamp(seconds, 0, uint.MaxValue);
    }

    /// <summary>Case-insensitive match with '*' (any run) and '?' (any one character), like tnfsd.</summary>
    public static bool WildcardMatch(string text, string pattern)
    {
        int t = 0, p = 0, starP = -1, starT = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' ||
                char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                t++; p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starP = p++;
                starT = t;
            }
            else if (starP >= 0)
            {
                p = starP + 1;
                t = ++starT;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
