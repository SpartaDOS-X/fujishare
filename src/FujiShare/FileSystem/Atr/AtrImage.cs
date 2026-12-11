namespace FujiShare.FileSystem.Atr;

/// <summary>A host file placed in a virtual image, with its Atari name and the length seen when the image was built.</summary>
public sealed record AtrFile(string HostPath, string HostName, string AtariName, long Length, DateTime MTimeLocal)
{
    /// <summary>The Atari name as DOS shows it, e.g. "GAME.XEX".</summary>
    public string DisplayName => AtariName[..8].TrimEnd() + (AtariName[8..].Trim() is { Length: > 0 } ext ? "." + ext : "");
}

/// <summary>
/// A disk image (ATR) built from a directory. File system structures (boot sectors, VTOC or bitmap, directory,
/// sector maps) are kept in memory; file data is read from the host files when a sector is read,
/// so an image of many megabytes costs little memory.
/// </summary>
public sealed class AtrImage
{
    private readonly Dictionary<int, byte[]> _fixed = [];
    private DataRef[] _data;

    /// <summary>Data sector: Count bytes of file File at Offset, then for DOS 2 a 3-byte link trailer.</summary>
    private struct DataRef
    {
        public int File;        // index + 1, 0 = no data
        public int Offset;
        public ushort Count;
        public byte T0, T1, T2;
        public bool Trailer;
    }

    public AtrImage(int sectorSize, int sectorCount, string description)
    {
        if (sectorSize is not (128 or 256 or 512)) throw new ArgumentOutOfRangeException(nameof(sectorSize));
        if (sectorCount is < 4 or > 65535) throw new ArgumentOutOfRangeException(nameof(sectorCount));
        SectorSize = sectorSize;
        SectorCount = sectorCount;
        Description = description;
        _data = new DataRef[sectorCount + 1];
    }

    public int SectorSize { get; }
    public int SectorCount { get; }
    public string Description { get; set; }
    public List<AtrFile> Files { get; } = [];
    public List<string> Skipped { get; } = [];
    /// <summary>Newest modification time of the files, used as the image's own time.</summary>
    public DateTime MTimeUtc { get; set; } = DateTime.UnixEpoch;

    /// <summary>In double density the first three sectors are 128 bytes long, as in every ATR file.</summary>
    public int SectorLength(int sector) => SectorSize == 256 && sector <= 3 ? 128 : SectorSize;

    public long DataLength => SectorSize == 256 ? 3 * 128 + (SectorCount - 3) * 256L : (long)SectorCount * SectorSize;
    public long Length => 16 + DataLength;

    private long SectorOffset(int sector) => SectorSize == 256
        ? (sector <= 3 ? (sector - 1) * 128L : 384 + (sector - 4) * 256L)
        : (sector - 1) * (long)SectorSize;

    /// <summary>A sector buffer to fill in; it is part of the image from now on.</summary>
    public byte[] Sector(int sector)
    {
        if (sector < 1 || sector > SectorCount) throw new ArgumentOutOfRangeException(nameof(sector));
        if (!_fixed.TryGetValue(sector, out var buf))
            _fixed[sector] = buf = new byte[SectorLength(sector)];
        return buf;
    }

    public void SetData(int sector, int fileIndex, long offset, int count) =>
        _data[sector] = new DataRef { File = fileIndex + 1, Offset = (int)offset, Count = (ushort)count };

    public void SetData(int sector, int fileIndex, long offset, int count, byte t0, byte t1, byte t2) =>
        _data[sector] = new DataRef { File = fileIndex + 1, Offset = (int)offset, Count = (ushort)count,
            T0 = t0, T1 = t1, T2 = t2, Trailer = true };

    /// <summary>A sector link trailer only, for a data sector of a file with no bytes left (an empty file).</summary>
    public void SetTrailer(int sector, byte t0, byte t1, byte t2)
    {
        var buf = Sector(sector);
        buf[^3] = t0; buf[^2] = t1; buf[^1] = t2;
    }

    private byte[] Header()
    {
        long paragraphs = DataLength / 16;
        var h = new byte[16];
        h[0] = 0x96; h[1] = 0x02;
        h[2] = (byte)paragraphs; h[3] = (byte)(paragraphs >> 8);
        h[4] = (byte)SectorSize; h[5] = (byte)(SectorSize >> 8);
        h[6] = (byte)(paragraphs >> 16);
        return h;
    }

    /// <summary>Reads bytes of the ATR file at <paramref name="position"/>; returns the count read (0 at the end).</summary>
    public int Read(long position, Span<byte> buffer, AtrReader reader)
    {
        int total = 0;
        Span<byte> sectorBuffer = stackalloc byte[512];
        while (buffer.Length > 0 && position < Length)
        {
            if (position < 16)
            {
                int n = (int)Math.Min(16 - position, buffer.Length);
                Header().AsSpan((int)position, n).CopyTo(buffer);
                position += n; total += n; buffer = buffer[n..];
                continue;
            }
            long d = position - 16;
            int sector = SectorSize == 256
                ? (d < 384 ? (int)(d / 128) + 1 : (int)((d - 384) / 256) + 4)
                : (int)(d / SectorSize) + 1;
            int within = (int)(d - SectorOffset(sector));
            int len = SectorLength(sector);
            var sec = sectorBuffer[..len];
            ReadSector(sector, sec, reader);
            int count = Math.Min(len - within, buffer.Length);
            sec.Slice(within, count).CopyTo(buffer);
            position += count; total += count; buffer = buffer[count..];
        }
        return total;
    }

    private void ReadSector(int sector, Span<byte> buf, AtrReader reader)
    {
        buf.Clear();
        if (_fixed.TryGetValue(sector, out var f))
        {
            f.CopyTo(buf);
            return;
        }
        var r = _data[sector];
        if (r.File == 0) return;
        reader.Read(Files[r.File - 1], r.Offset, buf[..r.Count]);
        if (r.Trailer)
        {
            buf[^3] = r.T0; buf[^2] = r.T1; buf[^1] = r.T2;
        }
    }
}

/// <summary>Reads host file data for an image; keeps the last file open, since a DOS reads a file sector after sector.</summary>
public sealed class AtrReader : IDisposable
{
    private FileStream? _stream;
    private AtrFile? _file;

    public void Read(AtrFile file, long offset, Span<byte> dst)
    {
        // Bytes past the length seen when the image was built stay zero, so the image matches its directory.
        try
        {
            if (!ReferenceEquals(file, _file))
            {
                _stream?.Dispose();
                _stream = null;
                _file = file;
                _stream = new FileStream(file.HostPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
            }
            if (_stream is null) return;
            _stream.Position = offset;
            int done = 0;
            while (done < dst.Length)
            {
                int n = _stream.Read(dst[done..]);
                if (n == 0) break;
                done += n;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"Virtual image: cannot read {file.HostPath}: {e.Message}");
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
        _file = null;
    }
}

/// <summary>A read-only, seekable stream over an image, for a TNFS file handle.</summary>
public sealed class AtrStream(AtrImage image) : Stream
{
    private readonly AtrReader _reader = new();
    private long _position;

    public AtrImage Image { get; } = image;
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => Image.Length;

    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = Image.Read(_position, buffer, _reader);
        _position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        Position = origin switch { SeekOrigin.Current => _position + offset, SeekOrigin.End => Length + offset, _ => offset };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _reader.Dispose();
        base.Dispose(disposing);
    }
}
