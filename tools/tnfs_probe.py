#!/usr/bin/env python3
"""Minimal TNFS test client for fujishare (Python 3, standard library only).

Checks MOUNT/UMOUNT, retransmission handling, unknown sessions, an unimplemented command, old-style
OPENDIR/READDIR/OPEN, SIZE/FREE,
directory listing (OPENDIRX/READDIRX/TELLDIR/SEEKDIR/CLOSEDIR) and reading files
(OPEN/READ/LSEEK/STAT/CLOSE), with --write also writing (OPEN modes, WRITE, MKDIR, RENAME)
and with --delete also deleting (UNLINK, RMDIR).

Examples:
  python3 tnfs_probe.py                         # UDP, localhost:16384
  python3 tnfs_probe.py --tcp
  python3 tnfs_probe.py --user atari --password secret
  python3 tnfs_probe.py --mount /GAMES=OK --mount /../=EACCES
  python3 tnfs_probe.py --list / --list /GAMES  # also print these directories
  python3 tnfs_probe.py --get /GAMES/GRY.ATR    # read a file, print its size and SHA-256
  python3 tnfs_probe.py --write                 # server started with --write: test writing too
  python3 tnfs_probe.py --write --delete        # server started with --write --allow-delete
"""
import argparse
import hashlib
import re
import socket
import struct
import sys
import time

STATUS = {0x00: "OK", 0x02: "ENOENT", 0x06: "EBADF", 0x09: "EACCES", 0x0B: "EEXIST", 0x0C: "ENOTDIR", 0x0D: "EISDIR", 0x14: "EROFS",
          0x0E: "EINVAL", 0x10: "EMFILE", 0x16: "ENOSYS", 0x17: "ENOTEMPTY", 0x18: "ELOOP", 0x1D: "EUSERS", 0x21: "EOF", 0xFF: "EBADSESSION"}

CMD_OPENDIRX, CMD_READDIRX, CMD_CLOSEDIR, CMD_TELLDIR, CMD_SEEKDIR = 0x17, 0x18, 0x12, 0x15, 0x16
CMD_OPEN, CMD_READ, CMD_WRITE, CMD_CLOSE, CMD_STAT, CMD_LSEEK = 0x29, 0x21, 0x22, 0x23, 0x24, 0x25
CMD_MKDIR, CMD_RMDIR, CMD_UNLINK, CMD_RENAME = 0x13, 0x14, 0x26, 0x28


def status_name(code):
    return STATUS.get(code, f"0x{code:02X}")


class Transport:
    def __init__(self, host, port, tcp):
        self.tcp = tcp
        if tcp:
            self.sock = socket.create_connection((host, port), timeout=2)
        else:
            self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            self.sock.settimeout(2)
            self.addr = (host, port)

    def exchange(self, packet):
        if self.tcp:
            self.sock.sendall(packet)
            return self.sock.recv(1024)
        self.sock.sendto(packet, self.addr)
        return self.sock.recv(1024)


def packet(session, seq, cmd, payload=b""):
    return struct.pack("<HBB", session, seq, cmd) + payload


def parse(reply):
    session, seq, cmd, status = struct.unpack("<HBBB", reply[:5])
    return session, seq, cmd, status, reply[5:]


def mount_payload(path, user="", password=""):
    return bytes([2, 1]) + path.encode() + b"\0" + user.encode() + b"\0" + password.encode() + b"\0"


class Probe:
    def __init__(self, t):
        self.t = t
        self.seq = 0
        self.failures = 0

    def next_seq(self):
        self.seq = (self.seq + 1) & 0xFF
        return self.seq

    def check(self, name, ok, info=""):
        print(f"[{'PASS' if ok else 'FAIL'}] {name}" + (f" - {info}" if info else ""))
        if not ok:
            self.failures += 1


def opendirx(p, sid, path, pattern="", diropt=0, sortopt=0, maxresults=0):
    payload = struct.pack("<BBH", diropt, sortopt, maxresults) + pattern.encode() + b"\0" + path.encode() + b"\0"
    _, _, _, st, data = parse(p.t.exchange(packet(sid, p.next_seq(), CMD_OPENDIRX, payload)))
    if st != 0:
        return st, None, None
    handle, count = struct.unpack("<BH", data[:3])
    return st, handle, count


def readdirx(p, sid, handle, wanted=0):
    """Returns (status, entries, eof, dirpos); entries are (name, is_dir, size, mtime)."""
    _, _, _, st, data = parse(p.t.exchange(packet(sid, p.next_seq(), CMD_READDIRX, bytes([handle, wanted]))))
    if st != 0:
        return st, [], False, None
    count, flags, dirpos = struct.unpack("<BBH", data[:4])
    entries, off = [], 4
    for _ in range(count):
        eflags, size, mtime, _ctime = struct.unpack("<BIII", data[off:off + 13])
        end = data.index(b"\0", off + 13)
        entries.append((name_text(data[off + 13:end]), bool(eflags & 1), size, mtime))
        off = end + 1
    return st, entries, bool(flags & 1), dirpos


def read_all(p, sid, handle, wanted=0):
    """READDIRX until EOF; returns (entries, problems)."""
    entries, problems = [], []
    for _ in range(10000):
        st, batch, eof, dirpos = readdirx(p, sid, handle, wanted)
        if st == 0x21:
            break
        if st != 0:
            problems.append(f"READDIRX -> {status_name(st)}")
            break
        if dirpos != len(entries):
            problems.append(f"dirpos {dirpos}, expected {len(entries)}")
        if wanted and len(batch) > wanted:
            problems.append(f"asked for {wanted}, got {len(batch)}")
        entries += batch
        if eof:
            # After the end flag the next READDIRX must answer EOF.
            st, _, _, _ = readdirx(p, sid, handle, wanted)
            if st != 0x21:
                problems.append(f"READDIRX after end flag -> {status_name(st)}, expected EOF")
            break
    return entries, problems


def simple_cmd(p, sid, cmd, payload=b""):
    _, _, _, st, data = parse(p.t.exchange(packet(sid, p.next_seq(), cmd, payload)))
    return st, data


def directory_checks(p, sid, list_paths):
    st, h, count = opendirx(p, sid, "/")
    p.check("OPENDIRX /", st == 0, f"handle {h}, {count} entries" if st == 0 else status_name(st))
    if st != 0:
        return

    entries, problems = read_all(p, sid, h)
    p.check("READDIRX reads every entry, positions and end flag consistent",
            not problems and len(entries) == count, "; ".join(problems) or f"{len(entries)} entries")
    dirs = [e for e in entries if e[1]]
    p.check("directories come first", entries[:len(dirs)] == dirs)
    files = [e[0] for e in entries if not e[1]]
    p.check("files sorted by name, ignoring case", files == sorted(files, key=lambda n: (n.lower(), n)))

    st, data = simple_cmd(p, sid, CMD_TELLDIR, bytes([h]))
    p.check("TELLDIR at the end = entry count", st == 0 and struct.unpack("<I", data[:4])[0] == count,
            status_name(st))

    st, _ = simple_cmd(p, sid, CMD_SEEKDIR, bytes([h]) + struct.pack("<I", 0))
    again, problems = read_all(p, sid, h, wanted=1)
    p.check("SEEKDIR 0 and re-read one entry at a time gives the same list",
            st == 0 and again == entries and not problems, "; ".join(problems))

    st, _ = simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h]))
    p.check("CLOSEDIR", st == 0, status_name(st))
    st, _, _, _ = readdirx(p, sid, h)
    p.check("READDIRX on a closed handle -> EBADF", st == 0x06, status_name(st))

    st, _, _ = opendirx(p, sid, "/NO_SUCH_DIR_42")
    p.check("OPENDIRX missing directory -> ENOENT", st == 0x02, status_name(st))
    st, _, _ = opendirx(p, sid, "/../")
    p.check("OPENDIRX above the root -> EACCES", st == 0x09, status_name(st))

    if files:
        # Pattern: the first file's extension, upper case, must match case-insensitively.
        name = files[0]
        pattern = "*" + (name[name.rfind("."):] if "." in name else name[-1:]).upper()
        st, h, n = opendirx(p, sid, "/", pattern=pattern, diropt=0x20)  # 0x20: no folders
        got, _ = read_all(p, sid, h) if st == 0 else ([], [])
        p.check(f"OPENDIRX pattern {pattern} (files only)",
                st == 0 and name in [e[0] for e in got] and not any(e[1] for e in got), f"{n} entries")
        if st == 0:
            simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h]))

    handles = []
    for _ in range(9):
        st, h, _ = opendirx(p, sid, "/")
        if st != 0:
            break
        handles.append(h)
    p.check("9th open directory -> EMFILE (8 handles per session)", len(handles) == 8 and st == 0x10,
            f"{len(handles)} opened, then {status_name(st)}")
    for h in handles:
        simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h]))

    for path in list_paths:
        st, h, n = opendirx(p, sid, path)
        if st != 0:
            print(f"  {path}: {status_name(st)}")
            continue
        entries, _ = read_all(p, sid, h)
        simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h]))
        print(f"  {path} ({n} entries)")
        for name, is_dir, size, mtime in entries:
            stamp = time.strftime("%Y-%m-%d %H:%M", time.localtime(mtime))
            print(f"    {'<DIR>' if is_dir else size:>10}  {stamp}  {name}")


def stat(p, sid, path):
    st, data = simple_cmd(p, sid, CMD_STAT, path.encode() + b"\0")
    if st != 0:
        return st, None
    mode, _uid, _gid, size, _atime, mtime, _ctime = struct.unpack("<HHHIIII", data[:22])
    return st, {"mode": mode, "size": size, "mtime": mtime, "is_dir": bool(mode & 0x4000)}


def open_file(p, sid, path, flags=0x0001):
    st, data = simple_cmd(p, sid, CMD_OPEN, struct.pack("<HH", flags, 0o644) + path.encode() + b"\0")
    return st, (data[0] if st == 0 else None)


def read_raw(p, sid, handle, size):
    return p.t.exchange(packet(sid, p.next_seq(), CMD_READ, struct.pack("<BH", handle, size)))


def read_chunk(p, sid, handle, size):
    _, _, _, st, data = parse(read_raw(p, sid, handle, size))
    if st != 0:
        return st, b""
    n = struct.unpack("<H", data[:2])[0]
    return st, data[2:2 + n]


def read_file(p, sid, handle, chunk=512):
    out = bytearray()
    while True:
        st, data = read_chunk(p, sid, handle, chunk)
        if st == 0x21:
            return 0, bytes(out)
        if st != 0:
            return st, bytes(out)
        out += data


def lseek(p, sid, handle, whence, offset):
    st, data = simple_cmd(p, sid, CMD_LSEEK, struct.pack("<BBi", handle, whence, offset))
    return st, (struct.unpack("<I", data[:4])[0] if st == 0 else None)


O_RDONLY, O_WRONLY, O_RDWR, O_APPEND, O_CREAT, O_TRUNC, O_EXCL = 0x01, 0x02, 0x03, 0x08, 0x100, 0x200, 0x400
PROBE_FILE = "/_PROBE.TMP"  # reused on every run (the server cannot delete files yet)


def write_chunk(p, sid, handle, data, declared=None):
    size = len(data) if declared is None else declared
    raw = packet(sid, p.next_seq(), CMD_WRITE, struct.pack("<BH", handle, size) + data)
    _, _, _, st, reply = parse(p.t.exchange(raw))
    return st, (struct.unpack("<H", reply[:2])[0] if st == 0 else None), raw


def read_back(p, sid, path):
    st, h = open_file(p, sid, path)
    if st != 0:
        return st, b""
    st, data = read_file(p, sid, h)
    simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    return st, data


def path_cmd(p, sid, cmd, *paths):
    return simple_cmd(p, sid, cmd, b"".join(x.encode() + b"\0" for x in paths))[0]


def make_file(p, sid, path, data):
    st, h = open_file(p, sid, path, O_WRONLY | O_CREAT | O_TRUNC)
    if st == 0:
        write_chunk(p, sid, h, data)
        simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    return st


def tree_checks(p, sid, delete_enabled):
    """MKDIR/RENAME (need --write) and UNLINK/RMDIR (need --allow-delete), inside a fresh directory."""
    d = f"/_PROBE_{int(time.time() * 1000) % 10**10:010d}"
    st = path_cmd(p, sid, CMD_MKDIR, d)
    p.check(f"MKDIR {d}", st == 0, status_name(st))
    if st != 0:
        return
    st = path_cmd(p, sid, CMD_MKDIR, d)
    p.check("MKDIR existing -> EEXIST", st == 0x0B, status_name(st))
    st = path_cmd(p, sid, CMD_MKDIR, "/NO_SUCH_DIR_42/X")
    p.check("MKDIR in a missing directory -> ENOENT", st == 0x02, status_name(st))
    st = path_cmd(p, sid, CMD_MKDIR, "/")
    p.check("MKDIR / (the mount point) -> EACCES", st == 0x09, status_name(st))
    st = path_cmd(p, sid, CMD_MKDIR, "/../X")
    p.check("MKDIR above the root -> EACCES", st == 0x09, status_name(st))

    make_file(p, sid, f"{d}/A.TMP", b"abc")
    st = path_cmd(p, sid, CMD_RENAME, f"{d}/A.TMP", f"{d}/B.TMP")
    st_a, _ = stat(p, sid, f"{d}/A.TMP")
    _, data = read_back(p, sid, f"{d}/B.TMP")
    p.check("RENAME file", st == 0 and st_a == 0x02 and data == b"abc", status_name(st))

    st = path_cmd(p, sid, CMD_RENAME, f"{d}/B.TMP", f"{d}/b.tmp")
    st_h, h, _ = opendirx(p, sid, d)
    names = [e[0] for e in read_all(p, sid, h)[0]] if st_h == 0 else []
    simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h])) if st_h == 0 else None
    p.check("RENAME changing only the letter case", st == 0 and "b.tmp" in names, f"{status_name(st)}, {names}")
    path_cmd(p, sid, CMD_RENAME, f"{d}/b.tmp", f"{d}/B.TMP")

    make_file(p, sid, f"{d}/C.TMP", b"old")
    st = path_cmd(p, sid, CMD_RENAME, f"{d}/B.TMP", f"{d}/C.TMP")
    _, data = read_back(p, sid, f"{d}/C.TMP")
    if delete_enabled:
        p.check("RENAME onto an existing file replaces it (--allow-delete)", st == 0 and data == b"abc",
                status_name(st))
        make_file(p, sid, f"{d}/B.TMP", b"abc")
    else:
        p.check("RENAME onto an existing file -> EEXIST (needs --allow-delete)", st == 0x0B and data == b"old",
                status_name(st))

    st = path_cmd(p, sid, CMD_RENAME, f"{d}/NO_SUCH.TMP", f"{d}/X.TMP")
    p.check("RENAME missing file -> ENOENT", st == 0x02, status_name(st))
    st = path_cmd(p, sid, CMD_RENAME, f"{d}/B.TMP", "/../X.TMP")
    p.check("RENAME to above the root -> EACCES", st == 0x09, status_name(st))

    path_cmd(p, sid, CMD_MKDIR, f"{d}/SUB")
    make_file(p, sid, f"{d}/SUB/IN.TMP", b"in")
    st = path_cmd(p, sid, CMD_RENAME, f"{d}/SUB", f"{d}/SUB2")
    _, data = read_back(p, sid, f"{d}/SUB2/IN.TMP")
    p.check("RENAME directory (with its contents)", st == 0 and data == b"in", status_name(st))
    st = path_cmd(p, sid, CMD_RENAME, d, f"{d}/SUB2/INSIDE")
    p.check("RENAME directory into itself -> EINVAL", st == 0x0E, status_name(st))
    st = path_cmd(p, sid, CMD_RENAME, f"{d}/B.TMP", f"{d}/SUB2")
    p.check("RENAME file onto a directory -> EISDIR", st == 0x0D, status_name(st))

    if not delete_enabled:
        st = path_cmd(p, sid, CMD_UNLINK, f"{d}/B.TMP")
        p.check("UNLINK -> EACCES (needs --allow-delete)", st == 0x09, status_name(st))
        st = path_cmd(p, sid, CMD_RMDIR, f"{d}/SUB2")
        p.check("RMDIR -> EACCES (needs --allow-delete)", st == 0x09, status_name(st))
        print(f"  (test directory {d} left in place; run with --delete against --allow-delete to clean up)")
        return

    st = path_cmd(p, sid, CMD_RMDIR, d)
    p.check("RMDIR non-empty -> ENOTEMPTY", st == 0x17, status_name(st))
    st = path_cmd(p, sid, CMD_RMDIR, f"{d}/B.TMP")
    p.check("RMDIR on a file -> ENOTDIR", st == 0x0C, status_name(st))
    st = path_cmd(p, sid, CMD_UNLINK, f"{d}/SUB2")
    p.check("UNLINK on a directory -> EISDIR", st == 0x0D, status_name(st))
    st = path_cmd(p, sid, CMD_UNLINK, f"{d}/NO_SUCH.TMP")
    p.check("UNLINK missing file -> ENOENT", st == 0x02, status_name(st))
    st = path_cmd(p, sid, CMD_RMDIR, "/")
    p.check("RMDIR / (the mount point) -> EACCES", st == 0x09, status_name(st))

    # An open file can be deleted (the server shares files with FILE_SHARE_DELETE).
    st_o, h = open_file(p, sid, f"{d}/B.TMP")
    st = path_cmd(p, sid, CMD_UNLINK, f"{d}/B.TMP")
    simple_cmd(p, sid, CMD_CLOSE, bytes([h])) if st_o == 0 else None
    st_b, _ = stat(p, sid, f"{d}/B.TMP")
    p.check("UNLINK an open file", st == 0 and st_b == 0x02, status_name(st))

    results = [path_cmd(p, sid, CMD_UNLINK, f"{d}/C.TMP"), path_cmd(p, sid, CMD_UNLINK, f"{d}/SUB2/IN.TMP"),
               path_cmd(p, sid, CMD_RMDIR, f"{d}/SUB2"), path_cmd(p, sid, CMD_RMDIR, d)]
    st, _ = stat(p, sid, d)
    p.check("UNLINK files and RMDIR directories (test directory removed)", results == [0, 0, 0, 0] and st == 0x02,
            str([status_name(r) for r in results]))


def write_checks(p, sid):
    """Needs a server started with --write. Writes only PROBE_FILE."""
    expected = bytearray()
    st, h = open_file(p, sid, PROBE_FILE, O_WRONLY | O_CREAT | O_TRUNC)
    p.check(f"OPEN {PROBE_FILE} write+create+trunc", st == 0, status_name(st))
    if st != 0:
        return

    payload = bytes((i * 7 + 3) & 0xFF for i in range(2100))
    ok = True
    for off in range(0, len(payload), 525):  # 525 B: the largest WRITE FujiNet sends
        chunk = payload[off:off + 525]
        st, n, _ = write_chunk(p, sid, h, chunk)
        ok &= st == 0 and n == len(chunk)
    expected += payload
    p.check("WRITE 2100 B in 525 B blocks", ok)

    st, n, raw = write_chunk(p, sid, h, b"ONCE")
    again = p.t.exchange(raw)
    expected += b"ONCE"
    p.check("retransmitted WRITE gets the cached reply", st == 0 and again[4] == 0)

    st, _, _ = write_chunk(p, sid, h, b"abc", declared=10)
    p.check("WRITE with a wrong length -> EINVAL", st == 0x0E, status_name(st))
    st, _ = read_chunk(p, sid, h, 16)
    p.check("READ on a write-only handle -> EBADF", st == 0x06, status_name(st))

    st, pos = lseek(p, sid, h, 0, 100)
    st2, n, _ = write_chunk(p, sid, h, b"0123456789")
    expected[100:110] = b"0123456789"
    p.check("LSEEK 100 and overwrite 10 B", st == 0 and pos == 100 and st2 == 0 and n == 10)

    st, _ = simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    p.check("CLOSE after writing", st == 0, status_name(st))

    st, info = stat(p, sid, PROBE_FILE)
    p.check("STAT shows the written size", st == 0 and info["size"] == len(expected),
            f"{info['size'] if st == 0 else status_name(st)} B, expected {len(expected)}")
    st, data = read_back(p, sid, PROBE_FILE)
    p.check("read back = what was written (the retransmitted WRITE counted once)", data == bytes(expected),
            f"{len(data)} B")

    st, h = open_file(p, sid, PROBE_FILE, O_WRONLY | O_APPEND)
    lseek(p, sid, h, 0, 0)
    st2, _, _ = write_chunk(p, sid, h, b"<END>")
    simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    expected += b"<END>"
    _, data = read_back(p, sid, PROBE_FILE)
    p.check("append mode writes at the end even after LSEEK 0", st == 0 and st2 == 0 and data == bytes(expected))

    st, h = open_file(p, sid, PROBE_FILE, O_RDWR | O_TRUNC)
    write_chunk(p, sid, h, b"hello")
    lseek(p, sid, h, 0, 1)
    st2, data = read_chunk(p, sid, h, 16)
    simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    p.check("read/write + trunc: write, seek back, read", st == 0 and st2 == 0 and data == b"ello", repr(data))

    st, h = open_file(p, sid, PROBE_FILE)
    st2, _, _ = write_chunk(p, sid, h, b"x")
    simple_cmd(p, sid, CMD_CLOSE, bytes([h])) if st == 0 else None
    p.check("WRITE on a read-only handle -> EBADF", st == 0 and st2 == 0x06, status_name(st2))

    st, _ = open_file(p, sid, PROBE_FILE, O_WRONLY | O_CREAT | O_EXCL)
    p.check("OPEN create+excl on an existing file -> EEXIST", st == 0x0B, status_name(st))
    st, _ = open_file(p, sid, "/NO_SUCH_FILE_42", O_WRONLY)
    p.check("OPEN write without create on a missing file -> ENOENT", st == 0x02, status_name(st))
    st, _ = open_file(p, sid, "/NO_SUCH_DIR_42/X.TMP", O_WRONLY | O_CREAT)
    p.check("OPEN create in a missing directory -> ENOENT", st == 0x02, status_name(st))
    st, _ = open_file(p, sid, "/../X.TMP", O_WRONLY | O_CREAT)
    p.check("OPEN create above the root -> EACCES", st == 0x09, status_name(st))

    st, h, _ = opendirx(p, sid, "/")
    dirs = [e[0] for e in read_all(p, sid, h)[0] if e[1]] if st == 0 else []
    simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h])) if st == 0 else None
    if dirs:
        st, _ = open_file(p, sid, "/" + dirs[0], O_WRONLY | O_CREAT | O_TRUNC)
        p.check("OPEN a directory for writing -> EISDIR", st == 0x0D, status_name(st))


def file_checks(p, sid, get_paths, write_enabled=False):
    st, info = stat(p, sid, "/")
    p.check("STAT / -> directory", st == 0 and info["is_dir"], status_name(st))
    st, _ = stat(p, sid, "/NO_SUCH_FILE_42")
    p.check("STAT missing file -> ENOENT", st == 0x02, status_name(st))

    # Test on the largest file in the root directory; not an .ATR, which may be the --atr image.
    st, h, _ = opendirx(p, sid, "/", diropt=0x20)  # files only
    entries, _ = read_all(p, sid, h) if st == 0 else ([], [])
    entries = [e for e in entries if not e[0].upper().endswith(".ATR")]
    simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h])) if st == 0 else None
    if not entries:
        print("[SKIP] file checks: no files in /")
        return
    name, _, list_size, _ = max(entries, key=lambda e: e[2])
    path = "/" + name

    st, info = stat(p, sid, path)
    p.check(f"STAT {path}", st == 0 and not info["is_dir"] and info["size"] == list_size,
            f"{info['size']} B, mode {info['mode']:o}" if st == 0 else status_name(st))
    size = info["size"] if st == 0 else list_size

    st, h = open_file(p, sid, path)
    p.check(f"OPEN {path} read-only", st == 0, f"handle {h}" if st == 0 else status_name(st))
    if st != 0:
        return

    st, data = read_chunk(p, sid, h, 600)
    p.check("READ of 600 bytes returns at most 512", st == 0 and len(data) <= 512, f"{len(data)} B")

    st, pos = lseek(p, sid, h, 0, 0)
    p.check("LSEEK set 0", st == 0 and pos == 0, status_name(st))
    st, whole = read_file(p, sid, h)
    p.check("READ until EOF returns the STAT size", st == 0 and len(whole) == size, f"{len(whole)} B")

    st, pos = lseek(p, sid, h, 2, 0)
    p.check("LSEEK end 0 = file size", st == 0 and pos == size, f"pos {pos}")
    st, _ = read_chunk(p, sid, h, 16)
    p.check("READ at the end -> EOF", st == 0x21, status_name(st))

    if size >= 2:
        st, pos = lseek(p, sid, h, 1, -2)
        st2, data = read_chunk(p, sid, h, 16)
        p.check("LSEEK cur -2 and READ gives the last 2 bytes",
                st == 0 and pos == size - 2 and data == whole[-2:], f"pos {pos}, {len(data)} B")

    if size >= 20:
        lseek(p, sid, h, 0, 10)
        raw = read_raw(p, sid, h, 5)
        again = p.t.exchange(packet(*struct.unpack("<HBB", raw[:4]), struct.pack("<BH", h, 5)))
        _, next_data = read_chunk(p, sid, h, 5)
        p.check("retransmitted READ is not executed twice",
                raw == again and parse(raw)[4][2:] == whole[10:15] and next_data == whole[15:20])

    st, pos = lseek(p, sid, h, 0, -1)
    p.check("LSEEK before the start -> EINVAL", st == 0x0E, status_name(st))

    st, _ = simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    p.check("CLOSE", st == 0, status_name(st))
    st, _ = read_chunk(p, sid, h, 16)
    p.check("READ on a closed handle -> EBADF", st == 0x06, status_name(st))
    st, _ = simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    p.check("CLOSE twice -> EBADF", st == 0x06, status_name(st))

    if not write_enabled:
        for flags, label in ((0x0002, "write"), (0x0003, "read/write"), (0x0101, "read + create")):
            st, h2 = open_file(p, sid, path, flags)
            p.check(f"OPEN for {label} -> EROFS (read-only share)", st == 0x14, status_name(st))
            if st == 0:
                simple_cmd(p, sid, CMD_CLOSE, bytes([h2]))
        st, _ = simple_cmd(p, sid, CMD_MKDIR, b"/_PROBE_RO\0")
        p.check("MKDIR -> EROFS (read-only share)", st == 0x14, status_name(st))
        st, _ = simple_cmd(p, sid, CMD_RENAME, path.encode() + b"\0/_PROBE_RO\0")
        p.check("RENAME -> EROFS (read-only share)", st == 0x14, status_name(st))
        st, _ = simple_cmd(p, sid, CMD_UNLINK, path.encode() + b"\0")
        p.check("UNLINK -> EROFS (read-only share)", st == 0x14, status_name(st))
    st, _ = open_file(p, sid, "/NO_SUCH_FILE_42")
    p.check("OPEN missing file -> ENOENT", st == 0x02, status_name(st))
    st, _ = open_file(p, sid, "/../x")
    p.check("OPEN above the root -> EACCES", st == 0x09, status_name(st))

    st, h, _ = opendirx(p, sid, "/")
    dirs = [e[0] for e in read_all(p, sid, h)[0] if e[1]] if st == 0 else []
    simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h])) if st == 0 else None
    if dirs:
        st, _ = open_file(p, sid, "/" + dirs[0])
        p.check("OPEN a directory -> EISDIR", st == 0x0D, status_name(st))

    handles = []
    for _ in range(17):
        st, h = open_file(p, sid, path)
        if st != 0:
            break
        handles.append(h)
    p.check("17th open file -> EMFILE (16 handles per session)", len(handles) == 16 and st == 0x10,
            f"{len(handles)} opened, then {status_name(st)}")
    for h in handles:
        simple_cmd(p, sid, CMD_CLOSE, bytes([h]))



INVERSE_NAMES = set()  # names that came in ATASCII inverse video (bit 7 set): the --atr image


def screen_to_atascii(s):
    """The ATASCII character of an Atari screen code (0x00-0x7F)."""
    return s + 0x20 if s < 0x40 else s - 0x40 if s < 0x60 else s


def name_text(raw):
    """A listed name: UTF-8 normally; a name not valid as UTF-8 is ATASCII with inverse characters, sent
    as screen code + 0x80 (as FujiNet CONFIG shows them); returned plain and remembered in INVERSE_NAMES."""
    try:
        return raw.decode("utf-8")
    except UnicodeDecodeError:
        name = bytes(b if b < 0x80 else screen_to_atascii(b & 0x7F) for b in raw).decode("ascii")
        INVERSE_NAMES.add(name)
        return name


def list_dir(p, sid, path):
    st, h, _ = opendirx(p, sid, path)
    if st != 0:
        return st, []
    entries = read_all(p, sid, h)[0]
    simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h]))
    return 0, entries


def atr_checks(p, sid, directory, name, write_enabled, inverse=None, atr_write="off", delete=False):
    """--atr DIR: the server runs with --atr; DIR holds files, so it shows a virtual image NAME
    (by default named after DIR: /GAMES -> GAMES.ATR)."""
    if name is None:
        base = directory.rstrip("/").rsplit("/", 1)[-1]
        if not base:
            p.check("--atr /: give the image name (--atr-name), the root's image is named after the shared folder",
                    False, "")
            return
        name = base + ".ATR"
    image = directory.rstrip("/") + "/" + name
    st, entries = list_dir(p, sid, directory)
    found = [e for e in entries if e[0] == name]
    p.check(f"listing of {directory} shows the virtual image {name}", st == 0 and len(found) == 1 and not found[0][1],
            f"{status_name(st)}, {len(entries)} entries")
    if inverse is not None:
        p.check(f"the image name is {'in inverse video' if inverse else 'plain'}", (name in INVERSE_NAMES) == inverse,
                "inverse" if name in INVERSE_NAMES else "plain")
    st_s, info = stat(p, sid, image)
    listed = found[0][2] if found else None
    p.check("STAT of the image: regular read-only file, same size as listed",
            st_s == 0 and info["mode"] & 0xF000 == 0x8000 and info["mode"] & 0o222 == 0 and info["size"] == listed,
            f"{status_name(st_s)}, {info}, listed {listed}")
    st_o, h = open_file(p, sid, image)
    head = read_chunk(p, sid, h, 16)[1] if st_o == 0 else b""
    ok = st_o == 0 and head[:2] == b"\x96\x02"
    if ok:
        sector_size = head[4] | head[5] << 8
        paragraphs = head[2] | head[3] << 8 | head[6] << 16
        ok = sector_size in (128, 256, 512) and 16 + paragraphs * 16 == listed
    p.check("OPEN and READ the image: ATR header, its size matches", ok, f"{status_name(st_o)}, {head.hex()}")
    if st_o == 0:
        st_l, pos = lseek(p, sid, h, 2, 0)
        st_r, _ = read_chunk(p, sid, h, 512)
        p.check("LSEEK to the end, then READ -> EOF", st_l == 0 and pos == listed and st_r == 0x21,
                f"{status_name(st_l)} {pos}, {status_name(st_r)}")
        st_l, _ = lseek(p, sid, h, 0, 16 + 359 * 128)
        p.check("LSEEK into the image works", st_l == 0, status_name(st_l))
        simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    st_w, h2 = open_file(p, sid, image, O_WRONLY | O_CREAT | O_TRUNC)
    p.check("OPEN the image for write+create+trunc -> EROFS", st_w == 0x14, status_name(st_w))
    if st_w == 0:
        simple_cmd(p, sid, CMD_CLOSE, bytes([h2]))
    st_e, h2 = open_file(p, sid, image, O_WRONLY | O_CREAT | O_EXCL)
    p.check("OPEN the image with create+excl -> EEXIST", st_e == 0x0B, status_name(st_e))
    if atr_write == "off":
        st_w, h2 = open_file(p, sid, image, O_RDWR)
        p.check("OPEN the image for read/write -> EROFS (--atr-write off)", st_w == 0x14, status_name(st_w))
        if st_w == 0:
            simple_cmd(p, sid, CMD_CLOSE, bytes([h2]))
    if listed:
        if atr_write != "off":
            atr_write_checks(p, sid, directory, name, listed, head, atr_write == "save", delete)
        if write_enabled:
            atr_snapshot_checks(p, sid, directory, image)
    st_m, _ = stat(p, sid, "/NO_SUCH_DIR_42/" + name)
    p.check("STAT of the image in a missing directory -> ENOENT", st_m == 0x02, status_name(st_m))


def read_at(p, sid, h, offset, size):
    lseek(p, sid, h, 0, offset)
    return read_chunk(p, sid, h, size)[1]


def read_whole(p, sid, h):
    lseek(p, sid, h, 0, 0)
    return read_file(p, sid, h)[1]


def saved_images(p, sid, directory, name):
    stem = re.escape(name.rsplit(".", 1)[0])
    _, entries = list_dir(p, sid, directory)
    return [e for e in entries if re.fullmatch(stem + r"-\d{8}-\d{6}(-\d+)?\.ATR", e[0])]


def atr_write_checks(p, sid, directory, name, listed, head, saves, delete):
    """The image opened read/write takes writes into its own copy in memory; a changed image is saved
    as NAME-yyyyMMdd-HHmmss.ATR in DIR when SAVES (--atr-write save)."""
    image = directory.rstrip("/") + "/" + name
    before = saved_images(p, sid, directory, name)
    off = listed - 256  # in the image's last sector, whatever its size
    pattern = bytes((i * 7 + 1) & 0xFF for i in range(128))
    st, h = open_file(p, sid, image, O_RDWR)
    p.check("OPEN the image for read/write (writes go to memory)", st == 0, status_name(st))
    if st != 0:
        return
    original = read_at(p, sid, h, off, 128)
    lseek(p, sid, h, 0, off)
    st_w, n, _ = write_chunk(p, sid, h, pattern)
    back = read_at(p, sid, h, off, 128)
    p.check("WRITE a sector of the image, READ it back", st_w == 0 and n == 128 and back == pattern,
            f"{status_name(st_w)} {n}")
    st_o, h2 = open_file(p, sid, image)
    other = read_at(p, sid, h2, off, 128) if st_o == 0 else b""
    p.check("another OPEN of the image does not see the write (its own copy)", st_o == 0 and other == original,
            status_name(st_o))
    if st_o == 0:
        simple_cmd(p, sid, CMD_CLOSE, bytes([h2]))
    lseek(p, sid, h, 0, 0)
    st_hd, _, _ = write_chunk(p, sid, h, bytes(16))
    p.check("WRITE over the ATR header -> refused", st_hd != 0, status_name(st_hd))
    lseek(p, sid, h, 0, listed - 64)
    st_end, _, _ = write_chunk(p, sid, h, bytes(128))
    p.check("WRITE past the end of the image -> refused", st_end != 0, status_name(st_end))
    st_c, _ = simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    after = saved_images(p, sid, directory, name)
    new = [e for e in after if e not in before]
    if not saves:
        p.check("the changed image is not saved as a file", st_c == 0 and not new, f"{[e[0] for e in new]}")
    else:
        ok = st_c == 0 and len(new) == 1 and new[0][2] == listed
        saved = directory.rstrip("/") + "/" + new[0][0] if new else ""
        st_r, data = read_back(p, sid, saved) if ok else (None, b"")
        p.check("CLOSE saves the changed image: NAME-date-time.ATR, the write in it",
                ok and st_r == 0 and data[:16] == head and data[off:off + 128] == pattern,
                f"{[(e[0], e[2]) for e in new]}")
        if delete and new:
            path_cmd(p, sid, CMD_UNLINK, saved)
    # Writing the same bytes back changes nothing: no file.
    before = saved_images(p, sid, directory, name)
    st, h = open_file(p, sid, image, O_RDWR)
    if st == 0:
        lseek(p, sid, h, 0, off)
        write_chunk(p, sid, h, original)
        simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
    p.check("rewriting a sector unchanged saves nothing", st == 0 and saved_images(p, sid, directory, name) == before,
            status_name(st))


def atr_snapshot_checks(p, sid, directory, image):
    """An open image is a copy taken at OPEN: a file changing afterwards does not change it."""
    _, entries = list_dir(p, sid, directory)
    files = [e for e in entries if not e[1] and e[2] > 0 and e[0] != image.rsplit("/", 1)[-1]
             and not e[0].upper().endswith(".ATR") and e[2] <= 512]
    files.sort(key=lambda e: e[2])
    if not files:
        p.check("snapshot check: a file to change in " + directory, False)
        return
    target = directory.rstrip("/") + "/" + files[0][0]
    st, original = read_back(p, sid, target)
    st_o, h = open_file(p, sid, image)
    if st != 0 or st_o != 0:
        p.check("snapshot check: read the file and open the image", False, f"{status_name(st)}, {status_name(st_o)}")
        return
    first = read_whole(p, sid, h)
    make_file(p, sid, target, bytes((b ^ 0x5A) for b in original))  # same length, other bytes
    again = read_whole(p, sid, h)
    st_n, h2 = open_file(p, sid, image)
    fresh = read_whole(p, sid, h2) if st_n == 0 else b""
    p.check(f"an open image keeps its contents when {files[0][0]} changes; a new OPEN sees the change",
            again == first and st_n == 0 and len(fresh) == len(first) and fresh != first,
            f"{len(first)} B")
    for x in (h, h2):
        simple_cmd(p, sid, CMD_CLOSE, bytes([x]))
    make_file(p, sid, target, original)


CMD_OPENDIR, CMD_READDIR, CMD_OPEN_OLD = 0x10, 0x11, 0x20
CMD_SIZE, CMD_FREE, CMD_SIZE_BYTES, CMD_FREE_BYTES = 0x30, 0x31, 0x32, 0x33


def legacy_checks(p, sid, write_enabled):
    """Old-style OPENDIR/READDIR and OPEN (0x20); SIZE/FREE."""
    st, data = simple_cmd(p, sid, CMD_OPENDIR, b"/\0")
    p.check("OPENDIR /", st == 0 and len(data) == 1, status_name(st))
    if st == 0:
        h, names = data[0], []
        for _ in range(100000):
            st_r, d = simple_cmd(p, sid, CMD_READDIR, bytes([h]))
            if st_r != 0:
                break
            names.append(name_text(d[:d.index(b"\0")]))
        st_x, hx, _ = opendirx(p, sid, "/", diropt=0x02)  # hidden entries too, as READDIR shows them
        x_names = [e[0] for e in read_all(p, sid, hx)[0]] if st_x == 0 else []
        simple_cmd(p, sid, CMD_CLOSEDIR, bytes([hx])) if st_x == 0 else None
        p.check("READDIR: \".\", \"..\", then the entries OPENDIRX lists, then EOF",
                st_r == 0x21 and names[:2] == [".", ".."] and names[2:] == x_names,
                f"{status_name(st_r)}, {len(names)} names, {len(x_names)} from OPENDIRX")
        st_t, d = simple_cmd(p, sid, CMD_TELLDIR, bytes([h]))
        p.check("TELLDIR on an OPENDIR handle", st_t == 0 and struct.unpack("<I", d[:4])[0] == len(names),
                status_name(st_t))
        st_c, _ = simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h]))
        st_r, _ = simple_cmd(p, sid, CMD_READDIR, bytes([h]))
        p.check("CLOSEDIR, then READDIR -> EBADF", st_c == 0 and st_r == 0x06, f"{status_name(st_c)}, {status_name(st_r)}")
    st, _ = simple_cmd(p, sid, CMD_OPENDIR, b"/NO_SUCH_DIR_42\0")
    p.check("OPENDIR missing directory -> ENOENT", st == 0x02, status_name(st))
    st, _ = simple_cmd(p, sid, CMD_OPENDIR, b"/../\0")
    p.check("OPENDIR above the root -> EACCES", st == 0x09, status_name(st))

    # Old OPEN: the same bytes as OPEN 0x29 gives.
    st, h, _ = opendirx(p, sid, "/", diropt=0x20)
    files = read_all(p, sid, h)[0] if st == 0 else []
    simple_cmd(p, sid, CMD_CLOSEDIR, bytes([h])) if st == 0 else None
    if files:
        path = "/" + min(files, key=lambda e: e[2])[0]
        _, expected = read_back(p, sid, path)
        st, d = simple_cmd(p, sid, CMD_OPEN_OLD, bytes([0x01, 0x00]) + path.encode() + b"\0")
        data = b""
        if st == 0:
            _, data = read_file(p, sid, d[0])
            simple_cmd(p, sid, CMD_CLOSE, bytes([d[0]]))
        p.check(f"old OPEN (0x20) for reading {path}", st == 0 and data == expected, status_name(st))
    st, d = simple_cmd(p, sid, CMD_OPEN_OLD, bytes([0x02, 0x02 | 0x04]) + PROBE_FILE.encode() + b"\0")
    if write_enabled:
        ok = st == 0
        if ok:
            write_chunk(p, sid, d[0], b"old open")
            simple_cmd(p, sid, CMD_CLOSE, bytes([d[0]]))
            ok = read_back(p, sid, PROBE_FILE)[1] == b"old open"
        p.check("old OPEN write+create+truncate, WRITE, read back", ok, status_name(st))
        st, d = simple_cmd(p, sid, CMD_OPEN_OLD, bytes([0x02, 0x01]) + PROBE_FILE.encode() + b"\0")
        if st == 0:
            write_chunk(p, sid, d[0], b"+")
            simple_cmd(p, sid, CMD_CLOSE, bytes([d[0]]))
        p.check("old OPEN write+append adds to the end", read_back(p, sid, PROBE_FILE)[1] == b"old open+",
                status_name(st))
    else:
        p.check("old OPEN for writing -> EROFS (read-only share)", st == 0x14, status_name(st))
    st, _ = simple_cmd(p, sid, CMD_OPEN_OLD, b"\x01")
    p.check("old OPEN, malformed -> EINVAL", st == 0x0E, status_name(st))

    st_s, size = simple_cmd(p, sid, CMD_SIZE)
    st_f, free = simple_cmd(p, sid, CMD_FREE)
    st_sb, size_b = simple_cmd(p, sid, CMD_SIZE_BYTES)
    st_fb, free_b = simple_cmd(p, sid, CMD_FREE_BYTES)
    ok = (st_s, st_f, st_sb, st_fb) == (0, 0, 0, 0)
    if ok:
        kb, free_kb = struct.unpack("<I", size[:4])[0], struct.unpack("<I", free[:4])[0]
        b, free_bytes = struct.unpack("<Q", size_b[:8])[0], struct.unpack("<Q", free_b[:8])[0]
        ok = 0 < free_kb <= kb and kb == min(b // 1024, 0xFFFFFFFF) and free_bytes <= b
        info = f"{kb // 1024} MB, {free_kb // 1024} MB free"
    else:
        info = ", ".join(status_name(x) for x in (st_s, st_f, st_sb, st_fb))
    p.check("SIZE/FREE (KB) and SIZE_BYTES/FREE_BYTES agree", ok, info)


def names_checks(p, sid, directory, mode, maxlen=None):
    """--names-check MODE DIR: names as the server maps them (83, atascii, ascii, utf8) and every name opens."""
    import re
    rule83 = re.compile(r"^[A-Z0-9_]{1,8}(\.[A-Z0-9_]{1,3})?$", re.I)
    contents, problems, checked = {}, [], 0

    def walk(path, depth):
        nonlocal checked
        st, entries = list_dir(p, sid, path)
        if st != 0:
            problems.append(f"{path}: OPENDIRX {status_name(st)}")
            return
        seen = set()
        for name, is_dir, size, _ in entries:
            full = path.rstrip("/") + "/" + name
            if name.lower() in seen:
                problems.append(f"{full}: listed twice (ignoring case)")
            seen.add(name.lower())
            if mode == "83" and not rule83.match(name):
                problems.append(f"{full}: not 8.3")
            if mode in ("atascii", "ascii") and any(ord(c) < 0x20 or ord(c) > 0x7E for c in name):
                problems.append(f"{full}: not printable ASCII")
            if mode == "atascii" and any(c in "{}~`" for c in name):
                problems.append(f"{full}: character an Atari shows as graphics or a control")
            if maxlen and len(name) > maxlen:
                problems.append(f"{full}: longer than {maxlen}")
            st_s, info = stat(p, sid, full)
            if st_s != 0 or info["is_dir"] != is_dir:
                problems.append(f"{full}: STAT {status_name(st_s)}")
                continue
            checked += 1
            if is_dir:
                if depth < 2:
                    walk(full, depth + 1)
                continue
            st_r, data = read_back(p, sid, full)
            if st_r != 0 or len(data) != size:
                problems.append(f"{full}: read {status_name(st_r)}, {len(data)} of {size} B")
            elif data in contents:
                problems.append(f"{full}: same file as {contents[data]}")
            else:
                contents[data] = full

    walk(directory, 0)
    p.check(f"names ({mode}) valid, unique, and each opens its own file", not problems and checked > 0,
            f"{checked} names" + ("; " + "; ".join(problems[:6]) if problems else ""))


def get_files(p, sid, get_paths):
    """--get: read files, print size and SHA-256, save them where asked."""
    for spec in get_paths:
        path, _, local = spec.partition("=")
        st, h = open_file(p, sid, path)
        if st != 0:
            print(f"  {path}: {status_name(st)}")
            continue
        st, data = read_file(p, sid, h)
        simple_cmd(p, sid, CMD_CLOSE, bytes([h]))
        if local:
            with open(local, "wb") as f:
                f.write(data)
        print(f"  {path}: {len(data)} B, sha256 {hashlib.sha256(data).hexdigest()}"
              + (f", saved to {local}" if local else "") + ("" if st == 0 else f", stopped: {status_name(st)}"))


def main():
    # Host names may hold characters the console cannot show; print them replaced instead of failing.
    sys.stdout.reconfigure(errors="replace")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("host", nargs="?", default="127.0.0.1")
    ap.add_argument("-p", "--port", type=int, default=16384)
    ap.add_argument("--tcp", action="store_true")
    ap.add_argument("--user", default="")
    ap.add_argument("--password", default="")
    ap.add_argument("--mount", action="append", default=[], metavar="PATH=STATUS",
                    help="extra MOUNT check, e.g. /GAMES=OK or /../=EACCES")
    ap.add_argument("--list", action="append", default=[], metavar="PATH",
                    help="print the listing of this directory")
    ap.add_argument("--write", action="store_true",
                    help=f"the server runs with --write: test writing (creates/overwrites {PROBE_FILE})")
    ap.add_argument("--atr", metavar="DIR",
                    help="the server runs with --atr: check the virtual image in DIR (a directory with files)")
    ap.add_argument("--atr-inverse", action=argparse.BooleanOptionalAction, default=None,
                    help="with --atr: the image name must come in inverse video (--no-atr-inverse: plain)")
    ap.add_argument("--atr-write", choices=("off", "memory", "save"), default="off",
                    help="with --atr: the server's --atr-write (save: a changed image is saved in DIR)")
    ap.add_argument("--atr-name", help="the image's name (default: DIR's name + .ATR, as the server names it)")
    ap.add_argument("--names-check", nargs=2, metavar=("MODE", "DIR"),
                    help="check name mapping in DIR: MODE is 83, atascii, ascii or utf8 (as the server's --charset/--names)")
    ap.add_argument("--maxlen", type=int, help="with --names-check: the server's --maxlen")
    ap.add_argument("--delete", action="store_true",
                    help="the server also runs with --allow-delete: test deleting (and clean up the test directory)")
    ap.add_argument("--get", action="append", default=[], metavar="PATH",
                    help="read this file and print its size and SHA-256; PATH=LOCAL also saves it to LOCAL")
    args = ap.parse_args()

    p = Probe(Transport(args.host, args.port, args.tcp))
    t = p.t

    # 1. MOUNT /
    seq = p.next_seq()
    mount_pkt = packet(0, seq, 0x00, mount_payload("/", args.user, args.password))
    sid, rseq, _, st, data = parse(t.exchange(mount_pkt))
    ok = st == 0 and sid != 0 and len(data) >= 4
    p.check("MOUNT /", ok, f"session #{sid:04X}, status {status_name(st)}, "
            f"server v{data[1]}.{data[0]}" + (f", retry {data[2] | data[3] << 8} ms" if len(data) >= 4 else ""))
    if not ok:
        sys.exit(1)

    # 2. Retransmitted MOUNT must return the same session
    sid2, _, _, st2, _ = parse(t.exchange(mount_pkt))
    p.check("retransmitted MOUNT returns the same session", st2 == 0 and sid2 == sid, f"#{sid2:04X}")

    # 3. Unimplemented command (CHMOD, also missing in tnfsd)
    seq = p.next_seq()
    free_pkt = packet(sid, seq, 0x27, struct.pack("<H", 0o644) + b"/X\0")
    r1 = t.exchange(free_pkt)
    p.check("CHMOD -> ENOSYS (not implemented)", parse(r1)[3] == 0x16, status_name(parse(r1)[3]))

    # 4. Retransmitted request gets an identical reply
    r2 = t.exchange(free_pkt)
    p.check("retransmitted request gets the cached reply", r1 == r2)

    # 5. Unknown session
    bogus = (sid + 1) & 0xFFFF or 1
    st = parse(t.exchange(packet(bogus, p.next_seq(), 0x24, b"/\0")))[3]
    p.check("unknown session -> EBADSESSION (0xFF, FujiNet then mounts again)", st == 0xFF, status_name(st))

    # 6. Extra mount checks
    for spec in args.mount:
        path, _, expected = spec.partition("=")
        s_id, _, _, st, _ = parse(t.exchange(packet(0, p.next_seq(), 0x00, mount_payload(path, args.user, args.password))))
        p.check(f"MOUNT {path} -> {expected}", status_name(st) == expected, status_name(st))
        if st == 0:
            t.exchange(packet(s_id, p.next_seq(), 0x01))

    # 7. Directories
    directory_checks(p, sid, args.list)

    # 8. Files
    file_checks(p, sid, args.get, args.write)
    get_files(p, sid, args.get)
    legacy_checks(p, sid, args.write or args.delete)
    if args.names_check:
        names_checks(p, sid, args.names_check[1], args.names_check[0], args.maxlen)
    if args.atr:
        atr_checks(p, sid, args.atr, args.atr_name, args.write or args.delete, args.atr_inverse,
                   args.atr_write, args.delete)
    if args.write or args.delete:
        write_checks(p, sid)
        tree_checks(p, sid, args.delete)

    # 9. UMOUNT and its retransmission
    seq = p.next_seq()
    umount_pkt = packet(sid, seq, 0x01)
    st = parse(t.exchange(umount_pkt))[3]
    p.check("UMOUNT", st == 0, status_name(st))
    st = parse(t.exchange(umount_pkt))[3]
    p.check("retransmitted UMOUNT still OK", st == 0, status_name(st))

    # 10. Session is gone
    st = parse(t.exchange(packet(sid, p.next_seq(), 0x24, b"/\0")))[3]
    p.check("request after UMOUNT -> EBADSESSION", st == 0xFF, status_name(st))

    print("All checks passed." if p.failures == 0 else f"{p.failures} check(s) failed.")
    sys.exit(1 if p.failures else 0)


if __name__ == "__main__":
    main()
