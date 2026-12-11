namespace FujiShare.FileSystem.Atr;

public enum DosKind { Dos20, Dos25, MyDos }

/// <summary>
/// Builds Atari DOS 2.0S/2.0D, DOS 2.5 (enhanced density) and MyDOS images.
///
/// Layout: sectors 1-3 boot, VTOC in sector 360 (MyDOS: 360 and down, more for large disks),
/// directory in sectors 361-368 (64 entries of 16 bytes, 8 per sector; in double density only the
/// first 128 bytes of a sector are used), files as chains of data sectors. Each data sector ends
/// with 3 bytes: file number (6 bits) and next sector (10 bits), then the count of data bytes.
/// A MyDOS disk too large for 10-bit links uses all 16 bits for the next sector instead (flag 0x04).
/// DOS 2.5 keeps sectors 720-1023 in a second VTOC in sector 1024; DOS 2.0 cannot read those.
/// </summary>
public static class DosImageBuilder
{
    public const int MaxFiles = 64;
    private const int VtocSector = 360, DirFirst = 361, DirLast = 368;

    public static AtrImage? Build(IReadOnlyList<AtrCandidate> candidates, DosKind kind, int sectorSize, int minSectors = 720)
    {
        int perSector = sectorSize - 3;
        var names = AtrNames.Assign(candidates.Select(c => c.HostName), sparta: false);

        // Which files fit: at most 64, and as many sectors as the largest disk of this kind offers.
        int maxSectors = kind switch { DosKind.MyDos => 65535, DosKind.Dos25 => 1040, _ => 720 };
        long capacity = Usable(kind, sectorSize, maxSectors);
        var included = new List<int>();
        var skipped = new List<string>();
        long sum = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            long need = FileSectors(candidates[i].Length, perSector);
            if (included.Count >= MaxFiles) { skipped.Add($"{candidates[i].HostName} (directory full, 64 files)"); continue; }
            if (sum + need > capacity) { skipped.Add($"{candidates[i].HostName} (no room)"); continue; }
            included.Add(i);
            sum += need;
        }
        if (included.Count == 0)
            return null;

        int n = kind switch { DosKind.Dos20 => 720, DosKind.Dos25 => 1040, _ => Math.Max(minSectors, (int)sum + 12) };
        if (kind == DosKind.MyDos)
            while (Usable(kind, sectorSize, n) < sum) n++;

        var (vtocCount, vtocCode) = Vtoc(kind, sectorSize, n);
        bool extended = kind == DosKind.MyDos && vtocCode > 2;
        string density = sectorSize == 256 ? "DD" : "SD";
        string description = kind switch
        {
            DosKind.Dos20 => sectorSize == 256 ? "Atari DOS 2.0D" : "Atari DOS 2.0S",
            DosKind.Dos25 => "Atari DOS 2.5 (ED)",
            _ => $"MyDOS {density}",
        };
        var image = new AtrImage(sectorSize, n, $"{description}, {n} sectors");
        image.Skipped.AddRange(skipped);

        var used = new bool[n + 1];
        used[0] = used[1] = used[2] = used[3] = true;
        for (int s = DirFirst; s <= DirLast; s++) used[s] = true;
        for (int i = 0; i < vtocCount; i++) used[VtocSector - i] = true;
        if (kind != DosKind.MyDos) used[720] = true;               // DOS 2 never uses sector 720
        int lastUsable = kind switch { DosKind.Dos20 => 719, DosKind.Dos25 => 1023, _ => n };
        if (kind == DosKind.Dos25) for (int s = 1024; s <= n; s++) used[s] = true; // second VTOC, unused end

        WriteBootSectors(image);

        int next = 4;
        int NextFree()
        {
            while (next <= lastUsable && used[next]) next++;
            if (next > lastUsable) throw new InvalidOperationException("virtual DOS image: out of sectors");
            used[next] = true;
            return next;
        }

        for (int idx = 0; idx < included.Count; idx++)
        {
            var c = candidates[included[idx]];
            var file = new AtrFile(c.HostPath, c.HostName, names[included[idx]], c.Length, c.MTimeUtc.ToLocalTime());
            image.Files.Add(file);
            if (c.MTimeUtc > image.MTimeUtc) image.MTimeUtc = c.MTimeUtc;

            int count = (int)FileSectors(c.Length, perSector);
            var sectors = new int[count];
            for (int k = 0; k < count; k++) sectors[k] = NextFree();
            bool high = sectors[^1] >= 720;

            for (int k = 0; k < count; k++)
            {
                int nextSector = k + 1 < count ? sectors[k + 1] : 0;
                long offset = (long)k * perSector;
                int bytes = (int)Math.Min(perSector, c.Length - offset);
                byte t0 = extended ? (byte)(nextSector >> 8) : (byte)((idx << 2) | ((nextSector >> 8) & 3));
                byte t1 = (byte)nextSector, t2 = (byte)bytes;
                if (bytes > 0) image.SetData(sectors[k], image.Files.Count - 1, offset, bytes, t0, t1, t2);
                else image.SetTrailer(sectors[k], t0, t1, t2);
            }

            // Directory entry: flags, sector count, first sector, name.
            byte flags = kind == DosKind.Dos25 && high ? (byte)0x03   // DOS 2.5 marks files above sector 719 so DOS 2.0 skips them
                : (byte)(0x42 | (extended ? 0x04 : 0));
            var dir = image.Sector(DirFirst + idx / 8);
            int o = (idx % 8) * 16;
            dir[o] = flags;
            dir[o + 1] = (byte)count; dir[o + 2] = (byte)(count >> 8);
            dir[o + 3] = (byte)sectors[0]; dir[o + 4] = (byte)(sectors[0] >> 8);
            AtrNames.Write(file.AtariName, dir.AsSpan(o + 5, 11));
        }
        // Directory sectors exist even where empty.
        for (int s = DirFirst; s <= DirLast; s++) image.Sector(s);

        WriteVtoc(image, kind, used, n, vtocCount, vtocCode);
        image.Description += $", {image.Files.Count} files";
        return image;
    }

    /// <summary>Data sectors for a file; an empty file still takes one.</summary>
    public static long FileSectors(long length, int perSector) => Math.Max(1, (length + perSector - 1) / perSector);

    /// <summary>Sectors a disk of <paramref name="n"/> sectors offers for files.</summary>
    private static long Usable(DosKind kind, int sectorSize, int n) => kind switch
    {
        DosKind.Dos20 => 707,
        DosKind.Dos25 => 1010,
        _ => n - 3 - 8 - Vtoc(kind, sectorSize, n).Count,
    };

    /// <summary>VTOC sector count and the VTOC's first byte (MyDOS: 2 + 256-byte pages beyond the first sector).</summary>
    private static (int Count, int Code) Vtoc(DosKind kind, int sectorSize, int n)
    {
        if (kind != DosKind.MyDos) return (1, 2);
        if (sectorSize == 128)
        {
            if (n <= 943) return (1, 2);                       // 118 bitmap bytes in one sector
            int count = ((n + 1 + 80 + 2047) >> 11) << 1;      // 256-byte pages, two sectors each
            return (count, count / 2 + 2);
        }
        if (n < 1024) return (1, 2);
        int pages = (n + 1 + 80 + 2047) >> 11;
        return (pages, pages + 2);
    }

    private static void WriteVtoc(AtrImage image, DosKind kind, bool[] used, int n, int vtocCount, int vtocCode)
    {
        int ss = image.SectorSize;
        // One bitmap over all VTOC sectors: byte 10 on, bit 7 of a byte first, set = free.
        var vtoc = new byte[vtocCount * ss];
        int bits = kind switch { DosKind.MyDos => n + 1, _ => 720 };
        int free = 0, freeHigh = 0;
        for (int s = 1; s < bits; s++)
            if (!used[s]) { vtoc[10 + (s >> 3)] |= (byte)(0x80 >> (s & 7)); free++; }
        vtoc[0] = (byte)vtocCode;
        int total = kind == DosKind.MyDos ? n - vtocCount - 11 : 707;
        vtoc[1] = (byte)total; vtoc[2] = (byte)(total >> 8);
        vtoc[3] = (byte)free; vtoc[4] = (byte)(free >> 8);
        for (int i = 0; i < vtocCount; i++)
            vtoc.AsSpan(i * ss, ss).CopyTo(image.Sector(VtocSector - i));

        if (kind == DosKind.Dos25)
        {
            // Sector 1024: bitmap bytes for sectors 48-1023, then the free count of sectors 720-1023.
            var map = new byte[128];
            for (int s = 1; s <= 1023; s++)
                if (!used[s]) map[s >> 3] |= (byte)(0x80 >> (s & 7));
            for (int s = 720; s <= 1023; s++) if (!used[s]) freeHigh++;
            var v2 = image.Sector(1024);
            map.AsSpan(6, 122).CopyTo(v2);
            v2[122] = (byte)freeHigh; v2[123] = (byte)(freeHigh >> 8);
        }
    }

    /// <summary>
    /// The images carry no DOS, so the boot sector only makes a boot attempt fail cleanly
    /// (the OS shows BOOT ERROR): one sector loaded at $0700, the code at +6 is SEC, RTS.
    /// </summary>
    private static void WriteBootSectors(AtrImage image)
    {
        var b = image.Sector(1);
        b[1] = 1;
        b[3] = 0x07;
        b[5] = 0x07;
        b[6] = 0x38; // SEC
        b[7] = 0x60; // RTS
        image.Sector(2);
        image.Sector(3);
    }
}
