namespace FujiShare.FileSystem.Atr;

/// <summary>
/// With --atr every directory of the share shows one more, read-only file named after the directory
/// (GAMES.ATR in GAMES; --atr-name gives one name for all): a disk image holding the directory's files
/// (not its subdirectories), so an Atari DOS can use them after FujiNet mounts the image. If a real
/// entry already has that name, the image is numbered (GAMES1.ATR), so a real file never hides it.
///
/// An image's layout is built when it is listed, STAT-ed or opened, and kept for a few seconds so that
/// the STAT and OPEN which follow a listing see the same image. Opening it copies all its sectors into
/// memory (<see cref="Open"/>): each open handle has its own copy, which the Atari may write to.
/// </summary>
public sealed class VirtualAtr(Options options, PathResolver paths)
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(5);
    private readonly object _lock = new();
    private readonly Dictionary<string, (DateTime Built, AtrImage? Image)> _cache = new(StringComparer.Ordinal);
    private readonly string[] _filters = (options.AtrFilter ?? "")
        .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Disk and cassette images, left out of an image unless --atr-filter names them: an Atari DOS cannot
    /// use a disk image stored as a file, and one would rarely fit on the disk anyway.
    /// </summary>
    public static readonly string[] MediaExtensions = [".ATR", ".ATX", ".XFD", ".DCM", ".PRO", ".CAS"];

    private static bool IsMediaImage(string name) =>
        MediaExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    /// <summary>Name used when the directory has no usable name (the Unix root, a name of dots only).</summary>
    public const string FallbackName = "FUJISHARE.ATR";

    private readonly Dictionary<string, (DateTime DirTime, string Name)> _names = new(StringComparer.Ordinal);

    public bool Enabled => options.Atr;

    /// <summary>Memory all open images may take together; opening one more fails beyond it.</summary>
    public const long MemoryLimit = 512L * 1024 * 1024;
    private long _openBytes;

    /// <summary>
    /// Opens the image a path names (see <see cref="ForPath"/>): a copy of all its sectors, taken so that
    /// a file changing meanwhile cannot leave it half old, half new (the layout is built again then).
    /// Null if the path names no image; <paramref name="error"/> is set if it does but cannot be opened.
    /// </summary>
    public AtrDisk? Open(string fullPath, bool writable, out string? error)
    {
        error = null;
        var image = ForPath(fullPath);
        if (image is null) return null;
        string dir = Path.GetDirectoryName(fullPath)!;

        byte[] data = image.Snapshot(out bool stable);
        for (int attempt = 1; !stable && attempt <= 3; attempt++)
        {
            Log.Debug($"Virtual image of {dir}: files changed while it was copied, building it again");
            var again = Build(dir);
            if (again is null) break;
            image = again;
            data = image.Snapshot(out stable);
        }
        if (!stable)
            Log.Warn($"Virtual image of {dir}: files keep changing, the image may be inconsistent");
        lock (_lock)
            _cache[dir] = (DateTime.UtcNow, image);

        long size = data.Length;
        lock (_lock)
        {
            if (_openBytes + size > MemoryLimit)
            {
                error = $"open images would take more than {MemoryLimit / (1024 * 1024)} MB";
                return null;
            }
            _openBytes += size;
        }

        string? saveDirectory = writable && options.AtrWrite == AtrWrite.Save ? options.AtrSave ?? dir : null;
        return new AtrDisk(image, data, writable, Path.GetFileName(fullPath), saveDirectory, () =>
        {
            lock (_lock) _openBytes -= size;
        });
    }

    /// <summary>
    /// The image's name (as on the host, before name mapping) in a directory: --atr-name, else the
    /// directory's name + ".ATR" (in the root: the shared folder's name, a drive's letter). If a real entry already has
    /// that name, ignoring case, a number is added: GAMES1.ATR, GAMES2.ATR...
    /// </summary>
    public string NameFor(string directory)
    {
        DateTime dirTime;
        try { dirTime = Directory.GetLastWriteTimeUtc(directory); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { dirTime = default; }
        lock (_lock)
            if (_names.TryGetValue(directory, out var hit) && hit.DirTime == dirTime && dirTime != default)
                return hit.Name;

        string stem, ext;
        if (options.AtrName is { } fixedName)
        {
            stem = Path.GetFileNameWithoutExtension(fixedName);
            ext = Path.GetExtension(fixedName);
        }
        else
        {
            stem = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)).Trim().TrimStart('.');
            if (stem.Length == 0)
                stem = RootName(directory);
            ext = ".ATR";
        }
        if (stem.Length == 0)
        {
            stem = Path.GetFileNameWithoutExtension(FallbackName);
            ext = Path.GetExtension(FallbackName);
        }

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                taken.Add(entry.Name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        string name = stem + ext;
        for (int n = 1; taken.Contains(name); n++)
            name = $"{stem}{n}{ext}";

        lock (_lock)
        {
            if (_names.Count > 1000) _names.Clear();
            _names[directory] = (dirTime, name);
        }
        return name;
    }

    /// <summary>
    /// A name for a root directory, which has no name of its own: the drive letter on Windows (D:\ -> "D"),
    /// the share name of a network path (\\server\atari -> "atari"); "" for the Unix root.
    /// </summary>
    private static string RootName(string directory)
    {
        // TrimEndingDirectorySeparator keeps the separator of a root (D:\), so trim it here.
        string root = (Path.GetPathRoot(directory) ?? "").TrimEnd('\\', '/');
        if (root.Length == 2 && root[1] == ':' && char.IsAsciiLetter(root[0]))
            return char.ToUpperInvariant(root[0]).ToString();
        int sep = root.LastIndexOfAny(['\\', '/']);
        return sep >= 0 && sep < root.Length - 1 ? root[(sep + 1)..].Trim().TrimStart('.') : "";
    }

    /// <summary>The image for a resolved path that names the virtual file and is not a real file or directory.</summary>
    public AtrImage? ForPath(string fullPath)
    {
        if (!Enabled || Path.Exists(fullPath))
            return null;
        string? dir = Path.GetDirectoryName(fullPath);
        if (dir is null || !Directory.Exists(dir) ||
            !string.Equals(Path.GetFileName(fullPath), NameFor(dir), StringComparison.OrdinalIgnoreCase))
            return null;
        return ForDirectory(dir);
    }

    /// <summary>The image of a directory, or null when there are no files to put in one.</summary>
    public AtrImage? ForDirectory(string directory)
    {
        if (!Enabled) return null;
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_cache.TryGetValue(directory, out var hit) && now - hit.Built < CacheTime)
                return hit.Image;
            foreach (var old in _cache.Where(kv => now - kv.Value.Built >= CacheTime).Select(kv => kv.Key).ToList())
                _cache.Remove(old);
        }

        var image = Build(directory);
        lock (_lock)
            _cache[directory] = (now, image);
        return image;
    }

    private AtrImage? Build(string directory)
    {
        // Same entries as a listing would show: no hidden or system files, links only inside the share.
        var listOptions = new DirListOptions(DirectoryListing.OptNoFolders, 0, 0, null);
        if (DirectoryListing.Load(directory, paths, listOptions, out var entries) != Protocol.TnfsStatus.Success)
            return null;

        var candidates = entries
            .Where(e => _filters.Length == 0
                ? !IsMediaImage(e.HostName)
                : _filters.Any(f => DirectoryListing.WildcardMatch(e.HostName, f)))
            .Select(e => new AtrCandidate(Path.Combine(directory, e.HostName), e.HostName, e.Size,
                DateTime.UnixEpoch.AddSeconds(e.MTime)))
            .ToList();
        if (candidates.Count == 0)
            return null;

        string volume = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        var image = Choose(candidates, volume);
        if (image is null)
            return null;

        Log.Debug($"Virtual image of {directory}: {image.Description}" +
                  (image.Skipped.Count > 0 ? $", left out: {string.Join(", ", image.Skipped)}" : ""));
        return image;
    }

    private AtrImage? Choose(List<AtrCandidate> files, string volume)
    {
        var density = options.AtrDensity;
        // sd and ed both mean 128-byte sectors; ed asks for at least 1040 sectors (DOS 2.5 in dos2).
        int min = density == AtrDensity.Ed ? 1040 : 720;
        int size = density switch { AtrDensity.Dd => 256, AtrDensity.D512 => 512, _ => 128 };

        switch (options.AtrFormat)
        {
            case AtrFormat.Dos2:
                return density switch
                {
                    AtrDensity.Sd => DosImageBuilder.Build(files, DosKind.Dos20, 128),
                    AtrDensity.Ed => DosImageBuilder.Build(files, DosKind.Dos25, 128),
                    AtrDensity.Dd => DosImageBuilder.Build(files, DosKind.Dos20, 256),
                    _ => Complete(DosImageBuilder.Build(files, DosKind.Dos20, 128))
                         ?? DosImageBuilder.Build(files, DosKind.Dos25, 128),
                };

            case AtrFormat.MyDos:
                if (density == AtrDensity.Auto)
                {
                    // Single density if everything fits on a 720-sector disk, double density otherwise.
                    var sd = DosImageBuilder.Build(files, DosKind.MyDos, 128);
                    return sd is not null && sd.SectorCount == 720 && sd.Skipped.Count == 0
                        ? sd : DosImageBuilder.Build(files, DosKind.MyDos, 256);
                }
                return DosImageBuilder.Build(files, DosKind.MyDos, size, min);

            case AtrFormat.Sparta:
                if (density == AtrDensity.Auto)
                    return Complete(SpartaImageBuilder.Build(files, 256, volume))
                           ?? Best(SpartaImageBuilder.Build(files, 256, volume), SpartaImageBuilder.Build(files, 512, volume));
                return SpartaImageBuilder.Build(files, size, volume, min);

            default:
                // Atari DOS 2 when everything fits (most DOSes read it), SpartaDOS otherwise.
                if (density == AtrDensity.Auto)
                    return Complete(DosImageBuilder.Build(files, DosKind.Dos20, 128))
                        ?? Complete(DosImageBuilder.Build(files, DosKind.Dos25, 128))
                        ?? Complete(SpartaImageBuilder.Build(files, 256, volume))
                        ?? Best(SpartaImageBuilder.Build(files, 256, volume), SpartaImageBuilder.Build(files, 512, volume));
                if (density == AtrDensity.D512)
                    return SpartaImageBuilder.Build(files, 512, volume);
                var dosKind = density == AtrDensity.Ed ? DosKind.Dos25 : DosKind.Dos20;
                return Complete(DosImageBuilder.Build(files, dosKind, size))
                    ?? SpartaImageBuilder.Build(files, size, volume, min);
        }
    }

    /// <summary>The image if no file was left out of it.</summary>
    private static AtrImage? Complete(AtrImage? image) => image is { Skipped.Count: 0 } ? image : null;

    /// <summary>Of two images, the one holding more files; the first one if they hold as many.</summary>
    private static AtrImage? Best(AtrImage? a, AtrImage? b) =>
        a is null ? b : b is null ? a : b.Files.Count > a.Files.Count ? b : a;
}
