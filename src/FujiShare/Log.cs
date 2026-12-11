using System.Net;
using FujiShare.Protocol;

namespace FujiShare;

/// <summary>Thread-safe console logger with colours and an optional log file.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _file;

    /// <summary>0 = warnings/errors, 1 = + requests and info, 2 = + debug.</summary>
    public static int Verbosity { get; set; } = 1;

    public static void OpenFile(string path)
    {
        _file = new StreamWriter(path, append: true) { AutoFlush = true };
    }

    public static void CloseFile()
    {
        lock (Gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }

    public static void Info(string message) => Write(1, null, message);
    public static void Debug(string message) => Write(2, ConsoleColor.DarkGray, message);
    public static void Warn(string message) => Write(0, ConsoleColor.Yellow, message);
    public static void Error(string message) => Write(0, ConsoleColor.Red, message);

    /// <summary>One line per TNFS request: time, client, session, command, details, result.</summary>
    /// <param name="level">1 = shown normally, 2 = only with -v.</param>
    public static void Request(IPEndPoint client, ushort session, string command, string detail, TnfsStatus status,
                               string? note = null, int level = 1)
    {
        string result = status == TnfsStatus.Success ? "OK" : status.ToString();
        string text = $"{client.Address,-15} #{session:X4} {command,-8}" + (detail.Length > 0 ? $" {detail}" : "") + $" -> {result}";
        if (note is not null) text += $" ({note})";
        // EOF is the normal end of a listing or a file, not an error.
        bool error = status is not (TnfsStatus.Success or TnfsStatus.EOF);
        Write(level, error ? ConsoleColor.Red : level >= 2 ? ConsoleColor.DarkGray : null, text);
    }

    private static void Write(int level, ConsoleColor? color, string message)
    {
        if (level > Verbosity) return;
        string line = $"{DateTime.Now:HH:mm:ss} {message}";
        lock (Gate)
        {
            if (color is { } c)
            {
                Console.ForegroundColor = c;
                Console.WriteLine(line);
                Console.ResetColor();
            }
            else
            {
                Console.WriteLine(line);
            }
            _file?.WriteLine(line);
        }
    }
}
