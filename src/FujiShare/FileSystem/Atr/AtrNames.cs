using System.Globalization;
using System.Text;

namespace FujiShare.FileSystem.Atr;

/// <summary>A host file that may go into a virtual image.</summary>
public sealed record AtrCandidate(string HostPath, string HostName, long Length, DateTime MTimeUtc);

/// <summary>
/// Turns host file names into unique Atari 8.3 names: upper case, accents dropped, characters a DOS
/// does not accept removed, base cut to 8 and extension to 3 characters. A clash is resolved by
/// replacing the end of the base with a number: GAME_WIT.ATR, GAME_WI1.ATR, GAME_WI2.ATR...
/// </summary>
public static class AtrNames
{
    /// <summary>11-character names (base padded to 8, extension to 3), in the order of <paramref name="hostNames"/>.</summary>
    /// <param name="sparta">SpartaDOS also accepts "_" and a digit at the start; Atari DOS 2 and MyDOS want a letter first.</param>
    public static List<string> Assign(IEnumerable<string> hostNames, bool sparta)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (string host in hostNames)
        {
            int dot = host.LastIndexOf('.');
            string b = Clean(dot > 0 ? host[..dot] : host, sparta);
            string e = Clean(dot > 0 ? host[(dot + 1)..] : "", sparta);
            if (e.Length > 3) e = e[..3];
            if (!sparta && b.Length > 0 && !char.IsAsciiLetterUpper(b[0])) b = "F" + b;
            if (b.Length == 0) b = "FILE";

            string name = Pad(b.Length > 8 ? b[..8] : b, e);
            for (int n = 1; !used.Add(name); n++)
            {
                string num = n.ToString(CultureInfo.InvariantCulture);
                name = Pad((b.Length > 8 - num.Length ? b[..(8 - num.Length)] : b) + num, e);
            }
            result.Add(name);
        }
        return result;
    }

    private static string Pad(string b, string e) => b.PadRight(8) + e.PadRight(3);

    private static string Clean(string s, bool sparta)
    {
        var sb = new StringBuilder();
        foreach (char c0 in s)
        {
            char c = char.ToUpperInvariant(Transliteration.ToBase(c0));
            if (char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || (sparta && c == '_'))
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Writes an 11-character name as Atari bytes.</summary>
    public static void Write(string name, Span<byte> dst)
    {
        for (int i = 0; i < 11; i++) dst[i] = (byte)name[i];
    }
}
