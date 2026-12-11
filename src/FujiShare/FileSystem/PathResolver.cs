using FujiShare.Protocol;

namespace FujiShare.FileSystem;

/// <summary>
/// Maps TNFS paths to host paths inside the shared root. Rules:
///  - ".." may never climb above the mount point,
///  - symbolic links / junctions are followed only if their final target stays inside the root,
///  - if a name is not found exactly, a case-insensitive match is tried (Atari clients send upper case).
/// </summary>
public sealed class PathResolver
{
    private static readonly char[] Separators = ['/', '\\'];
    private readonly string _rootWithSep;
    private readonly StringComparison _cmp;

    public string Root { get; }

    /// <summary>Name mapping (--names, --case, --charset, --maxlen); null or inactive = names as on disk.</summary>
    public NameMapper? Names { get; set; }

    /// <summary>The --atr image name of a directory, listed there without being on disk; null without --atr.</summary>
    public Func<string, string>? VirtualName { get; set; }

    /// <summary>The host entry a client name stands for: by the name table, else ignoring case. Null if none.</summary>
    private string? FindEntry(string directory, string name)
    {
        if (Names?.ForDirectory(directory, VirtualName?.Invoke(directory))?.Host(name) is { } host)
            return Path.Combine(directory, host);
        return FindIgnoreCase(directory, name);
    }

    public PathResolver(string root)
    {
        string full = Path.GetFullPath(root);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"Directory not found: {full}");

        Root = Path.TrimEndingDirectorySeparator(RealPath(full));
        _rootWithSep = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        _cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    /// <summary>Normalises a TNFS path to "/A/B" form (no "." or ".."); null if it escapes the root.</summary>
    public static string? Normalize(string tnfsPath)
    {
        var segments = new List<string>();
        foreach (var part in tnfsPath.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (segments.Count == 0) return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(part);
        }
        return "/" + string.Join('/', segments);
    }

    /// <summary>
    /// Resolves <paramref name="tnfsPath"/> relative to <paramref name="baseFull"/> (a host directory inside the root).
    /// The last path element may not exist (so the result can be used for creating files).
    /// </summary>
    public TnfsStatus Resolve(string baseFull, string tnfsPath, out string fullPath)
    {
        fullPath = "";
        if (tnfsPath.Contains('\0') || tnfsPath.Contains(':'))
            return TnfsStatus.EINVAL;

        string? normalized = Normalize(tnfsPath);
        if (normalized is null)
            return TnfsStatus.EACCES;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var invalid = Path.GetInvalidFileNameChars();
        string current = baseFull;

        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            if (segment.IndexOfAny(invalid) >= 0)
                return TnfsStatus.EINVAL;
            if (OperatingSystem.IsWindows() && IsWindowsDeviceName(segment))
                return TnfsStatus.EINVAL;

            string next = Path.Combine(current, segment);
            if (!Exists(next))
            {
                string? match = FindEntry(current, segment);
                if (match is not null && Exists(match))
                {
                    next = match;
                }
                else if (match is not null && i == segments.Length - 1)
                {
                    // A listed name that is not on disk: the --atr image.
                    fullPath = match;
                    return TnfsStatus.Success;
                }
                else
                {
                    if (i == segments.Length - 1)
                    {
                        fullPath = next;
                        return TnfsStatus.Success;
                    }
                    return TnfsStatus.ENOENT;
                }
            }

            if (IsLink(next))
            {
                string real;
                try { real = RealPath(next); }
                catch (IOException) { return TnfsStatus.ELOOP; }

                if (!IsInsideRoot(real))
                {
                    Log.Warn($"Blocked link outside the shared directory: {next} -> {real}");
                    return TnfsStatus.EACCES;
                }
                next = real;
            }

            current = next;
        }

        fullPath = current;
        return TnfsStatus.Success;
    }

    /// <summary>
    /// Resolves a path for an operation on the directory entry itself (delete, rename, create a directory):
    /// the parent directory is resolved as in <see cref="Resolve"/>, but a link in the last element is not
    /// followed, so deleting or renaming a link affects the link, never its target.
    /// The entry need not exist; <paramref name="exists"/> says whether it does.
    /// The mount point itself is never such an entry (EACCES).
    /// </summary>
    public TnfsStatus ResolveEntry(string baseFull, string tnfsPath, out string entryPath, out bool exists)
    {
        entryPath = "";
        exists = false;
        if (tnfsPath.Contains('\0') || tnfsPath.Contains(':'))
            return TnfsStatus.EINVAL;

        string? normalized = Normalize(tnfsPath);
        if (normalized is null)
            return TnfsStatus.EACCES;
        int slash = normalized.LastIndexOf('/');
        string name = normalized[(slash + 1)..];
        if (name.Length == 0)
            return TnfsStatus.EACCES; // the mount point

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            (OperatingSystem.IsWindows() && IsWindowsDeviceName(name)))
            return TnfsStatus.EINVAL;

        var status = Resolve(baseFull, slash == 0 ? "/" : normalized[..slash], out string parent);
        if (status != TnfsStatus.Success)
            return status;
        if (!Directory.Exists(parent))
            return File.Exists(parent) ? TnfsStatus.ENOTDIR : TnfsStatus.ENOENT;

        string entry = Path.Combine(parent, name);
        if (!Exists(entry) && FindEntry(parent, name) is { } match && Exists(match))
            entry = match;

        entryPath = entry;
        exists = Exists(entry);
        return TnfsStatus.Success;
    }

    public static bool IsLinkEntry(string path) => IsLink(path);

    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>"NUL", "con.txt", "COM1 .x": names Windows maps to devices, with or without an extension.</summary>
    public static bool IsWindowsDeviceName(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        return WindowsDeviceNames.Contains(stem);
    }

    public bool IsInsideRoot(string fullPath) =>
        string.Equals(Path.TrimEndingDirectorySeparator(fullPath), Root, _cmp) ||
        fullPath.StartsWith(_rootWithSep, _cmp);

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || IsLink(path);

    private static bool IsLink(string path)
    {
        try { return Info(path).LinkTarget is not null; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static FileSystemInfo Info(string path) =>
        Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);

    private string? FindIgnoreCase(string directory, string name)
    {
        if (_cmp == StringComparison.OrdinalIgnoreCase) return null; // file system already ignores case
        try
        {
            return Directory.EnumerateFileSystemEntries(directory)
                .Where(e => string.Equals(Path.GetFileName(e), name, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Resolves every symbolic link / junction in the path (like POSIX realpath).</summary>
    public static string RealPath(string path, int depth = 0)
    {
        if (depth > 32) throw new IOException("Too many levels of symbolic links.");

        path = Path.GetFullPath(path);
        string root = Path.GetPathRoot(path) ?? "";
        string current = root;

        foreach (var part in path[root.Length..].Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            string next = Path.Combine(current, part);
            string? target = null;
            try { target = Info(next).LinkTarget; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            if (target is not null)
            {
                string absolute = Path.IsPathRooted(target) ? target : Path.Combine(current, target);
                next = RealPath(absolute, depth + 1);
            }
            current = next;
        }
        return current;
    }
}
