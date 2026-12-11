using System.Text;

namespace FujiShare.FileSystem.Atr;

/// <summary>
/// Builds SpartaDOS file system images (version 2.0, or 2.1 for 512-byte sectors).
///
/// Layout: boot sectors (3, or 1 with 512-byte sectors; sector 1 holds the superblock), the
/// allocation bitmap (bit set = free), the root directory, then each file as its sector map
/// followed by its data. A sector map sector holds the next and previous map sector and then
/// the numbers of up to (sector size - 4) / 2 data sectors. A directory is a file of 23-byte
/// entries; its first entry describes the directory itself.
/// </summary>
public static class SpartaImageBuilder
{
    public const long MaxFileLength = 0xFFFFFF; // 24-bit size field

    public static AtrImage? Build(IReadOnlyList<AtrCandidate> candidates, int sectorSize, string volumeName, int minSectors = 720)
    {
        int ss = sectorSize;
        int shift = ss == 128 ? 7 : ss == 256 ? 8 : 9;
        int perMap = (ss - 4) / 2;
        int boot = ss == 512 ? 1 : 3;
        long Data(long len) => (len + ss - 1) / ss;
        long Maps(long data) => Math.Max(1, (data + perMap - 1) / perMap);
        long FileSectors(long len) => Maps(Data(len)) + Data(len);

        // Sector count for n files using fileSectors sectors; it includes the bitmap, which depends on it.
        long Total(int n, long fileSectors)
        {
            long used = boot + FileSectors(23L * (n + 1)) + fileSectors;
            long total = Math.Max(minSectors, used + 1);
            while (true)
            {
                long need = used + (total >> (shift + 3)) + 1;
                if (need <= total) return total;
                total = need;
            }
        }

        var names = AtrNames.Assign(candidates.Select(c => c.HostName), sparta: true);
        var included = new List<int>();
        var skipped = new List<string>();
        long sum = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.Length > MaxFileLength) { skipped.Add($"{c.HostName} (larger than 16 MB)"); continue; }
            long need = FileSectors(c.Length);
            if (Total(included.Count + 1, sum + need) > 65535) { skipped.Add($"{c.HostName} (no room)"); continue; }
            included.Add(i);
            sum += need;
        }
        if (included.Count == 0)
            return null;

        int n = (int)Total(included.Count, sum);
        int bitmapCount = (n >> (shift + 3)) + 1;
        string density = ss switch { 128 => "SD", 256 => "DD", _ => "DD 512" };
        var image = new AtrImage(ss, n, $"SpartaDOS {density}, {n} sectors");
        image.Skipped.AddRange(skipped);

        int bitmapStart = boot + 1;
        int next = bitmapStart + bitmapCount;
        int Alloc() => next++;

        // Root directory: its map comes first, right after the bitmap.
        var dir = new byte[23 * (included.Count + 1)];
        int dirMap = WriteFile(image, -1, dir.Length, Alloc, perMap);

        for (int k = 0; k < included.Count; k++)
        {
            var c = candidates[included[k]];
            var file = new AtrFile(c.HostPath, c.HostName, names[included[k]], c.Length, c.MTimeUtc.ToLocalTime());
            image.Files.Add(file);
            if (c.MTimeUtc > image.MTimeUtc) image.MTimeUtc = c.MTimeUtc;

            int map = WriteFile(image, image.Files.Count - 1, c.Length, Alloc, perMap);
            var e = dir.AsSpan(23 * (k + 1), 23);
            e[0] = 0x08;                                    // in use
            e[1] = (byte)map; e[2] = (byte)(map >> 8);
            e[3] = (byte)c.Length; e[4] = (byte)(c.Length >> 8); e[5] = (byte)(c.Length >> 16);
            AtrNames.Write(file.AtariName, e[6..]);
            WriteDate(file.MTimeLocal, e[17..]);
        }

        // The directory's own entry: flags, parent map (none for the root), length, name.
        dir[0] = 0x28;
        dir[3] = (byte)dir.Length; dir[4] = (byte)(dir.Length >> 8); dir[5] = (byte)(dir.Length >> 16);
        Encoding.ASCII.GetBytes("MAIN       ").CopyTo(dir, 6);
        WriteDate(image.MTimeUtc.ToLocalTime(), dir.AsSpan(17));
        FillDirectory(image, dirMap, dir, perMap);

        if (next - 1 > n) throw new InvalidOperationException("virtual SpartaDOS image: out of sectors");

        // Bitmap: sectors from 'next' on are free.
        int free = 0;
        for (int s = next; s <= n; s++)
        {
            int bit = s;
            var bm = image.Sector(bitmapStart + (bit >> 3) / ss);
            bm[(bit >> 3) % ss] |= (byte)(0x80 >> (bit & 7));
            free++;
        }
        for (int i = 0; i < bitmapCount; i++) image.Sector(bitmapStart + i);

        WriteSuperblock(image, boot, dirMap, n, free, bitmapCount, bitmapStart, Math.Min(next, n), volumeName,
            perMap, included.Select(i => names[i]));
        image.Description += $", {image.Files.Count} files";
        return image;
    }

    /// <summary>Allocates a file's sector maps and data sectors; returns the first map sector.</summary>
    /// <param name="fileIndex">-1 for the directory, whose data is filled in later by <see cref="FillDirectory"/>.</param>
    private static int WriteFile(AtrImage image, int fileIndex, long length, Func<int> alloc, int perMap)
    {
        int ss = image.SectorSize;
        long dataCount = (length + ss - 1) / ss;
        int mapCount = (int)Math.Max(1, (dataCount + perMap - 1) / perMap);
        var maps = new int[mapCount];
        for (int i = 0; i < mapCount; i++) maps[i] = alloc();
        for (int i = 0; i < mapCount; i++)
        {
            var m = image.Sector(maps[i]);
            int nextMap = i + 1 < mapCount ? maps[i + 1] : 0, prevMap = i > 0 ? maps[i - 1] : 0;
            m[0] = (byte)nextMap; m[1] = (byte)(nextMap >> 8);
            m[2] = (byte)prevMap; m[3] = (byte)(prevMap >> 8);
        }
        for (long d = 0; d < dataCount; d++)
        {
            int sector = alloc();
            var m = image.Sector(maps[d / perMap]);
            int o = 4 + (int)(d % perMap) * 2;
            m[o] = (byte)sector; m[o + 1] = (byte)(sector >> 8);
            if (fileIndex >= 0)
                image.SetData(sector, fileIndex, d * ss, (int)Math.Min(ss, length - d * ss));
        }
        return maps[0];
    }

    /// <summary>Copies the directory bytes into the data sectors listed in its map chain.</summary>
    private static void FillDirectory(AtrImage image, int firstMap, byte[] dir, int perMap)
    {
        int ss = image.SectorSize;
        int map = firstMap, offset = 0;
        while (map != 0 && offset < dir.Length)
        {
            var m = image.Sector(map);
            for (int i = 0; i < perMap && offset < dir.Length; i++)
            {
                int sector = m[4 + 2 * i] | (m[5 + 2 * i] << 8);
                int count = Math.Min(ss, dir.Length - offset);
                dir.AsSpan(offset, count).CopyTo(image.Sector(sector));
                offset += count;
            }
            map = m[0] | (m[1] << 8);
        }
    }

    private static void WriteDate(DateTime t, Span<byte> d)
    {
        d[0] = (byte)t.Day; d[1] = (byte)t.Month; d[2] = (byte)(t.Year % 100);
        d[3] = (byte)t.Hour; d[4] = (byte)t.Minute; d[5] = (byte)t.Second;
    }

    private static void WriteSuperblock(AtrImage image, int boot, int dirMap, int n, int free, int bitmapCount,
        int bitmapStart, int nextFree, string volumeName, int perMap, IEnumerable<string> names)
    {
        int ss = image.SectorSize;
        var b = image.Sector(1);
        b[1] = (byte)boot;
        if (ss == 512)
        {
            b[2] = 0x00; b[3] = 0x04;                       // load at $0400
            b[4] = 0xE0; b[5] = 0x07;                       // init $07E0
            b[6] = 0x4C; b[7] = 0x40; b[8] = 0x04;          // JMP $0440
            b[0x40] = 0x38; b[0x41] = 0x60;                 // at $0440: SEC, RTS (no DOS: boot fails cleanly)
        }
        else
        {
            b[2] = 0x00; b[3] = 0x30;                       // load at $3000
            b[4] = 0x40; b[5] = 0x07;                       // init $0740
            b[6] = 0x4C; b[7] = 0x80; b[8] = 0x30;          // JMP $3080; $80 at +7 marks a SpartaDOS disk
            var s2 = image.Sector(2);                       // $3080 is the start of sector 2
            s2[0] = 0x38; s2[1] = 0x60;                     // SEC, RTS
            image.Sector(3);
        }
        b[9] = (byte)dirMap; b[10] = (byte)(dirMap >> 8);
        b[11] = (byte)n; b[12] = (byte)(n >> 8);
        b[13] = (byte)free; b[14] = (byte)(free >> 8);
        b[15] = (byte)bitmapCount;
        b[16] = (byte)bitmapStart; b[17] = (byte)(bitmapStart >> 8);
        b[18] = (byte)nextFree; b[19] = (byte)(nextFree >> 8);  // next free data sector
        b[20] = (byte)nextFree; b[21] = (byte)(nextFree >> 8);  // next free directory sector

        var vol = new StringBuilder();
        foreach (char c in volumeName.Select(FileSystem.Transliteration.ToBase).Select(char.ToUpperInvariant))
            if (vol.Length < 8 && (char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c))) vol.Append(c);
        if (vol.Length == 0) vol.Append("FUJISHAR");
        Encoding.ASCII.GetBytes(vol.ToString().PadRight(8)).CopyTo(b, 22);

        b[30] = (byte)(n == 720 && ss <= 256 ? 40 : 1);    // tracks
        b[31] = ss switch { 128 => 0x80, 256 => 0x00, _ => 0x01 };
        b[32] = ss == 512 ? (byte)0x21 : (byte)0x20;       // file system version
        b[33] = (byte)ss; b[34] = (byte)(ss >> 8);
        b[35] = (byte)perMap; b[36] = (byte)(perMap >> 8);
        b[37] = 1;
        // Volume sequence number and random id: they change when the contents change, so a DOS
        // that caches the disk notices a different one.
        uint hash = 2166136261;
        foreach (string name in names)
            foreach (char c in name) hash = (hash ^ c) * 16777619;
        hash = (hash ^ (uint)n) * 16777619;
        b[38] = (byte)hash;
        b[39] = (byte)(hash >> 8);
    }
}
