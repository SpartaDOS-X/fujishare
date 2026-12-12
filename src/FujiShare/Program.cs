using System.Net.Sockets;
using System.Reflection;
using FujiShare;
using FujiShare.FileSystem;
using FujiShare.Protocol;
using FujiShare.Server;

string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

Options options;
try
{
    options = Options.Parse(args);
}
catch (OptionsException ex)
{
    Console.Error.WriteLine($"fujishare: {ex.Message}");
    Console.Error.WriteLine("Try 'fujishare --help'.");
    return 2;
}

if (options.ShowHelp)
{
    Console.WriteLine($"fujishare {version} - TNFS server for FujiNet");
    Console.WriteLine();
    Console.WriteLine(Options.HelpText);
    return 0;
}
if (options.ShowVersion)
{
    Console.WriteLine($"fujishare {version}");
    return 0;
}

Log.Verbosity = options.Verbosity;
if (options.LogFile is not null)
{
    try { Log.OpenFile(options.LogFile); }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"fujishare: cannot open log file: {ex.Message}");
        return 1;
    }
}

PathResolver paths;
try
{
    paths = new PathResolver(options.RootDirectory);
}
catch (Exception ex)
{
    Log.Error($"Cannot share '{options.RootDirectory}': {ex.Message}");
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested) return; // second Ctrl+C: let the process terminate
    e.Cancel = true;
    Log.Info("Stopping...");
    cts.Cancel();
};

Log.Info($"fujishare {version}");
Log.Info($"Sharing  {paths.Root}");
Log.Info($"Port     {options.Port} ({(options.Tcp ? "UDP + TCP" : "UDP only")}), all interfaces");
// What to enter as the host name in a FujiNet host slot (with ":port" only if the port is not the default).
string portSuffix = options.Port == 16384 ? "" : $":{options.Port}";
var addresses = NetworkInfo.LocalAddresses();
if (addresses.Count == 0)
    Log.Warn("No network address found: only this computer can connect (localhost).");
for (int i = 0; i < addresses.Count; i++)
{
    var a = addresses[i];
    Log.Info($"{(i == 0 ? "FujiNet  " : "         ")}{a.Ip}{portSuffix}  ({a.Interface}{(a.HasGateway ? "" : ", no gateway")})");
}
Log.Info($"Access   {(options.Write ? (options.AllowDelete ? "read/write/delete" : "read/write") : "read-only")}" +
         $"{(options.AuthUser is not null ? $", login required (user '{options.AuthUser}')" : ", no login")}");
if (options.Write && options.AuthUser is null)
    Log.Warn("Writing is allowed without a login: anyone who can reach this port can change files here (see --auth).");
if (options.Atr)
    Log.Info($"Image    {options.AtrName ?? "<directory name>.ATR"} in every directory ({options.AtrFormat.ToString().ToLowerInvariant()}, " +
             $"{options.AtrDensity.ToString().ToLowerInvariant().Replace("d512", "512")}" +
             $"{(options.AtrFilter is not null ? $", files {options.AtrFilter}" : "")}); " +
             options.AtrWrite switch
             {
                 AtrWrite.Memory => "writable, changes kept in memory only",
                 AtrWrite.Save => $"writable, changes saved as ATR files in {options.AtrSave ?? "the image's folder"}",
                 _ => "read-only (see --atr-write)",
             });
var names = new NameMapper(options);
paths.Names = names;
TnfsText.Configure(options.Charset);
Log.Info($"Names    {(options.Names == NameMode.Short83 ? "8.3" : "long")}, " +
         $"case {options.EffectiveCase.ToString().ToLowerInvariant()}, {options.Charset.ToString().ToLowerInvariant()}" +
         $"{(options.MaxLen is int m && options.Names == NameMode.Long ? $", at most {m} characters" : "")}" +
         $"{(options.ShowHidden ? ", hidden files listed" : "")}");
Log.Info("Press Ctrl+C to stop.");

var processor = new CommandProcessor(options, paths);
var server = new TnfsServer(options, processor);
try
{
    await server.RunAsync(cts.Token);
}
catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
{
    Log.Error($"Port {options.Port} is already in use (is another TNFS server running?).");
    return 1;
}
catch (SocketException ex)
{
    Log.Error($"Network error: {ex.Message}");
    return 1;
}
finally
{
    Log.CloseFile();
}

Log.Info("Stopped.");
return 0;
