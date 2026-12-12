namespace FujiShare.FileSystem.Atr;

/// <summary>A host file placed in a virtual image, with its Atari name and the length seen when the image was built.</summary>
public sealed record AtrFile(string HostPath, string HostName, string AtariName, long Length, DateTime MTimeLocal)
{
    /// <summary>The Atari name as DOS shows it, e.g. "GAME.XEX".</summary>
    public string DisplayName => AtariName[..8].TrimEnd() + (AtariName[8..].Trim() is { Length: > 0 } ext ? "." + ext : "");
}

/// <summary>
/// A disk image (ATR) built from a directory: its layout. File system structures (boot sectors, VTOC or
/// bitmap, directory, sector maps) are kept in memory and file data is read from the host files, so a
/// layout costs little memory; listings and STAT use it for the size. An opened image is a
/// <see cref="Snapshot"/>: all its sectors copied into memory at once (<see cref="AtrDisk"/>).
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

    public byte[] Header()
    {
        long paragraphs = DataLength / 16;
        var h = new byte[16];
        h[0] = 0x96; h[1] = 0x02;
        h[2] = (byte)paragraphs; h[3] = (byte)(paragraphs >> 8);
        h[4] = (byte)SectorSize; h[5] = (byte)(SectorSize >> 8);
        h[6] = (byte)(paragraphs >> 16);
        return h;
    }

    /// <summary>
    /// All sectors (the ATR file without its header), with the file data read from the host files now.
    /// <paramref name="stable"/> is false if a file's length is not the one the layout was built for, or
    /// if a file changed while it was being read: the copy may then be inconsistent, so build it again.
    /// </summary>
    public byte[] Snapshot(out bool stable)
    {
        var before = Files.Select(f => Stamp(f.HostPath)).ToArray();
        stable = Files.Select((f, i) => before[i].Length == f.Length).All(ok => ok);
        var data = new byte[DataLength];
        using (var reader = new AtrReader())
            for (int sector = 1; sector <= SectorCount; sector++)
                ReadSector(sector, data.AsSpan((int)SectorOffset(sector), SectorLength(sector)), reader);
        for (int i = 0; i < Files.Count && stable; i++)
            stable = Stamp(Files[i].HostPath) == before[i];
        return data;
    }

    private static (long Length, DateTime MTime) Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : (-1, default);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (-1, default); }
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

/// <summary>
/// An opened image, for a TNFS file handle: a copy of all its sectors taken when it was opened, so the
/// Atari sees the directory as it was then, whatever happens to the files afterwards. Opened for writing
/// (FujiNet mounts it R/W), it takes writes into that copy; they never reach the host files. A changed
/// image can be saved as an ATR file (--atr-write save): a few seconds after the last write and when it is
/// closed, always to the same file for one opening.
/// </summary>
public sealed class AtrDisk : Stream
{
    private const int Block = 128;
    private readonly byte[] _header;
    private readonly byte[] _data;
    /// <summary>Original contents of the 128-byte blocks written to, to tell a real change from a rewrite.</summary>
    private readonly Dictionary<int, byte[]> _original = [];
    private readonly Action _release;
    private long _position;
    private bool _unsaved;
    private DateTime _lastWrite;
    private DateTime? _firstChange;
    private bool _disposed;

    public AtrDisk(AtrImage image, byte[] data, bool writable, string name, string? saveDirectory, Action release)
    {
        Image = image;
        _header = image.Header();
        _data = data;
        CanWrite = writable;
        Name = name;
        SaveDirectory = saveDirectory;
        _release = release;
    }

    public AtrImage Image { get; }
    /// <summary>The image's name as listed on the host side, e.g. GAMES.ATR.</summary>
    public string Name { get; }
    /// <summary>Where a changed image is saved; null = nowhere, changes stay in memory.</summary>
    public string? SaveDirectory { get; }
    /// <summary>The ATR file the changes were saved to, once they were.</summary>
    public string? SavedPath { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite { get; }
    public override long Length => _header.Length + _data.Length;

    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int total = 0;
        while (buffer.Length > 0 && _position < Length)
        {
            var src = _position < _header.Length
                ? _header.AsSpan((int)_position)
                : _data.AsSpan((int)(_position - _header.Length));
            int n = Math.Min(src.Length, buffer.Length);
            src[..n].CopyTo(buffer);
            buffer = buffer[n..];
            _position += n;
            total += n;
        }
        return total;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (!CanWrite) throw new NotSupportedException();
        if (_position + buffer.Length > Length)
            throw new IOException("the disk image cannot grow");
        if (_position < _header.Length)
        {
            int n = (int)Math.Min(_header.Length - _position, buffer.Length);
            if (!buffer[..n].SequenceEqual(_header.AsSpan((int)_position, n)))
                throw new IOException("the ATR header cannot be changed");
            buffer = buffer[n..];
            _position += n;
        }
        if (buffer.IsEmpty) return;

        int start = (int)(_position - _header.Length);
        for (int b = start / Block; b <= (start + buffer.Length - 1) / Block; b++)
            if (!_original.ContainsKey(b))
                _original[b] = _data.AsSpan(b * Block, Math.Min(Block, _data.Length - b * Block)).ToArray();
        buffer.CopyTo(_data.AsSpan(start));
        _position += buffer.Length;
        _lastWrite = DateTime.UtcNow;
        _unsaved = true;
    }

    /// <summary>True if the written blocks differ from the image as it was opened.</summary>
    public bool Changed => _original.Any(kv => !_data.AsSpan(kv.Key * Block, kv.Value.Length).SequenceEqual(kv.Value));

    /// <summary>Number of 128-byte blocks that differ from the image as it was opened.</summary>
    public int ChangedBlocks => _original.Count(kv => !_data.AsSpan(kv.Key * Block, kv.Value.Length).SequenceEqual(kv.Value));

    /// <summary>Saves the image if it changed since the last save and nothing was written for <paramref name="idle"/>.</summary>
    public void SaveIfIdle(TimeSpan idle)
    {
        if (_unsaved && DateTime.UtcNow - _lastWrite >= idle)
            Save();
    }

    /// <summary>Saves a changed image to <see cref="SaveDirectory"/>: NAME-yyyyMMdd-HHmmss.ATR, the time of the first change.</summary>
    public void Save()
    {
        if (!_unsaved) return;
        _unsaved = false;
        if (!Changed && SavedPath is null) return;
        _firstChange ??= DateTime.Now;
        if (SaveDirectory is null) return;

        try
        {
            if (SavedPath is null)
            {
                string stem = $"{Path.GetFileNameWithoutExtension(Name)}-{_firstChange:yyyyMMdd-HHmmss}";
                string ext = Path.GetExtension(Name) is { Length: > 0 } e ? e : ".ATR";
                string path = Path.Combine(SaveDirectory, stem + ext);
                for (int n = 1; File.Exists(path); n++)
                    path = Path.Combine(SaveDirectory, $"{stem}-{n}{ext}");
                SavedPath = path;
            }
            using (var file = new FileStream(SavedPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                file.Write(_header);
                file.Write(_data);
            }
            Log.Info($"Virtual image {Name} changed on the Atari ({ChangedBlocks * Block} B): saved as {SavedPath}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"Virtual image {Name}: cannot save the changes to {SavedPath ?? SaveDirectory}: {e.Message}");
            SavedPath = null;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        Position = origin switch { SeekOrigin.Current => _position + offset, SeekOrigin.End => Length + offset, _ => offset };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            Save();
            if (SaveDirectory is null && _firstChange is not null)
                Log.Info($"Virtual image {Name}: the Atari's changes were kept in memory only and are gone now (see --atr-write save)");
            _release();
        }
        base.Dispose(disposing);
    }
}
