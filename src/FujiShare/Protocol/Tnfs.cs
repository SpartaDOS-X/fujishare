using System.Buffers.Binary;
using System.Text;

namespace FujiShare.Protocol;

public static class TnfsConst
{
    public const int DefaultPort = 16384;
    public const int HeaderSize = 4;          // session id (2, LE), sequence (1), command (1)
    public const int MaxMessageSize = 532;    // header + status + up to 512 bytes of data + slack
    public const byte VersionMajor = 1;
    public const byte VersionMinor = 2;
    public const int MaxReplyData = MaxMessageSize - HeaderSize - 1; // 527: what fits after header and status
    public const int MaxDirHandles = 8;       // per session, as in tnfsd
    public const int MaxFileHandles = 16;     // per session, as in tnfsd
    public const int MaxReadSize = 512;       // largest READ reply, as in tnfsd (MAX_IOSZ)
    public const ushort RetryTimeMs = 1000;   // minimum retry time announced in the MOUNT reply
}

public enum TnfsCommand : byte
{
    Mount = 0x00, Umount = 0x01,
    OpenDir = 0x10, ReadDir = 0x11, CloseDir = 0x12, MkDir = 0x13, RmDir = 0x14,
    TellDir = 0x15, SeekDir = 0x16, OpenDirX = 0x17, ReadDirX = 0x18,
    OpenOld = 0x20, Read = 0x21, Write = 0x22, Close = 0x23, Stat = 0x24, LSeek = 0x25,
    Unlink = 0x26, ChMod = 0x27, Rename = 0x28, Open = 0x29,
    Size = 0x30, Free = 0x31, SizeBytes = 0x32, FreeBytes = 0x33,
}

/// <summary>TNFS status codes (errno-like). 0 = success.</summary>
public enum TnfsStatus : byte
{
    Success = 0x00, EPERM, ENOENT, EIO, ENXIO, E2BIG, EBADF, EAGAIN, ENOMEM, EACCES,
    EBUSY, EEXIST, ENOTDIR, EISDIR, EINVAL, ENFILE, EMFILE, EFBIG, ENOSPC, ESPIPE,
    EROFS, ENAMETOOLONG, ENOSYS, ENOTEMPTY, ELOOP, ENODATA, ENOSTR, EPROTO, EBADFD,
    EUSERS, ENOBUFS, EALREADY, ESTALE, EOF,
    /// <summary>Unknown or expired session (tnfsd TNFS_EBADSESSION). FujiNet answers it by mounting again.</summary>
    EBADSESSION = 0xFF,
}

public sealed class TnfsRequest
{
    public ushort SessionId { get; private init; }
    public byte Sequence { get; private init; }
    public byte Command { get; private init; }
    public byte[] Payload { get; private init; } = [];

    public string CommandName =>
        Enum.IsDefined((TnfsCommand)Command) ? ((TnfsCommand)Command).ToString().ToUpperInvariant() : $"CMD_{Command:X2}";

    public static TnfsRequest? TryParse(ReadOnlySpan<byte> data)
    {
        if (data.Length < TnfsConst.HeaderSize) return null;
        return new TnfsRequest
        {
            SessionId = BinaryPrimitives.ReadUInt16LittleEndian(data),
            Sequence = data[2],
            Command = data[3],
            Payload = data[TnfsConst.HeaderSize..].ToArray(),
        };
    }
}

public static class TnfsReply
{
    public static byte[] Build(ushort session, byte sequence, byte command, TnfsStatus status, ReadOnlySpan<byte> data = default)
    {
        var buf = new byte[TnfsConst.HeaderSize + 1 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, session);
        buf[2] = sequence;
        buf[3] = command;
        buf[4] = (byte)status;
        data.CopyTo(buf.AsSpan(5));
        return buf;
    }
}

/// <summary>Encoding of names and paths on the wire.</summary>
public static class TnfsText
{
    /// <summary>
    /// How names travel. utf8: UTF-8 both ways (as tnfsd passes Linux names). ascii / atascii: one
    /// byte per character; the name mapper sends only printable ASCII then. Received bytes: ascii
    /// reads them as Latin-1, atascii drops bit 7 (inverse video shows the same character).
    /// </summary>
    public static Encoding Encoding { get; private set; } = new UTF8Encoding(false);

    public static void Configure(NameCharset charset) => Encoding = charset switch
    {
        NameCharset.Utf8 => new UTF8Encoding(false),
        NameCharset.Ascii => Encoding.Latin1,
        _ => new AtasciiEncoding(),
    };

    /// <summary>
    /// An ATASCII character (0x00-0x7F) as an Atari screen code ("internal" code): what goes into screen memory.
    /// FujiNet CONFIG converts name bytes below 0x80 from ATASCII to screen codes and puts bytes from 0x80 up on
    /// the screen unchanged, so an inverse character is sent as its screen code + 0x80.
    /// </summary>
    public static byte AtasciiToScreen(byte c) => c switch
    {
        < 0x20 => (byte)(c + 0x40),
        < 0x60 => (byte)(c - 0x20),
        _ => c,
    };

    /// <summary>The ATASCII character of a screen code (0x00-0x7F); the reverse of <see cref="AtasciiToScreen"/>.</summary>
    public static byte ScreenToAtascii(byte s) => s switch
    {
        < 0x40 => (byte)(s + 0x20),
        < 0x60 => (byte)(s - 0x40),
        _ => s,
    };

    private sealed class AtasciiEncoding : Encoding
    {
        public override int GetByteCount(char[] chars, int index, int count) => count;
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
        {
            for (int i = 0; i < charCount; i++)
            {
                char c = chars[charIndex + i];
                bytes[byteIndex + i] = c < 0x80 ? (byte)c : (byte)'_';
            }
            return charCount;
        }
        public override int GetCharCount(byte[] bytes, int index, int count) => count;
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            for (int i = 0; i < byteCount; i++)
            {
                byte b = bytes[byteIndex + i];
                chars[charIndex + i] = b < 0x80 ? (char)b : (char)TnfsText.ScreenToAtascii((byte)(b & 0x7F));
            }
            return byteCount;
        }
        public override int GetMaxByteCount(int charCount) => charCount;
        public override int GetMaxCharCount(int byteCount) => byteCount;
    }
}

/// <summary>Builds reply payloads (little-endian).</summary>
public sealed class PayloadWriter(int capacity = TnfsConst.MaxReplyData)
{
    private readonly byte[] _buf = new byte[capacity];

    public int Length { get; private set; }
    public int Remaining => _buf.Length - Length;

    public void WriteByte(byte value) => _buf[Length++] = value;

    public void WriteUInt16(ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(Length), value);
        Length += 2;
    }

    public void WriteUInt32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(Length), value);
        Length += 4;
    }

    public void WriteCString(ReadOnlySpan<byte> encoded)
    {
        encoded.CopyTo(_buf.AsSpan(Length));
        Length += encoded.Length;
        _buf[Length++] = 0;
    }

    public void SetUInt16At(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(offset), value);
    public void SetByteAt(int offset, byte value) => _buf[offset] = value;

    public ReadOnlySpan<byte> Data => _buf.AsSpan(0, Length);
}

/// <summary>Sequential reader for request payloads.</summary>
public ref struct PayloadReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _pos;

    public bool TryReadByte(out byte value)
    {
        value = 0;
        if (_pos >= _data.Length) return false;
        value = _data[_pos++];
        return true;
    }

    public bool TryReadUInt16(out ushort value)
    {
        value = 0;
        if (_pos + 2 > _data.Length) return false;
        value = BinaryPrimitives.ReadUInt16LittleEndian(_data[_pos..]);
        _pos += 2;
        return true;
    }

    public bool TryReadUInt32(out uint value)
    {
        value = 0;
        if (_pos + 4 > _data.Length) return false;
        value = BinaryPrimitives.ReadUInt32LittleEndian(_data[_pos..]);
        _pos += 4;
        return true;
    }

    /// <summary>Reads a NUL-terminated string. A missing terminator takes the rest of the payload.</summary>
    public bool TryReadCString(out string value)
    {
        value = "";
        if (_pos >= _data.Length) return false;
        var rest = _data[_pos..];
        int nul = rest.IndexOf((byte)0);
        var bytes = nul < 0 ? rest : rest[..nul];
        value = TnfsText.Encoding.GetString(bytes);
        _pos += nul < 0 ? rest.Length : nul + 1;
        return true;
    }
}
