using System.Net;
using System.Security.Cryptography;
using System.Text;
using FujiShare.FileSystem;
using FujiShare.FileSystem.Atr;
using FujiShare.Protocol;

namespace FujiShare.Server;

/// <summary>A packet received from a client together with the way to answer it.</summary>
public sealed class IncomingMessage
{
    public required byte[] Data { get; init; }
    public required IPEndPoint Remote { get; init; }
    public required TransportKind Transport { get; init; }
    public int TcpConnectionId { get; init; }
    public required Func<byte[], Task> Send { get; init; }
}

/// <summary>Executes TNFS commands. Runs on a single thread, so session state needs no locking.</summary>
public sealed class CommandProcessor(Options options, PathResolver paths)
{
    private readonly SessionManager _sessions = new();
    private readonly VirtualAtr _atr = CreateVirtualAtr(options, paths);

    /// <summary>The --atr images; the path resolver learns their names so that clients can open them.</summary>
    private static VirtualAtr CreateVirtualAtr(Options options, PathResolver paths)
    {
        var atr = new VirtualAtr(options, paths);
        paths.VirtualName = atr.Enabled ? atr.NameFor : null;
        return atr;
    }

    public int ActiveSessions => _sessions.Count;

    /// <returns>The reply to send, or null to stay silent.</returns>
    public byte[]? Handle(IncomingMessage message)
    {
        if (message.Data.Length > TnfsConst.MaxMessageSize)
        {
            Log.Debug($"{message.Remote} oversized packet ignored ({message.Data.Length} B)");
            return null;
        }

        var request = TnfsRequest.TryParse(message.Data);
        if (request is null)
        {
            Log.Debug($"{message.Remote} short packet ignored ({message.Data.Length} B)");
            return null;
        }

        if (request.Command == (byte)TnfsCommand.Mount)
            return HandleMount(request, message);

        var session = _sessions.Get(request.SessionId);
        if (session is null)
        {
            // Retransmitted request for a session closed a moment ago (typically UMOUNT whose reply was lost).
            var closed = _sessions.GetRecentlyClosed(request.SessionId);
            if (closed is not null && closed.ClientAddress.Equals(message.Remote.Address) && closed.IsRetransmission(request))
            {
                Log.Debug($"{message.Remote} #{request.SessionId:X4} retransmitted {request.CommandName}, resending reply");
                return closed.LastReply;
            }
        }

        if (session is null || !session.ClientAddress.Equals(message.Remote.Address))
        {
            // Same status as tnfsd: on it FujiNet mounts again and repeats the request (e.g. after a server restart).
            Log.Request(message.Remote, request.SessionId, request.CommandName, "", TnfsStatus.EBADSESSION, "unknown session");
            return TnfsReply.Build(request.SessionId, request.Sequence, request.Command, TnfsStatus.EBADSESSION);
        }

        session.Touch();

        if (session.IsRetransmission(request))
        {
            Log.Debug($"{message.Remote} #{session.Id:X4} retransmitted {request.CommandName} (seq {request.Sequence}), resending reply");
            return session.LastReply;
        }

        byte[] reply = (TnfsCommand)request.Command switch
        {
            TnfsCommand.Umount => HandleUmount(request, session, message),
            TnfsCommand.OpenDirX => HandleOpenDirX(request, session, message),
            TnfsCommand.ReadDirX => HandleReadDirX(request, session, message),
            TnfsCommand.CloseDir => HandleCloseDir(request, session, message),
            TnfsCommand.TellDir => HandleTellDir(request, session, message),
            TnfsCommand.SeekDir => HandleSeekDir(request, session, message),
            TnfsCommand.Open => HandleOpen(request, session, message),
            TnfsCommand.Read => HandleRead(request, session, message),
            TnfsCommand.Write => HandleWrite(request, session, message),
            TnfsCommand.LSeek => HandleLSeek(request, session, message),
            TnfsCommand.Close => HandleClose(request, session, message),
            TnfsCommand.Stat => HandleStat(request, session, message),
            TnfsCommand.MkDir => HandleMkDir(request, session, message),
            TnfsCommand.RmDir => HandleRmDir(request, session, message),
            TnfsCommand.Unlink => HandleUnlink(request, session, message),
            TnfsCommand.Rename => HandleRename(request, session, message),
            TnfsCommand.OpenDir => HandleOpenDir(request, session, message),
            TnfsCommand.ReadDir => HandleReadDir(request, session, message),
            TnfsCommand.OpenOld => HandleOpenOld(request, session, message),
            TnfsCommand.Size or TnfsCommand.Free or TnfsCommand.SizeBytes or TnfsCommand.FreeBytes =>
                HandleSpace(request, session, message),
            _ => NotImplemented(request, session, message),
        };

        session.Remember(request, reply);
        return reply;
    }

    private byte[] HandleMount(TnfsRequest request, IncomingMessage message)
    {
        var reader = new PayloadReader(request.Payload);
        if (!reader.TryReadByte(out byte clientMinor) || !reader.TryReadByte(out byte clientMajor))
            return MountFailed(request, message, "", TnfsStatus.EINVAL, "malformed request");

        reader.TryReadCString(out string path);
        reader.TryReadCString(out string user);
        reader.TryReadCString(out string password);
        if (path.Length == 0) path = "/";

        var replay = _sessions.FindMountReplay(message.Remote, request.Sequence);
        if (replay?.LastReply is not null)
        {
            Log.Debug($"{message.Remote} retransmitted MOUNT, resending reply for #{replay.Id:X4}");
            return replay.LastReply;
        }

        string detail = $"\"{path}\"" + (user.Length > 0 ? $" user={user}" : "") + $" v{clientMajor}.{clientMinor}";

        if (options.AuthUser is not null &&
            !(SecureEquals(user, options.AuthUser) && SecureEquals(password, options.AuthPassword ?? "")))
            return MountFailed(request, message, detail, TnfsStatus.EACCES, "bad user name or password");

        if (_sessions.Count >= options.MaxSessions)
            return MountFailed(request, message, detail, TnfsStatus.EUSERS, $"limit of {options.MaxSessions} sessions reached");

        var status = paths.Resolve(paths.Root, path, out string fullPath);
        if (status != TnfsStatus.Success)
            return MountFailed(request, message, detail, status);
        if (!Directory.Exists(fullPath))
            return MountFailed(request, message, detail, File.Exists(fullPath) ? TnfsStatus.ENOTDIR : TnfsStatus.ENOENT);

        var session = _sessions.Create(message.Remote, message.Transport, message.TcpConnectionId,
            PathResolver.Normalize(path) ?? "/", fullPath, user.Length > 0 ? user : null);

        byte[] data =
        [
            TnfsConst.VersionMinor, TnfsConst.VersionMajor,
            (byte)(TnfsConst.RetryTimeMs & 0xFF), (byte)(TnfsConst.RetryTimeMs >> 8),
        ];
        var reply = TnfsReply.Build(session.Id, request.Sequence, request.Command, TnfsStatus.Success, data);
        session.Remember(request, reply);

        Log.Request(message.Remote, session.Id, "MOUNT", detail + $" {message.Transport.ToString().ToUpperInvariant()}",
            TnfsStatus.Success, $"{_sessions.Count} active");
        return reply;
    }

    private static byte[] MountFailed(TnfsRequest request, IncomingMessage message, string detail, TnfsStatus status, string? note = null)
    {
        Log.Request(message.Remote, 0, "MOUNT", detail, status, note);
        // On failure the server still reports its version, but no retry time.
        return TnfsReply.Build(0, request.Sequence, request.Command, status,
            [TnfsConst.VersionMinor, TnfsConst.VersionMajor]);
    }

    private byte[] HandleUmount(TnfsRequest request, Session session, IncomingMessage message)
    {
        _sessions.Close(session);
        Log.Request(message.Remote, session.Id, "UMOUNT", "", TnfsStatus.Success, $"{_sessions.Count} active");
        return TnfsReply.Build(session.Id, request.Sequence, request.Command, TnfsStatus.Success);
    }

    // ---- Directories ------------------------------------------------------------------------

    private byte[] HandleOpenDirX(TnfsRequest request, Session session, IncomingMessage message)
    {
        // diropt (1), sortopt (1), maxresults (2), pattern\0, path\0
        var reader = new PayloadReader(request.Payload);
        if (!reader.TryReadByte(out byte dirOpts) || !reader.TryReadByte(out byte sortOpts) ||
            !reader.TryReadUInt16(out ushort maxResults) || !reader.TryReadCString(out string pattern))
            return Reply(request, session, message, TnfsStatus.EINVAL, "", note: "malformed request");

        // Like tnfsd: with only one string after the header, it is the path and there is no pattern.
        if (!reader.TryReadCString(out string path))
            (path, pattern) = (pattern, "");
        if (path.Length == 0) path = "/";

        string detail = $"\"{path}\"" + (pattern.Length > 0 ? $" pattern=\"{pattern}\"" : "") +
                        $" opt={dirOpts:X2} sort={sortOpts:X2}" + (maxResults > 0 ? $" max={maxResults}" : "");
        if ((dirOpts & DirectoryListing.OptTraverse) != 0)
            Log.Debug("OPENDIRX: recursive listing (TRAVERSE) is not supported, listing one level");

        var status = paths.Resolve(session.MountFullPath, path, out string fullPath);
        if (status == TnfsStatus.Success && !Directory.Exists(fullPath))
            status = File.Exists(fullPath) ? TnfsStatus.ENOTDIR : TnfsStatus.ENOENT;
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);

        var options = new DirListOptions(dirOpts, sortOpts, maxResults, pattern.Length > 0 ? pattern : null);
        status = DirectoryListing.Load(fullPath, paths, options, out var entries,
            _atr.Enabled ? () => VirtualImageEntry(fullPath) : null, _atr.Enabled ? _atr.NameFor(fullPath) : null);
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);

        int handle = session.OpenDirectory(new DirHandle(path, entries));
        if (handle < 0)
            return Reply(request, session, message, TnfsStatus.EMFILE, detail,
                note: $"all {TnfsConst.MaxDirHandles} directory handles in use");

        // Reply: handle (1), number of entries (2)
        return Reply(request, session, message, TnfsStatus.Success, detail,
            [(byte)handle, (byte)(entries.Count & 0xFF), (byte)(entries.Count >> 8)],
            $"handle {handle}, {entries.Count} entries");
    }

    private byte[] HandleReadDirX(TnfsRequest request, Session session, IncomingMessage message)
    {
        // handle (1), count (1; 0 = as many as fit)
        if (request.Payload.Length != 2 || session.GetDirectory(request.Payload[0]) is not { } dir)
            return Reply(request, session, message, TnfsStatus.EBADF, HandleText(request));

        byte handle = request.Payload[0];
        int wanted = request.Payload[1];
        string detail = $"h{handle} pos {dir.Position}";
        if (dir.Position >= dir.Entries.Count)
            return Reply(request, session, message, TnfsStatus.EOF, detail);

        // Reply: count (1), status flags (1), position of the first entry (2), then per entry:
        // flags (1), size (4), mtime (4), ctime (4), name\0.
        var w = new PayloadWriter();
        w.WriteByte(0);
        w.WriteByte(0);
        w.WriteUInt16((ushort)dir.Position);
        int count = 0;
        while (dir.Position < dir.Entries.Count && (wanted == 0 || count < wanted))
        {
            var e = dir.Entries[dir.Position];
            byte[] name = EncodeName(e);
            if (13 + name.Length + 1 > w.Remaining) break;
            w.WriteByte(e.Flags);
            w.WriteUInt32(e.Size);
            w.WriteUInt32(e.MTime);
            w.WriteUInt32(e.CTime);
            w.WriteCString(name);
            dir.Position++;
            count++;
        }
        bool eof = dir.Position >= dir.Entries.Count;
        w.SetByteAt(0, (byte)count);
        w.SetByteAt(1, eof ? (byte)0x01 : (byte)0x00);
        return Reply(request, session, message, TnfsStatus.Success, detail, w.Data,
            $"{count} entries" + (eof ? ", end" : ""));
    }

    /// <summary>
    /// Old-style OPENDIR: path\0, reply handle (1). The handle is shared with OPENDIRX, so READDIR,
    /// TELLDIR, SEEKDIR and CLOSEDIR work on it. Like tnfsd, the list starts with "." and "..", and
    /// shows hidden entries (a client of this command has no way to ask for them).
    /// </summary>
    private byte[] HandleOpenDir(TnfsRequest request, Session session, IncomingMessage message)
    {
        var reader = new PayloadReader(request.Payload);
        if (!reader.TryReadCString(out string path))
            return Reply(request, session, message, TnfsStatus.EINVAL, "", note: "malformed request");
        if (path.Length == 0) path = "/";
        string detail = $"\"{path}\"";

        var status = paths.Resolve(session.MountFullPath, path, out string fullPath);
        if (status == TnfsStatus.Success && !Directory.Exists(fullPath))
            status = File.Exists(fullPath) ? TnfsStatus.ENOTDIR : TnfsStatus.ENOENT;
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);

        var listOptions = new DirListOptions(DirectoryListing.OptNoSkipHidden, 0, 0, null);
        status = DirectoryListing.Load(fullPath, paths, listOptions, out var entries,
            _atr.Enabled ? () => VirtualImageEntry(fullPath) : null, _atr.Enabled ? _atr.NameFor(fullPath) : null);
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);
        entries.InsertRange(0, [new DirEntry(".", true, 0, 0, 0), new DirEntry("..", true, 0, 0, 0)]);

        int handle = session.OpenDirectory(new DirHandle(path, entries));
        if (handle < 0)
            return Reply(request, session, message, TnfsStatus.EMFILE, detail,
                note: $"all {TnfsConst.MaxDirHandles} directory handles in use");
        return Reply(request, session, message, TnfsStatus.Success, detail, [(byte)handle],
            $"handle {handle}, {entries.Count} entries");
    }

    /// <summary>Old-style READDIR: handle (1), reply one name\0; EOF after the last.</summary>
    private byte[] HandleReadDir(TnfsRequest request, Session session, IncomingMessage message)
    {
        if (request.Payload.Length != 1 || session.GetDirectory(request.Payload[0]) is not { } dir)
            return Reply(request, session, message, TnfsStatus.EBADF, HandleText(request));
        string detail = $"h{request.Payload[0]} pos {dir.Position}";
        if (dir.Position >= dir.Entries.Count)
            return Reply(request, session, message, TnfsStatus.EOF, detail, level: 2);
        var w = new PayloadWriter();
        var entry = dir.Entries[dir.Position++];
        string name = entry.Name;
        w.WriteCString(EncodeName(entry));
        return Reply(request, session, message, TnfsStatus.Success, detail, w.Data, $"\"{name}\"", level: 2);
    }

    private static byte[] HandleCloseDir(TnfsRequest request, Session session, IncomingMessage message)
    {
        if (request.Payload.Length != 1 || session.GetDirectory(request.Payload[0]) is null)
            return Reply(request, session, message, TnfsStatus.EBADF, HandleText(request));
        session.CloseDirectory(request.Payload[0]);
        return Reply(request, session, message, TnfsStatus.Success, $"h{request.Payload[0]}");
    }

    private static byte[] HandleTellDir(TnfsRequest request, Session session, IncomingMessage message)
    {
        if (request.Payload.Length != 1 || session.GetDirectory(request.Payload[0]) is not { } dir)
            return Reply(request, session, message, TnfsStatus.EBADF, HandleText(request));
        uint pos = (uint)dir.Position;
        return Reply(request, session, message, TnfsStatus.Success, $"h{request.Payload[0]}",
            [(byte)pos, (byte)(pos >> 8), (byte)(pos >> 16), (byte)(pos >> 24)], $"pos {pos}");
    }

    private static byte[] HandleSeekDir(TnfsRequest request, Session session, IncomingMessage message)
    {
        // handle (1), position (4)
        var reader = new PayloadReader(request.Payload);
        if (!reader.TryReadByte(out byte handle) || !reader.TryReadUInt32(out uint pos) ||
            session.GetDirectory(handle) is not { } dir)
            return Reply(request, session, message, TnfsStatus.EBADF, HandleText(request));
        // A position past the end leaves the handle at the end: the next READDIRX answers EOF.
        dir.Position = (int)Math.Min(pos, (uint)dir.Entries.Count);
        return Reply(request, session, message, TnfsStatus.Success, $"h{handle} pos {pos}");
    }

    // ---- Files ------------------------------------------------------------------------------

    // OPEN flags (as in tnfsd tnfs_file.h)
    private const ushort OpenAccessMask = 0x0003; // 1 = read, 2 = write, 3 = read/write (0 counts as read)
    private const ushort OpenWriteOnly = 0x0002;
    private const ushort OpenReadWrite = 0x0003;
    private const ushort OpenAppend = 0x0008;
    private const ushort OpenCreate = 0x0100;
    private const ushort OpenTruncate = 0x0200;
    private const ushort OpenExclusive = 0x0400;

    private byte[] HandleOpen(TnfsRequest request, Session session, IncomingMessage message, byte[]? payload = null)
    {
        // flags (2), create mode (2), path\0
        var reader = new PayloadReader(payload ?? request.Payload);
        if (!reader.TryReadUInt16(out ushort flags) || !reader.TryReadUInt16(out ushort mode) ||
            !reader.TryReadCString(out string path) || path.Length == 0)
            return Reply(request, session, message, TnfsStatus.EINVAL, "", note: "malformed request");

        int access = flags & OpenAccessMask;
        bool canRead = access != OpenWriteOnly;
        bool canWrite = access is OpenWriteOnly or OpenReadWrite;
        bool create = (flags & OpenCreate) != 0;
        bool truncate = (flags & OpenTruncate) != 0;
        bool exclusive = (flags & OpenExclusive) != 0;
        bool append = (flags & OpenAppend) != 0;
        bool changesFile = canWrite || create || truncate;

        string detail = $"\"{path}\" {OpenFlagsText(flags)}";
        var status = paths.Resolve(session.MountFullPath, path, out string fullPath);
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);

        // A virtual image may be opened for writing with --atr-write (also without --write): writes stay in
        // its copy in memory.
        if (_atr.Enabled && _atr.ForPath(fullPath) is not null)
        {
            string? why = null;
            status = create && exclusive ? TnfsStatus.EEXIST
                   : canWrite && options.AtrWrite == AtrWrite.Off ? Refuse("the virtual disk image is read-only, see --atr-write")
                   : truncate || append ? Refuse("a virtual disk image cannot be truncated or appended to")
                   : session.OpenFileCount >= TnfsConst.MaxFileHandles ? TnfsStatus.EMFILE
                   : TnfsStatus.Success;
            if (status != TnfsStatus.Success)
                return Reply(request, session, message, status, detail, note: why);

            TnfsStatus Refuse(string reason)
            {
                why = reason;
                return TnfsStatus.EROFS;
            }
            var disk = _atr.Open(fullPath, canWrite, out string? error);
            if (disk is null)
                return Reply(request, session, message, error is null ? TnfsStatus.ENOENT : TnfsStatus.ENOMEM, detail, note: error);
            int h = session.OpenFile(new FileHandle(path, disk) { CanRead = canRead, CanWrite = canWrite });
            string writes = !canWrite ? ""
                : disk.SaveDirectory is null ? ", writes kept in memory only"
                : $", changes saved in {disk.SaveDirectory}";
            return Reply(request, session, message, TnfsStatus.Success, detail, [(byte)h],
                $"handle {h}, virtual image: {disk.Image.Description}, {disk.Length} B{writes}");
        }

        if (changesFile && !options.Write)
            return Reply(request, session, message, TnfsStatus.EROFS, detail, note: "read-only share, see --write");

        bool exists = File.Exists(fullPath);
        if (Directory.Exists(fullPath))
            status = TnfsStatus.EISDIR;
        else if (create && exclusive && exists)
            status = TnfsStatus.EEXIST;
        else if (!create && !exists)
            status = TnfsStatus.ENOENT;
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);

        if (session.OpenFileCount >= TnfsConst.MaxFileHandles)
            return Reply(request, session, message, TnfsStatus.EMFILE, detail,
                note: $"all {TnfsConst.MaxFileHandles} file handles in use");

        var fileMode = (create, truncate, exclusive) switch
        {
            (true, _, true) => FileMode.CreateNew,
            (true, true, _) => FileMode.Create,
            (true, false, _) => FileMode.OpenOrCreate,
            (false, true, _) => FileMode.Truncate,
            _ => FileMode.Open,
        };
        var fsOptions = new FileStreamOptions
        {
            Mode = fileMode,
            // Creating or truncating needs write access even when the client asked only to read (as POSIX allows).
            Access = changesFile ? (canRead ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read,
            // Others may keep using the file (an emulator, an editor): share everything.
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0, // unbuffered: every WRITE reaches the file before it is acknowledged
        };
        if (create && !OperatingSystem.IsWindows())
            fsOptions.UnixCreateMode = (UnixFileMode)(mode & 0x1FF); // permission bits; the umask still applies

        FileStream stream;
        try
        {
            stream = new FileStream(fullPath, fsOptions);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Reply(request, session, message, IoStatus(e), detail, note: e.Message);
        }

        var file = new FileHandle(path, stream) { CanRead = canRead, CanWrite = canWrite, Append = append };
        int handle = session.OpenFile(file);
        string created = create && !exists ? "created, " : truncate && exists ? "truncated, " : "";
        return Reply(request, session, message, TnfsStatus.Success, detail, [(byte)handle],
            $"handle {handle}, {created}{stream.Length} B");
    }

    /// <summary>
    /// Old-style OPEN (0x20): mode (1: 1 read, 2 write, 3 read/write), flags (1: 1 append, 2 create,
    /// 4 truncate, 8 exclusive), path\0. Translated to OPEN (0x29) as tnfsd does, with create
    /// permissions 0644. (tnfsd clears the mode instead of adding the append bit; here append works.)
    /// </summary>
    private byte[] HandleOpenOld(TnfsRequest request, Session session, IncomingMessage message)
    {
        var p = request.Payload;
        if (p.Length < 3)
            return Reply(request, session, message, TnfsStatus.EINVAL, "", note: "malformed request");
        int flags = (p[0] & 0x03) | ((p[1] & 0x01) != 0 ? OpenAppend : 0) | ((p[1] >> 1) << 8);
        var payload = new byte[p.Length + 2];
        payload[0] = (byte)flags;
        payload[1] = (byte)(flags >> 8);
        payload[2] = 0xA4; payload[3] = 0x01; // 0644
        p.AsSpan(2).CopyTo(payload.AsSpan(4));
        return HandleOpen(request, session, message, payload);
    }

    private static string OpenFlagsText(ushort flags)
    {
        var parts = new List<string>
        {
            (flags & OpenAccessMask) switch { OpenWriteOnly => "write", OpenReadWrite => "read/write", _ => "read" },
        };
        if ((flags & OpenCreate) != 0) parts.Add("create");
        if ((flags & OpenExclusive) != 0) parts.Add("excl");
        if ((flags & OpenTruncate) != 0) parts.Add("trunc");
        if ((flags & OpenAppend) != 0) parts.Add("append");
        return string.Join('+', parts);
    }

    private static byte[] HandleWrite(TnfsRequest request, Session session, IncomingMessage message)
    {
        // handle (1), size (2), data. Reply: bytes written (2).
        var reader = new PayloadReader(request.Payload);
        if (!reader.TryReadByte(out byte handle) || !reader.TryReadUInt16(out ushort size) ||
            session.GetFile(handle) is not { } file)
            return Reply(request, session, message, TnfsStatus.EBADF, HandleText(request));
        if (!file.CanWrite)
            return Reply(request, session, message, TnfsStatus.EBADF, $"h{handle}", note: "file not open for writing");

        var data = request.Payload.AsSpan(3);
        if (size != data.Length)
            return Reply(request, session, message, TnfsStatus.EINVAL, $"h{handle} {size} B",
                note: $"packet carries {data.Length} B");

        string detail;
        try
        {
            if (file.Append) file.Stream.Seek(0, SeekOrigin.End); // O_APPEND: every write goes to the end
            detail = $"h{handle} {size} B at {file.Stream.Position}";
            file.Stream.Write(data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Reply(request, session, message, IoStatus(e), $"h{handle} {size} B", note: e.Message);
        }

        file.BytesWritten += size;
        return Reply(request, session, message, TnfsStatus.Success, detail, [(byte)size, (byte)(size >> 8)],
            level: 2);
    }

    private static byte[] HandleRead(TnfsRequest request, Session session, IncomingMessage message)
    {
        // handle (1), size (2). Reply: size (2), data.
        var reader = new PayloadReader(request.Payload);
        if (!reader.TryReadByte(out byte handle) || !reader.TryReadUInt16(out ushort wanted) ||
            session.GetFile(handle) is not { } file)
            return Reply(request, session, message, TnfsStatus.EBADF, HandleText(request));
        if (!file.CanRead)
            return Reply(request, session, message, TnfsStatus.EBADF, $"h{handle}", note: "file not open for reading");

        long pos = file.Stream.Position;
        string detail = $"h{handle} {wanted} B at {pos}";
        int size = Math.Min((int)wanted, TnfsConst.MaxReadSize);
        var buf = new byte[2 + size];
        int read;
        try
        {
            read = file.Stream.Read(buf, 2, size);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Reply(request, session, message, IoStatus(e), detail, note: e.Message);
        }

        if (read == 0)
            return Reply(request, session, message, size == 0 ? TnfsStatus.Success : TnfsStatus.EOF, detail,
                [0, 0], level: 2);

        file.BytesRead += read;
        buf[0] = (byte)read;
        buf[1] = (byte)(read >> 8);
        return Reply(request, session, message, TnfsStatus.Success, detail, buf.AsSpan(0, 2 + read),
            $"{read} B", level: 2);
    }

    private static byte[] HandleLSeek(TnfsRequest request, Session session, IncomingMessage message)
    {
        // handle (1), whence (1: 0 set, 1 current, 2 end), offset (4, signed). Reply: new position (4).
        var reader = new PayloadReader(request.Payload);
        if (!reader.TryReadByte(out byte handle) || !reader.TryReadByte(out byte whence) ||
            !reader.TryReadUInt32(out uint rawOffset) || session.GetFile(handle) is not { } file)
            return Reply(request, session, message, TnfsStatus.EBADF, HandleText(request));

        int offset = unchecked((int)rawOffset);
        string detail = $"h{handle} {(whence switch { 1 => "cur", 2 => "end", _ => "set" })} {offset}";
        long target;
        try
        {
            // Like tnfsd, an unknown whence counts as SEEK_SET.
            long origin = whence switch { 1 => file.Stream.Position, 2 => file.Stream.Length, _ => 0 };
            target = origin + offset;
        }
        catch (IOException e)
        {
            return Reply(request, session, message, TnfsStatus.EIO, detail, note: e.Message);
        }

        // Seeking past the end is allowed (the next READ answers EOF), before the start is not.
        if (target < 0 || target > uint.MaxValue)
            return Reply(request, session, message, TnfsStatus.EINVAL, detail);

        file.Stream.Position = target;
        uint pos = (uint)target;
        return Reply(request, session, message, TnfsStatus.Success, detail,
            [(byte)pos, (byte)(pos >> 8), (byte)(pos >> 16), (byte)(pos >> 24)], $"pos {pos}", level: 2);
    }

    private static byte[] HandleClose(TnfsRequest request, Session session, IncomingMessage message)
    {
        if (request.Payload.Length != 1 || session.GetFile(request.Payload[0]) is not { } file)
            return Reply(request, session, message, TnfsStatus.EBADF, HandleText(request));
        session.CloseFile(request.Payload[0]);
        return Reply(request, session, message, TnfsStatus.Success, $"h{request.Payload[0]} \"{file.TnfsPath}\"",
            note: string.Join(", ", new[]
            {
                file.CanRead ? $"{file.BytesRead} B read" : null,
                file.CanWrite ? $"{file.BytesWritten} B written" : null,
            }.OfType<string>()));
    }

    private byte[] HandleStat(TnfsRequest request, Session session, IncomingMessage message)
    {
        // path\0. Reply: mode (2), uid (2), gid (2), size (4), atime (4), mtime (4), ctime (4).
        var reader = new PayloadReader(request.Payload);
        if (!reader.TryReadCString(out string path))
            return Reply(request, session, message, TnfsStatus.EINVAL, "", note: "malformed request");
        if (path.Length == 0) path = "/";
        string detail = $"\"{path}\"";

        var status = paths.Resolve(session.MountFullPath, path, out string fullPath);
        FileSystemInfo? info = null;
        if (status == TnfsStatus.Success)
        {
            info = Directory.Exists(fullPath) ? new DirectoryInfo(fullPath)
                 : File.Exists(fullPath) ? new FileInfo(fullPath)
                 : null;
            if (info is null && _atr.ForPath(fullPath) is { } image)
                return StatVirtual(request, session, message, detail, image);
            if (info is null) status = TnfsStatus.ENOENT;
        }
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail, level: status == TnfsStatus.ENOENT ? 2 : 1);

        try
        {
            bool isDir = info is DirectoryInfo;
            var w = new PayloadWriter();
            w.WriteUInt16(UnixMode(info!, isDir));
            w.WriteUInt16(0); // uid
            w.WriteUInt16(0); // gid
            w.WriteUInt32(isDir ? 0 : (uint)Math.Min(((FileInfo)info!).Length, uint.MaxValue));
            w.WriteUInt32(DirectoryListing.UnixTime(info!.LastAccessTimeUtc));
            w.WriteUInt32(DirectoryListing.UnixTime(info.LastWriteTimeUtc));
            w.WriteUInt32(DirectoryListing.UnixTime(info.CreationTimeUtc));
            return Reply(request, session, message, TnfsStatus.Success, detail, w.Data,
                isDir ? "directory" : $"{((FileInfo)info).Length} B");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Reply(request, session, message, IoStatus(e), detail, note: e.Message);
        }
    }

    /// <summary>POSIX st_mode: file type bits plus permissions (from the host on Unix, derived on Windows).</summary>
    private static ushort UnixMode(FileSystemInfo info, bool isDir)
    {
        const ushort IfDir = 0x4000, IfReg = 0x8000;
        int perms;
        if (OperatingSystem.IsWindows())
            perms = isDir ? 0x1ED /* 0755 */ : (info.Attributes & FileAttributes.ReadOnly) != 0 ? 0x124 /* 0444 */ : 0x1A4 /* 0644 */;
        else
            perms = (int)info.UnixFileMode & 0xFFF;
        return (ushort)((isDir ? IfDir : IfReg) | perms);
    }

    /// <summary>
    /// SIZE / FREE: size and free space of the file system holding the share, in kilobytes (uint32);
    /// SIZE_BYTES / FREE_BYTES the same in bytes (uint64). Free space is what this user may use.
    /// </summary>
    private byte[] HandleSpace(TnfsRequest request, Session session, IncomingMessage message)
    {
        var command = (TnfsCommand)request.Command;
        bool bytes = command is TnfsCommand.SizeBytes or TnfsCommand.FreeBytes;
        bool free = command is TnfsCommand.Free or TnfsCommand.FreeBytes;
        ulong value;
        try
        {
            // The drive whose root is the longest prefix of the share (on Unix: the mount point).
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var drive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && paths.Root.StartsWith(d.RootDirectory.FullName, cmp))
                .MaxBy(d => d.RootDirectory.FullName.Length);
            if (drive is null)
                return Reply(request, session, message, TnfsStatus.EIO, "", note: "file system not found");
            value = (ulong)(free ? drive.AvailableFreeSpace : drive.TotalSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Reply(request, session, message, IoStatus(e), "", note: e.Message);
        }

        var w = new PayloadWriter();
        if (bytes)
        {
            w.WriteUInt32((uint)value);
            w.WriteUInt32((uint)(value >> 32));
        }
        else
            w.WriteUInt32((uint)Math.Min(value / 1024, uint.MaxValue));
        return Reply(request, session, message, TnfsStatus.Success, "", w.Data, $"{value / (1024 * 1024)} MB");
    }

    // ---- Virtual disk image (--atr) ----------------------------------------------------------

    private DirEntry? VirtualImageEntry(string directory)
    {
        var image = _atr.ForDirectory(directory);
        if (image is null) return null;
        uint time = DirectoryListing.UnixTime(image.MTimeUtc);
        return new DirEntry(_atr.NameFor(directory), false, (uint)image.Length, time, time) { IsVirtual = true };
    }

    /// <summary>
    /// A listed name as sent. With --charset atascii the --atr image's name, without its extension, is in
    /// inverse video, so it stands out on the Atari; the extension stays plain because FujiNet tells disk
    /// types by it. An inverse character goes out as its screen code + 0x80, which is how FujiNet CONFIG
    /// shows it; a client sends the name back as listed, and the ATASCII decoding turns such bytes back
    /// into the characters, so the inverse name opens the image like the plain one.
    /// </summary>
    private byte[] EncodeName(DirEntry entry)
    {
        byte[] bytes = TnfsText.Encoding.GetBytes(entry.Name);
        if (entry.IsVirtual && options.AtrInverse && options.Charset == NameCharset.Atascii)
        {
            int dot = entry.Name.LastIndexOf('.');
            int end = dot > 0 ? dot : bytes.Length;
            for (int i = 0; i < end; i++)
                bytes[i] = (byte)(TnfsText.AtasciiToScreen(bytes[i]) | 0x80);
        }
        return bytes;
    }

    private static byte[] StatVirtual(TnfsRequest request, Session session, IncomingMessage message, string detail, AtrImage image)
    {
        uint time = DirectoryListing.UnixTime(image.MTimeUtc);
        var w = new PayloadWriter();
        w.WriteUInt16(0x8000 | 0x124); // regular file, r--r--r--
        w.WriteUInt16(0);
        w.WriteUInt16(0);
        w.WriteUInt32((uint)image.Length);
        w.WriteUInt32(time);
        w.WriteUInt32(time);
        w.WriteUInt32(time);
        return Reply(request, session, message, TnfsStatus.Success, detail, w.Data, $"virtual image, {image.Length} B");
    }

    private static TnfsStatus IoStatus(Exception e)
    {
        switch (e)
        {
            case FileNotFoundException or DirectoryNotFoundException: return TnfsStatus.ENOENT;
            case UnauthorizedAccessException: return TnfsStatus.EACCES;
            case PathTooLongException: return TnfsStatus.ENAMETOOLONG;
        }
        // Windows puts the Win32 error in the low word of HResult; on Unix .NET reports the errno.
        int code = e.HResult & 0xFFFF;
        if (OperatingSystem.IsWindows())
            return code switch
            {
                0x27 or 0x70 => TnfsStatus.ENOSPC,  // ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL
                0x20 or 0x21 => TnfsStatus.EBUSY,   // sharing / lock violation
                0x50 or 0xB7 => TnfsStatus.EEXIST,  // ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS
                0x13 => TnfsStatus.EROFS,           // ERROR_WRITE_PROTECT
                0x91 => TnfsStatus.ENOTEMPTY,       // ERROR_DIR_NOT_EMPTY
                _ => TnfsStatus.EIO,
            };
        return code switch
        {
            28 => TnfsStatus.ENOSPC,
            16 => TnfsStatus.EBUSY,
            17 => TnfsStatus.EEXIST,
            30 => TnfsStatus.EROFS,
            27 => TnfsStatus.EFBIG,
            39 or 66 => TnfsStatus.ENOTEMPTY, // Linux, macOS
            _ => TnfsStatus.EIO,
        };
    }

    // ---- Changing the directory tree ---------------------------------------------------------

    /// <summary>Null if allowed, otherwise the status to answer: EROFS without --write, EACCES without --allow-delete.</summary>
    private (TnfsStatus Status, string Note)? Forbidden(bool deletes) =>
        !options.Write ? (TnfsStatus.EROFS, "read-only share, see --write")
        : deletes && !options.AllowDelete ? (TnfsStatus.EACCES, "deleting is not allowed, see --allow-delete")
        : null;

    private byte[] HandleMkDir(TnfsRequest request, Session session, IncomingMessage message)
    {
        if (!TryReadPath(request, out string path))
            return Reply(request, session, message, TnfsStatus.EINVAL, "", note: "malformed request");
        string detail = $"\"{path}\"";
        if (Forbidden(deletes: false) is var (deny, why))
            return Reply(request, session, message, deny, detail, note: why);

        var status = paths.ResolveEntry(session.MountFullPath, path, out string entry, out bool exists);
        if (status == TnfsStatus.Success && exists)
            status = TnfsStatus.EEXIST;
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);

        try
        {
            Directory.CreateDirectory(entry);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Reply(request, session, message, IoStatus(e), detail, note: e.Message);
        }
        return Reply(request, session, message, TnfsStatus.Success, detail);
    }

    private byte[] HandleRmDir(TnfsRequest request, Session session, IncomingMessage message)
    {
        if (!TryReadPath(request, out string path))
            return Reply(request, session, message, TnfsStatus.EINVAL, "", note: "malformed request");
        string detail = $"\"{path}\"";
        if (Forbidden(deletes: true) is var (deny, why))
            return Reply(request, session, message, deny, detail, note: why);

        var status = paths.ResolveEntry(session.MountFullPath, path, out string entry, out bool exists);
        bool isLink = exists && PathResolver.IsLinkEntry(entry);
        if (status == TnfsStatus.Success)
            status = !exists ? TnfsStatus.ENOENT
                   : !Directory.Exists(entry) ? TnfsStatus.ENOTDIR
                   // A link to a directory is removed as a link; its target's contents are not looked at.
                   : !isLink && Directory.EnumerateFileSystemEntries(entry).Any() ? TnfsStatus.ENOTEMPTY
                   : TnfsStatus.Success;
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);

        try
        {
            Directory.Delete(entry, recursive: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Reply(request, session, message, IoStatus(e), detail, note: e.Message);
        }
        return Reply(request, session, message, TnfsStatus.Success, detail, note: isLink ? "link removed" : null);
    }

    private byte[] HandleUnlink(TnfsRequest request, Session session, IncomingMessage message)
    {
        if (!TryReadPath(request, out string path))
            return Reply(request, session, message, TnfsStatus.EINVAL, "", note: "malformed request");
        string detail = $"\"{path}\"";
        if (Forbidden(deletes: true) is var (deny, why))
            return Reply(request, session, message, deny, detail, note: why);

        var status = paths.ResolveEntry(session.MountFullPath, path, out string entry, out bool exists);
        bool isLink = exists && PathResolver.IsLinkEntry(entry);
        if (status == TnfsStatus.Success)
            status = !exists ? TnfsStatus.ENOENT
                   : Directory.Exists(entry) && !isLink ? TnfsStatus.EISDIR
                   : TnfsStatus.Success;
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);

        try
        {
            // A link is deleted as a link, whatever it points to.
            if (isLink && Directory.Exists(entry)) Directory.Delete(entry);
            else File.Delete(entry);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Reply(request, session, message, IoStatus(e), detail, note: e.Message);
        }
        return Reply(request, session, message, TnfsStatus.Success, detail, note: isLink ? "link removed" : null);
    }

    private byte[] HandleRename(TnfsRequest request, Session session, IncomingMessage message)
    {
        // from\0, to\0
        var reader = new PayloadReader(request.Payload);
        if (!reader.TryReadCString(out string from) || !reader.TryReadCString(out string to) ||
            from.Length == 0 || to.Length == 0)
            return Reply(request, session, message, TnfsStatus.EINVAL, "", note: "malformed request");
        string detail = $"\"{from}\" -> \"{to}\"";
        if (Forbidden(deletes: false) is var (deny, why))
            return Reply(request, session, message, deny, detail, note: why);

        var status = paths.ResolveEntry(session.MountFullPath, from, out string src, out bool srcExists);
        if (status == TnfsStatus.Success && !srcExists)
            status = TnfsStatus.ENOENT;
        string dst = "";
        bool dstExists = false;
        if (status == TnfsStatus.Success)
            status = paths.ResolveEntry(session.MountFullPath, to, out dst, out dstExists);
        if (status != TnfsStatus.Success)
            return Reply(request, session, message, status, detail);

        bool srcIsDir = Directory.Exists(src) && !PathResolver.IsLinkEntry(src);
        // On a case-insensitive file system "game.atr" -> "GAME.ATR" finds the source as the target: a case change.
        bool sameEntry = string.Equals(src, dst, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        string newName = Path.GetFileName(PathResolver.Normalize(to)!);
        if (sameEntry)
        {
            dst = Path.Combine(Path.GetDirectoryName(src)!, newName);
            if (string.Equals(src, dst, StringComparison.Ordinal))
                return Reply(request, session, message, TnfsStatus.Success, detail, note: "same name");
        }
        else if (dstExists)
        {
            bool dstIsDir = Directory.Exists(dst) && !PathResolver.IsLinkEntry(dst);
            if (srcIsDir || dstIsDir)
                return Reply(request, session, message, srcIsDir && !dstIsDir ? TnfsStatus.ENOTDIR
                    : !srcIsDir ? TnfsStatus.EISDIR : TnfsStatus.EEXIST, detail);
            if (!options.AllowDelete)
                return Reply(request, session, message, TnfsStatus.EEXIST, detail,
                    note: "replacing a file deletes it, see --allow-delete");
        }

        // A directory cannot move into itself.
        if (srcIsDir && dst.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return Reply(request, session, message, TnfsStatus.EINVAL, detail, note: "a directory cannot move into itself");

        try
        {
            if (Directory.Exists(src)) Directory.Move(src, dst);
            else File.Move(src, dst, overwrite: dstExists && !sameEntry);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Reply(request, session, message, IoStatus(e), detail, note: e.Message);
        }
        return Reply(request, session, message, TnfsStatus.Success, detail,
            note: dstExists && !sameEntry ? "replaced the existing file" : null);
    }

    private static bool TryReadPath(TnfsRequest request, out string path)
    {
        var reader = new PayloadReader(request.Payload);
        return reader.TryReadCString(out path) && path.Length > 0;
    }

    private static string HandleText(TnfsRequest request) =>
        request.Payload.Length > 0 ? $"h{request.Payload[0]}" : "";

    /// <param name="level">Log level of a successful request: 1 = normal, 2 = only with -v (busy commands).</param>
    private static byte[] Reply(TnfsRequest request, Session session, IncomingMessage message, TnfsStatus status,
                                string detail, ReadOnlySpan<byte> data = default, string? note = null, int level = 1)
    {
        Log.Request(message.Remote, session.Id, request.CommandName, detail, status, note,
            status is TnfsStatus.Success or TnfsStatus.EOF ? level : 1);
        return TnfsReply.Build(session.Id, request.Sequence, request.Command, status,
            status == TnfsStatus.Success ? data : default);
    }

    private static byte[] NotImplemented(TnfsRequest request, Session session, IncomingMessage message)
    {
        Log.Request(message.Remote, session.Id, request.CommandName, "", TnfsStatus.ENOSYS, "not implemented yet");
        return TnfsReply.Build(session.Id, request.Sequence, request.Command, TnfsStatus.ENOSYS);
    }

    /// <summary>Time without writes after which a changed virtual image is saved (--atr-write save).</summary>
    private static readonly TimeSpan AtrSaveDelay = TimeSpan.FromSeconds(3);

    public void ExpireSessions()
    {
        foreach (var s in _sessions.Active)
            foreach (var f in s.Files)
                if (f?.Stream is AtrDisk disk)
                    disk.SaveIfIdle(AtrSaveDelay);

        foreach (var s in _sessions.ExpireIdle(TimeSpan.FromSeconds(options.TimeoutSeconds)))
            Log.Info($"{s.ClientAddress,-15} #{s.Id:X4} session expired after {options.TimeoutSeconds} s of inactivity");
    }

    public void CloseTcpSessions(int connectionId)
    {
        foreach (var s in _sessions.ByTcpConnection(connectionId))
        {
            _sessions.Close(s);
            Log.Info($"{s.ClientAddress,-15} #{s.Id:X4} session closed (TCP connection ended)");
        }
    }

    public void CloseAll()
    {
        foreach (var s in _sessions.Active.ToList()) _sessions.Close(s);
    }

    private static bool SecureEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
