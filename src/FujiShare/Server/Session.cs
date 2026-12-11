using System.Net;
using FujiShare.FileSystem;
using FujiShare.Protocol;

namespace FujiShare.Server;

public enum TransportKind { Udp, Tcp }

/// <summary>State of one mounted client.</summary>
public sealed class Session
{
    public required ushort Id { get; init; }
    public required IPEndPoint RemoteEndPoint { get; init; }
    public required TransportKind Transport { get; init; }
    public int TcpConnectionId { get; init; }
    /// <summary>Normalised TNFS mount path, e.g. "/" or "/GAMES".</summary>
    public required string MountPath { get; init; }
    /// <summary>Host directory the mount path resolves to.</summary>
    public required string MountFullPath { get; init; }
    public string? User { get; init; }

    public DateTime Created { get; } = DateTime.UtcNow;
    public DateTime LastActivity { get; private set; } = DateTime.UtcNow;
    public DateTime? ClosedAt { get; set; }

    // Last request/reply, used to answer retransmitted packets without re-executing them.
    public byte? LastSequence { get; private set; }
    public byte LastCommand { get; private set; }
    public byte[]? LastReply { get; private set; }

    /// <summary>Open files, indexed by the handle number sent to the client.</summary>
    public FileHandle?[] Files { get; } = new FileHandle?[TnfsConst.MaxFileHandles];

    /// <returns>The new handle number, or -1 if all handles are in use.</returns>
    public int OpenFile(FileHandle file)
    {
        int slot = Array.IndexOf(Files, null);
        if (slot >= 0) Files[slot] = file;
        return slot;
    }

    public FileHandle? GetFile(byte handle) => handle < Files.Length ? Files[handle] : null;

    public void CloseFile(byte handle)
    {
        Files[handle]?.Stream.Dispose();
        Files[handle] = null;
    }

    /// <summary>Open directories, indexed by the handle number sent to the client.</summary>
    public DirHandle?[] Directories { get; } = new DirHandle?[TnfsConst.MaxDirHandles];

    /// <returns>The new handle number, or -1 if all handles are in use.</returns>
    public int OpenDirectory(DirHandle dir)
    {
        int slot = Array.IndexOf(Directories, null);
        if (slot >= 0) Directories[slot] = dir;
        return slot;
    }

    public DirHandle? GetDirectory(byte handle) => handle < Directories.Length ? Directories[handle] : null;

    public void CloseDirectory(byte handle) => Directories[handle] = null;

    public void CloseAllHandles()
    {
        for (byte i = 0; i < Files.Length; i++) CloseFile(i);
        Array.Clear(Directories);
    }

    public int OpenFileCount => Files.Count(f => f is not null);

    public IPAddress ClientAddress => RemoteEndPoint.Address;

    public void Touch() => LastActivity = DateTime.UtcNow;

    public bool IsRetransmission(TnfsRequest request) =>
        LastReply is not null && LastSequence == request.Sequence && LastCommand == request.Command;

    public void Remember(TnfsRequest request, byte[] reply)
    {
        LastSequence = request.Sequence;
        LastCommand = request.Command;
        LastReply = reply;
    }
}

/// <summary>An open file. The stream's position is the TNFS file position.</summary>
public sealed class FileHandle(string tnfsPath, Stream stream)
{
    public string TnfsPath { get; } = tnfsPath;
    /// <summary>A host file, or a virtual disk image (--atr).</summary>
    public Stream Stream { get; } = stream;
    public bool CanRead { get; init; } = true;
    public bool CanWrite { get; init; }
    /// <summary>O_APPEND: every WRITE goes to the end of the file.</summary>
    public bool Append { get; init; }
    public long BytesRead { get; set; }
    public long BytesWritten { get; set; }
}

/// <summary>An open directory: a snapshot of its entries taken at OPENDIRX, and the read position.</summary>
public sealed class DirHandle(string tnfsPath, List<DirEntry> entries)
{
    public string TnfsPath { get; } = tnfsPath;
    public List<DirEntry> Entries { get; } = entries;
    /// <summary>Index of the next entry to return (as TELLDIR reports it).</summary>
    public int Position { get; set; }
}
