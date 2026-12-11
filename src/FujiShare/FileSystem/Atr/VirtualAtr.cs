namespace FujiShare.FileSystem.Atr;

/// <summary>
/// With --atr every directory of the share shows one more, read-only file (FUJISHARE.ATR by default):
/// a disk image holding the directory's files (not its subdirectories), so an Atari DOS can use them
/// after FujiNet mounts the image. A real file of the same name takes precedence.
///
/// An image is built when it is listed, STAT-ed or opened, and kept for a few seconds so that the
/// STAT and OPEN which follow a listing see the same image. An open handle keeps its own image.
/// </summary>
public sealed class VirtualAtr(Options options, PathResolver paths)
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(5);
    private readonly object _lock = new();
    private readonly Dictionary<string, (DateTime Built, AtrImage? Image)> _cache = new(StringComparer.Ordinal);
    private readonly string[] _filters = (options.AtrFilter ?? "")
        .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public bool Enabled => options.Atr;
    public string Name => options.AtrName;

    public bool IsImageName(string name) => string.Equals(name, options.AtrName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The image for a resolved path that names the virtual file and is not a real file or directory.</summary>
    public AtrImage? ForPath(string fullPath)
    {
        if (!Enabled || !IsImageName(Path.GetFileName(fullPath)) || Path.Exists(fullPath))
            return null;
        string? dir = Path.GetDirectoryName(fullPath);
        return dir is not null && Directory.Exists(dir) ? ForDirectory(dir) : null;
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
            .Where(e => !IsImageName(e.HostName))
            .Where(e => _filters.Length == 0 || _filters.Any(f => DirectoryListing.WildcardMatch(e.HostName, f)))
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
