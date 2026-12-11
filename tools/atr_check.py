#!/usr/bin/env python3
"""Reads an ATR disk image (Atari DOS 2.0/2.5, MyDOS, SpartaDOS), lists its files and checks its structure.

Checks: every directory entry's sector chain (DOS 2: file number and byte count in each sector, sector
count as in the directory; SpartaDOS: sector maps), no sector used twice, every used sector marked
used in the VTOC / bitmap, and the free sector count. Exit code 0 when no problem is found.

  py -3 atr_check.py IMAGE.ATR                # list files and check
  py -3 atr_check.py IMAGE.ATR --compare DIR  # also check every file's data against the files in DIR
  py -3 atr_check.py IMAGE.ATR --extract OUT  # write the files to OUT
"""
import argparse
import hashlib
import os
import sys


class Atr:
    def __init__(self, data):
        if len(data) < 16 or data[0] != 0x96 or data[1] != 0x02:
            raise ValueError("not an ATR file (no $0296 signature)")
        self.ss = data[4] | data[5] << 8
        paragraphs = data[2] | data[3] << 8 | data[6] << 16
        self.body = data[16:16 + paragraphs * 16]
        if len(self.body) != paragraphs * 16:
            raise ValueError("ATR shorter than its header says")
        if self.ss == 256:
            self.count = 3 + (len(self.body) - 384) // 256 if len(self.body) > 384 else len(self.body) // 128
        else:
            self.count = len(self.body) // self.ss

    def sector(self, n):
        if n < 1 or n > self.count:
            raise IndexError(f"sector {n} outside the disk (1..{self.count})")
        if self.ss == 256:
            if n <= 3:
                return self.body[(n - 1) * 128:n * 128]
            o = 384 + (n - 4) * 256
            return self.body[o:o + 256]
        o = (n - 1) * self.ss
        return self.body[o:o + self.ss]


class Report:
    def __init__(self):
        self.problems = []

    def bad(self, text):
        self.problems.append(text)


def u16(b, o):
    return b[o] | b[o + 1] << 8


def dos_files(atr, rep):
    """Atari DOS 2.0/2.5 and MyDOS (main directory only)."""
    ss = atr.ss
    vtoc = atr.sector(360)
    code = vtoc[0]
    dos25 = atr.count == 1040 and ss == 128 and code == 2
    mydos = not dos25 and (code > 2 or atr.count > 720 or (atr.count == 720 and u16(vtoc, 1) == 708))
    kind = "DOS 2.5" if dos25 else "MyDOS" if mydos else "DOS 2.0" + ("D" if ss == 256 else "S")
    extended = mydos and code > 2

    # Bitmap: bit set = free. MyDOS: one bitmap over sectors 360, 359, ... (number from the VTOC code).
    if mydos and code > 2:
        pages = code - 2
        nsec = pages if ss == 256 else pages * 2
        raw = b"".join(atr.sector(360 - i) for i in range(nsec))
    else:
        raw = bytes(vtoc)
    def is_free(s):
        if dos25 and s >= 720:
            v2 = atr.sector(1024)
            byte = (s >> 3) - 6
            return bool(v2[byte] & (0x80 >> (s & 7)))
        i = 10 + (s >> 3)
        return i < len(raw) and bool(raw[i] & (0x80 >> (s & 7)))

    used = {}
    reserved = [1, 2, 3, 360] + list(range(361, 369))
    if mydos and code > 2:
        reserved += [360 - i for i in range(1, nsec)]
    if dos25:
        reserved.append(1024)
    for s in reserved:
        used[s] = "system"

    files = []
    for idx in range(64):
        d = atr.sector(361 + idx // 8)
        e = d[(idx % 8) * 16:(idx % 8) * 16 + 16]
        flags = e[0]
        if flags == 0:
            break
        if flags & 0x80:
            continue  # deleted
        if not (flags & 0x40) and flags != 0x03:
            continue
        name = bytes(e[5:13]).decode("latin-1").rstrip() + (
            "." + bytes(e[13:16]).decode("latin-1").rstrip() if bytes(e[13:16]).strip() else "")
        if flags & 0x10:
            files.append((name, None, "subdirectory"))
            continue
        count, first = u16(e, 1), u16(e, 3)
        ext = extended or (mydos and flags & 0x04)
        data = bytearray()
        s, n = first, 0
        while s:
            if s in used:
                rep.bad(f"{name}: sector {s} already used by {used[s]}")
                break
            used[s] = name
            n += 1
            sec = atr.sector(s)
            nbytes = sec[-1] if ss == 256 else sec[-1] & 0x7F
            if nbytes > ss - 3:
                rep.bad(f"{name}: sector {s} says {nbytes} bytes")
                break
            if not ext and sec[-3] >> 2 != idx:
                rep.bad(f"{name}: sector {s} has file number {sec[-3] >> 2}, expected {idx}")
            data += sec[:nbytes]
            s = (sec[-3] << 8 | sec[-2]) if ext else ((sec[-3] & 3) << 8 | sec[-2])
            if n > 65535:
                rep.bad(f"{name}: sector chain loops")
                break
        if n != count:
            rep.bad(f"{name}: directory says {count} sectors, chain has {n}")
        files.append((name, bytes(data), ""))

    last = 1023 if dos25 else 719 if not mydos else atr.count
    free_bits = 0
    for s in range(1, last + 1):
        f = is_free(s)
        if f:
            free_bits += 1
        if f and s in used:
            rep.bad(f"sector {s} ({used[s]}) is used but free in the VTOC")
    if dos25:
        low = sum(1 for s in range(1, 720) if is_free(s))
        high = sum(1 for s in range(720, 1024) if is_free(s))
        if u16(vtoc, 3) != low:
            rep.bad(f"VTOC free count {u16(vtoc, 3)}, bitmap has {low}")
        if u16(atr.sector(1024), 122) != high:
            rep.bad(f"VTOC2 free count {u16(atr.sector(1024), 122)}, bitmap has {high}")
    elif u16(vtoc, 3) != free_bits:
        rep.bad(f"VTOC free count {u16(vtoc, 3)}, bitmap has {free_bits}")
    return kind, files


def sparta_read(atr, rep, first_map, length, owner, used, limit=None):
    """Reads a SpartaDOS file through its sector maps."""
    data = bytearray()
    m, prev = first_map, 0
    per = (atr.ss - 4) // 2
    while m:
        if m in used:
            rep.bad(f"{owner}: map sector {m} already used by {used[m]}")
            break
        used[m] = owner
        sec = atr.sector(m)
        if u16(sec, 2) != prev:
            rep.bad(f"{owner}: map sector {m} has previous {u16(sec, 2)}, expected {prev}")
        for i in range(per):
            d = u16(sec, 4 + 2 * i)
            if d == 0:
                continue
            if d in used:
                rep.bad(f"{owner}: data sector {d} already used by {used[d]}")
                continue
            used[d] = owner
            data += atr.sector(d)
        prev, m = m, u16(sec, 0)
    want = length if limit is None else limit
    if len(data) < want:
        rep.bad(f"{owner}: {want} bytes expected, the map holds {len(data)}")
    return bytes(data[:want])


def sparta_files(atr, rep):
    sb = atr.sector(1)
    version = sb[32]
    total, free, bm_count, bm_start, root = u16(sb, 11), u16(sb, 13), sb[15], u16(sb, 16), u16(sb, 9)
    if total != atr.count:
        rep.bad(f"superblock says {total} sectors, the image has {atr.count}")
    used = {s: "boot" for s in range(1, (1 if atr.ss == 512 else 3) + 1)}
    for i in range(bm_count):
        used[bm_start + i] = "bitmap"

    # The directory's length is in its own first entry, so read its first sector first.
    head = atr.sector(u16(atr.sector(root), 4))
    dir_len = head[3] | head[4] << 8 | head[5] << 16
    if head[0] & 0x20 == 0:
        rep.bad("root directory: first entry is not a directory entry")
    d = sparta_read(atr, rep, root, dir_len, "directory", used)
    files = []
    for o in range(23, len(d) - 22, 23):
        e = d[o:o + 23]
        if e[0] == 0:
            break
        if e[0] & 0x10 or not e[0] & 0x08:
            continue
        name = bytes(e[6:14]).decode("latin-1").rstrip() + (
            "." + bytes(e[14:17]).decode("latin-1").rstrip() if bytes(e[14:17]).strip() else "")
        size = e[3] | e[4] << 8 | e[5] << 16
        if e[0] & 0x20:
            files.append((name, None, "subdirectory"))
            continue
        files.append((name, sparta_read(atr, rep, u16(e, 1), size, name, used), ""))

    free_bits = 0
    for s in range(1, total + 1):
        b = atr.sector(bm_start + (s >> 3) // atr.ss)[(s >> 3) % atr.ss]
        f = bool(b & (0x80 >> (s & 7)))
        free_bits += f
        if f and s in used:
            rep.bad(f"sector {s} ({used[s]}) is used but free in the bitmap")
        if not f and s not in used:
            pass  # allocated but unreferenced: wasteful, not wrong
    if free_bits != free:
        rep.bad(f"superblock free count {free}, bitmap has {free_bits}")
    kind = f"SpartaDOS {version >> 4}.{version & 15} ({atr.ss}-byte sectors)"
    return kind, files


def read_image(path):
    atr = Atr(open(path, "rb").read())
    rep = Report()
    sb = atr.sector(1)
    # SpartaDOS: JMP $3080 at +6 ($80 at +7 is its signature); with 512-byte sectors JMP $0440.
    jmp = bytes(sb[6:9])
    if jmp in (b"\x4c\x80\x30", b"\x4c\x40\x04") and atr.count > 4 and sb[32] in (0x11, 0x20, 0x21):
        kind, files = sparta_files(atr, rep)
    else:
        kind, files = dos_files(atr, rep)
    return atr, kind, files, rep


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("image")
    ap.add_argument("--compare", metavar="DIR", help="every file must equal (by content) a file in DIR")
    ap.add_argument("--extract", metavar="DIR", help="write the files to DIR")
    ap.add_argument("-q", "--quiet", action="store_true", help="do not list the files")
    args = ap.parse_args()

    atr, kind, files, rep = read_image(args.image)
    print(f"{args.image}: {kind}, {atr.count} sectors of {atr.ss} bytes, {len(files)} entries")
    host = {}
    if args.compare:
        for n in sorted(os.listdir(args.compare)):
            p = os.path.join(args.compare, n)
            if os.path.isfile(p):
                host.setdefault(hashlib.sha256(open(p, "rb").read()).hexdigest(), []).append(n)
    for name, data, note in files:
        if data is None:
            if not args.quiet:
                print(f"  {name:12} <{note}>")
            continue
        digest = hashlib.sha256(data).hexdigest()
        match = ""
        if args.compare:
            if digest in host:
                match = "= " + host[digest][0]
            else:
                rep.bad(f"{name}: no file in {args.compare} has the same contents")
                match = "NO MATCH"
        if not args.quiet:
            print(f"  {name:12} {len(data):9}  {digest[:16]}  {match}")
        if args.extract:
            os.makedirs(args.extract, exist_ok=True)
            open(os.path.join(args.extract, name), "wb").write(data)
    for p in rep.problems:
        print("PROBLEM:", p)
    print("OK" if not rep.problems else f"{len(rep.problems)} problem(s)")
    sys.exit(1 if rep.problems else 0)


if __name__ == "__main__":
    main()
