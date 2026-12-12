using FujiShare.Protocol;

namespace FujiShare;

public enum NameMode { Long, Short83 }
public enum CaseMode { Upper, Lower, Keep }
public enum NameCharset { Atascii, Ascii, Utf8 }
public enum AtrFormat { Auto, Dos2, MyDos, Sparta }
public enum AtrDensity { Auto, Sd, Ed, Dd, D512 }
/// <summary>--atr-write: what a write to a virtual image does.</summary>
public enum AtrWrite { Off, Memory, Save }

public sealed class OptionsException(string message) : Exception(message);

/// <summary>Command-line options of fujishare.</summary>
public sealed class Options
{
    // General
    public string RootDirectory { get; private set; } = "";
    public int Port { get; private set; } = TnfsConst.DefaultPort;
    public bool Tcp { get; private set; } = true;

    /// <summary>--atr image names in inverse video on the Atari (with --charset atascii).</summary>
    public bool AtrInverse { get; private set; } = true;
    public bool Write { get; private set; }
    public bool AllowDelete { get; private set; }
    public string? AuthUser { get; private set; }
    public string? AuthPassword { get; private set; }

    // Name mapping
    public NameMode Names { get; private set; } = NameMode.Long;
    /// <summary>As given; null = not given (see <see cref="EffectiveCase"/>).</summary>
    public CaseMode? Case { get; private set; }
    /// <summary>--case, or by default upper with --names 83 and keep otherwise.</summary>
    public CaseMode EffectiveCase => Case ?? (Names == NameMode.Short83 ? CaseMode.Upper : CaseMode.Keep);
    public NameCharset Charset { get; private set; } = NameCharset.Atascii;
    public int? MaxLen { get; private set; }
    public bool ShowHidden { get; private set; }

    // Sessions
    public int MaxSessions { get; private set; } = 32;
    public int TimeoutSeconds { get; private set; } = 600;

    // Logging: 0 = quiet (warnings/errors), 1 = normal (requests), 2 = verbose (debug)
    public int Verbosity { get; private set; } = 1;
    public string? LogFile { get; private set; }

    // Virtual ATR image
    public bool Atr { get; private set; }
    /// <summary>One image name for every directory; null = named after the directory.</summary>
    public string? AtrName { get; private set; }
    public AtrFormat AtrFormat { get; private set; } = AtrFormat.Auto;
    public AtrDensity AtrDensity { get; private set; } = AtrDensity.Auto;
    public string? AtrFilter { get; private set; }
    /// <summary>--atr-write: refused (default), kept in memory, or kept in memory and saved as an ATR file.</summary>
    public AtrWrite AtrWrite { get; private set; } = AtrWrite.Off;
    /// <summary>--atr-save: the directory (full path) changed images are saved in; null = the image's own directory.</summary>
    public string? AtrSave { get; private set; }

    public bool ShowHelp { get; private set; }
    public bool ShowVersion { get; private set; }

    public static Options Parse(string[] args)
    {
        var o = new Options();
        string? root = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? inlineValue = null;
            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Contains('='))
            {
                int eq = arg.IndexOf('=');
                inlineValue = arg[(eq + 1)..];
                arg = arg[..eq];
            }

            string Value()
            {
                if (inlineValue is not null) return inlineValue;
                if (i + 1 >= args.Length) throw new OptionsException($"Option {arg} requires a value.");
                return args[++i];
            }

            switch (arg)
            {
                case "-h": case "--help": o.ShowHelp = true; break;
                case "--version": o.ShowVersion = true; break;

                case "-p": case "--port": o.Port = ParseInt(arg, Value(), 1, 65535); break;
                case "--no-tcp": o.Tcp = false; break;
                case "--atr-plain": o.AtrInverse = false; break;
                case "-w": case "--write": o.Write = true; break;
                case "--allow-delete": o.AllowDelete = true; break;
                case "-a": case "--auth":
                {
                    string v = Value();
                    int colon = v.IndexOf(':');
                    if (colon <= 0) throw new OptionsException("--auth expects user:password.");
                    o.AuthUser = v[..colon];
                    o.AuthPassword = v[(colon + 1)..];
                    break;
                }

                case "--names":
                    o.Names = ParseEnum<NameMode>(arg, Value(), new() { ["long"] = NameMode.Long, ["83"] = NameMode.Short83 });
                    break;
                case "--case":
                    o.Case = ParseEnum<CaseMode>(arg, Value(), new() { ["upper"] = CaseMode.Upper, ["lower"] = CaseMode.Lower, ["keep"] = CaseMode.Keep });
                    break;
                case "--charset":
                    o.Charset = ParseEnum<NameCharset>(arg, Value(), new() { ["atascii"] = NameCharset.Atascii, ["ascii"] = NameCharset.Ascii, ["utf8"] = NameCharset.Utf8 });
                    break;
                case "--maxlen": o.MaxLen = ParseInt(arg, Value(), 1, 255); break;
                case "--show-hidden": o.ShowHidden = true; break;

                case "--max-sessions": o.MaxSessions = ParseInt(arg, Value(), 1, 1000); break;
                case "--timeout": o.TimeoutSeconds = ParseInt(arg, Value(), 10, 86400); break;

                case "-v": case "--verbose": o.Verbosity = 2; break;
                case "-q": case "--quiet": o.Verbosity = 0; break;
                case "--log-file": o.LogFile = Value(); break;

                case "--atr": o.Atr = true; break;
                case "--atr-name": o.AtrName = Value(); break;
                case "--atr-format":
                    o.AtrFormat = ParseEnum<AtrFormat>(arg, Value(), new() { ["auto"] = AtrFormat.Auto, ["dos2"] = AtrFormat.Dos2, ["mydos"] = AtrFormat.MyDos, ["sparta"] = AtrFormat.Sparta });
                    break;
                case "--atr-density":
                    o.AtrDensity = ParseEnum<AtrDensity>(arg, Value(), new() { ["auto"] = AtrDensity.Auto, ["sd"] = AtrDensity.Sd, ["ed"] = AtrDensity.Ed, ["dd"] = AtrDensity.Dd, ["512"] = AtrDensity.D512 });
                    break;
                case "--atr-filter": o.AtrFilter = Value(); break;
                case "--atr-write":
                    o.AtrWrite = ParseEnum<AtrWrite>(arg, Value(), new() { ["off"] = AtrWrite.Off, ["memory"] = AtrWrite.Memory, ["save"] = AtrWrite.Save });
                    break;
                case "--atr-save": o.AtrSave = Value(); break;

                default:
                    if (arg.Length > 1 && arg.StartsWith('-'))
                        throw new OptionsException($"Unknown option: {arg}");
                    if (root is not null)
                        throw new OptionsException($"Only one directory can be shared (got '{root}' and '{arg}').");
                    root = arg;
                    break;
            }
        }

        if (o.ShowHelp || o.ShowVersion) return o;

        if (root is null)
            throw new OptionsException("Missing directory to share (use '.' for the current directory).");
        if (o.AllowDelete && !o.Write)
            throw new OptionsException("--allow-delete requires --write.");
        if (o.MaxLen is not null && o.Names == NameMode.Short83)
            throw new OptionsException("--maxlen applies to long names; --names 83 is 8.3 already.");
        if (o.AtrDensity == AtrDensity.D512 && o.AtrFormat is AtrFormat.Dos2 or AtrFormat.MyDos)
            throw new OptionsException("--atr-density 512 needs --atr-format sparta (or auto).");
        if (o.AtrName is { } atrName && (atrName.Trim().Length == 0 || atrName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            atrName.Contains('/') || atrName is "." or ".."))
            throw new OptionsException($"--atr-name: not a valid file name: '{o.AtrName}'.");

        if (o.AtrSave is { } saveDir)
        {
            if (o.AtrWrite != AtrWrite.Save)
                throw new OptionsException("--atr-save needs --atr-write save.");
            o.AtrSave = Path.GetFullPath(saveDir);
            if (!Directory.Exists(o.AtrSave))
                throw new OptionsException($"--atr-save: no such directory: '{saveDir}'.");
        }

        o.RootDirectory = root;
        return o;
    }

    private static int ParseInt(string opt, string value, int min, int max)
    {
        if (!int.TryParse(value, out int n) || n < min || n > max)
            throw new OptionsException($"{opt}: expected a number {min}..{max}, got '{value}'.");
        return n;
    }

    private static T ParseEnum<T>(string opt, string value, Dictionary<string, T> map)
    {
        if (map.TryGetValue(value.ToLowerInvariant(), out var v)) return v;
        throw new OptionsException($"{opt}: expected one of {string.Join("|", map.Keys)}, got '{value}'.");
    }

    public const string HelpText = """
        Usage: fujishare [options] <directory>

        Shares <directory> ('.' = current directory) over TNFS for FujiNet clients.
        Press Ctrl+C to stop.

        Network:
          -p, --port N            UDP/TCP port (default 16384)
              --no-tcp            UDP only
              --max-sessions N    maximum concurrent clients (default 32)
              --timeout S         close idle sessions after S seconds (default 600)

        Access:
          -w, --write             allow writing files, creating directories, renaming
                                  (read-only by default)
              --allow-delete      also allow deleting files and directories and
                                  replacing files by renaming (needs --write)
          -a, --auth user:pass    require this user name and password at MOUNT

        Names (as clients see them; files on disk keep their names):
              --names long|83     long names, or 8.3 (default long)
              --case upper|lower|keep   letter case (default: upper with --names 83,
                                  keep otherwise)
              --charset atascii|ascii|utf8   characters in names (default atascii:
                                  accents dropped, characters an Atari shows as
                                  graphics or controls replaced; utf8: unchanged)
              --maxlen N          shorten longer names to N characters
              --show-hidden       list hidden files too

        Virtual ATR image:
              --atr               show in every directory a disk image of its files
              --atr-name NAME     one image name for every directory (default:
                                  the directory's name, GAMES.ATR in GAMES)
              --atr-format auto|dos2|mydos|sparta   file system (default auto: DOS 2
                                  if the files fit, otherwise SpartaDOS)
              --atr-density auto|sd|ed|dd|512       sector density (default auto)
              --atr-plain         image name in normal video on the Atari
                                  (default: inverse, with --charset atascii)
              --atr-filter "*.XEX;*.COM"            include only matching files
                                  (default: all but disk and cassette images,
                                  .ATR .ATX .XFD .DCM .PRO .CAS)
              --atr-write off|memory|save   writing to an image mounted R/W:
                                  off (default): refused; memory: kept in a copy in
                                  memory until it is unmounted, the files never
                                  change; save: as memory, and a changed image is
                                  also saved as an ATR file next to it
                                  (GAMES-20261212-153012.ATR)
              --atr-save DIR      with --atr-write save: save in DIR instead

        Logging:
          -v, --verbose           debug output
          -q, --quiet             warnings and errors only
              --log-file FILE     also append the log to FILE

          -h, --help              show this help
              --version           show version
        """;
}
