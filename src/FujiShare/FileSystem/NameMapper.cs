using System.Text;

namespace FujiShare.FileSystem;

/// <summary>Latin letters with diacritics and their base letters.</summary>
public static class Transliteration
{
    // A table, because the program runs with invariant globalization, where string normalization
    // does not take accents apart.
    private const string Accented = "ĄĆĘŁŃÓŚŹŻąćęłńóśźżÀÁÂÃÄÅàáâãäåÇçÈÉÊËèéêëÌÍÎÏìíîïÑñÒÔÕÖØòôõöøÙÚÛÜùúûüÝýÿČčĎďĚěŇňŘřŠšŤťŮůŽžĹĺĽľŔŕŐőŰűĞğİıŞş";
    private const string Plain = "ACELNOSZZacelnoszzAAAAAAaaaaaaCcEEEEeeeeIIIIiiiiNnOOOOOoooooUUUUuuuuYyyCcDdEeNnRrSsTtUuZzLlLlRrOoUuGgIiSs";

    /// <summary>The base letter of an accented Latin letter; other characters unchanged.</summary>
    public static char ToBase(char c)
    {
        int k = Accented.IndexOf(c);
        return k >= 0 ? Plain[k] : c == 'ß' ? 's' : c;
    }
}

/// <summary>Host names of one directory and the names clients see, both ways.</summary>
public sealed class DirectoryNames(Dictionary<string, string> hostToClient)
{
    private readonly Dictionary<string, string> _clientToHost =
        hostToClient.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);

    public string Client(string host) => hostToClient.TryGetValue(host, out var c) ? c : host;

    /// <summary>The host name a client name stands for (letter case ignored), or null.</summary>
    public string? Host(string client) => _clientToHost.TryGetValue(client, out var h) ? h : null;
}

/// <summary>
/// Name mapping (--names, --case, --charset, --maxlen): the names clients see and send, while files
/// on disk keep theirs. Each directory gets a table: a name that does not change keeps it, the others
/// are converted, and a clash is numbered (GAMEWITH.XEX, GAMEWIT1.XEX). Because unchanged names are
/// placed first, a client name that exists on disk always means that file, and a lookup that finds
/// a name on disk directly agrees with the table.
/// </summary>
public sealed class NameMapper
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(10);
    private readonly NameMode _mode;
    private readonly CaseMode _case;
    private readonly NameCharset _charset;
    private readonly int? _maxLen;
    private readonly StringComparison _fsCompare;
    private readonly object _lock = new();
    private readonly Dictionary<string, (DateTime Built, DateTime DirTime, DirectoryNames Names)> _cache =
        new(StringComparer.Ordinal);

    public NameMapper(Options options)
    {
        _mode = options.Names;
        _case = options.EffectiveCase;
        _charset = options.Charset;
        _maxLen = options.Names == NameMode.Long ? options.MaxLen : null;
        ShowHidden = options.ShowHidden;
        _fsCompare = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }

    /// <summary>False when names are passed unchanged (long, keep, utf8, no maxlen).</summary>
    public bool Active => _mode == NameMode.Short83 || _case != CaseMode.Keep || _charset != NameCharset.Utf8 || _maxLen is not null;

    public bool ShowHidden { get; }

    /// <summary>The name table of a directory; null when mapping is off.</summary>
    /// <param name="extraName">A name listed that is not on disk (the --atr image), mapped like the rest.</param>
    public DirectoryNames? ForDirectory(string directory, string? extraName = null)
    {
        if (!Active) return null;
        var now = DateTime.UtcNow;
        DateTime dirTime;
        try { dirTime = Directory.GetLastWriteTimeUtc(directory); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { dirTime = default; }

        string key = directory + "\0" + extraName;
        lock (_lock)
        {
            // Creating, deleting or renaming an entry changes the directory's time, so the table follows.
            if (_cache.TryGetValue(key, out var hit) && hit.DirTime == dirTime && now - hit.Built < CacheTime)
                return hit.Names;
            foreach (var old in _cache.Where(kv => now - kv.Value.Built >= CacheTime).Select(kv => kv.Key).ToList())
                _cache.Remove(old);
        }

        var hostNames = new List<string>();
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                hostNames.Add(Path.GetFileName(entry));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (extraName is not null && !hostNames.Contains(extraName, StringComparer.OrdinalIgnoreCase))
            hostNames.Add(extraName);

        var names = new DirectoryNames(Assign(hostNames));
        lock (_lock)
            _cache[key] = (now, dirTime, names);
        return names;
    }

    /// <summary>Unique client names for the host names of one directory.</summary>
    public Dictionary<string, string> Assign(IEnumerable<string> hostNames)
    {
        var sorted = hostNames.Order(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<(string Host, string Base, string Ext)>();

        // Names that stay the same first (as the file system compares names).
        foreach (string host in sorted)
        {
            var (b, e) = Convert(host);
            string name = Join(b, e);
            if (string.Equals(name, host, _fsCompare) && taken.Add(name))
                result[host] = name;
            else
                pending.Add((host, b, e));
        }
        foreach (var (host, b, e) in pending)
        {
            string name = Join(b, e);
            for (int n = 1; !taken.Add(name); n++)
                name = Numbered(b, e, n);
            result[host] = name;
        }
        return result;
    }

    private string Join(string b, string e) => e.Length > 0 ? b + "." + e : b;

    private string Numbered(string b, string e, int n)
    {
        string num = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        int maxBase = _mode == NameMode.Short83 ? 8
            : _maxLen is int max ? Math.Max(1, max - (e.Length > 0 ? e.Length + 1 : 0)) : int.MaxValue;
        if (b.Length + num.Length > maxBase)
            b = b[..Math.Max(0, maxBase - num.Length)];
        return Join(b + num, e);
    }

    /// <summary>One name converted (not yet made unique): base and extension.</summary>
    private (string Base, string Ext) Convert(string host)
    {
        if (_mode == NameMode.Short83)
        {
            string trimmed = host.TrimStart('.');
            int dot = trimmed.LastIndexOf('.');
            string b = Clean83(dot > 0 ? trimmed[..dot] : trimmed);
            string e = Clean83(dot > 0 ? trimmed[(dot + 1)..] : "");
            if (b.Length == 0) b = "_";
            return (b.Length > 8 ? b[..8] : b, e.Length > 3 ? e[..3] : e);
        }

        string name = ApplyCase(CleanLong(host));
        int d = name.LastIndexOf('.');
        string nb = d > 0 ? name[..d] : name, ne = d > 0 ? name[(d + 1)..] : "";
        if (_maxLen is int maxLen && name.Length > maxLen)
        {
            if (ne.Length + 2 > maxLen) ne = ""; // no room for an extension
            nb = nb[..Math.Max(1, maxLen - (ne.Length > 0 ? ne.Length + 1 : 0))];
            if (Join(nb, ne).Length > maxLen) nb = nb[..maxLen];
        }
        return (nb, ne);
    }

    private string Clean83(string s)
    {
        var sb = new StringBuilder();
        foreach (char c0 in s)
        {
            char c = Transliteration.ToBase(c0);
            if (char.IsAsciiLetterOrDigit(c) || c == '_') sb.Append(c);
        }
        return ApplyCase(sb.ToString());
    }

    private string CleanLong(string s)
    {
        if (_charset == NameCharset.Utf8) return s;
        var sb = new StringBuilder(s.Length);
        foreach (char c0 in s)
        {
            char c = Transliteration.ToBase(c0);
            if (c < 0x20 || c >= 0x7F) c = '_';
            else if (_charset == NameCharset.Atascii)
                c = c switch { '{' => '(', '}' => ')', '~' => '-', '`' => '\'', _ => c }; // graphics or screen controls in ATASCII
            sb.Append(c);
        }
        return sb.ToString();
    }

    private string ApplyCase(string s) => _case switch
    {
        CaseMode.Upper => s.ToUpperInvariant(),
        CaseMode.Lower => s.ToLowerInvariant(),
        _ => s,
    };
}
