#!/usr/bin/env python3
"""Creates a small folder for testing fujishare with tnfs_probe.py (used by ci_test.sh).

  python3 make_test_share.py DIR

DIR gets text files, a GAMES folder with disk images and programs (for --atr), a subfolder, and
names that need mapping (accents, characters an Atari shows as graphics, long names that clash in
8.3). The contents are deterministic, so checksums are the same on every run.
"""
import os
import sys


def data(seed: int, size: int) -> bytes:
    """Deterministic bytes."""
    out = bytearray()
    x = seed * 2654435761 % 2**32 or 1
    while len(out) < size:
        x = (x * 1103515245 + 12345) % 2**31
        out.append(x >> 16 & 0xFF)
    return bytes(out)


def write(path: str, content: bytes) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(content)


def main() -> None:
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    root = sys.argv[1]
    if os.path.exists(root) and os.listdir(root):
        sys.exit(f"{root} is not empty")

    write(os.path.join(root, "README.TXT"), b"Test share for fujishare.\n")
    write(os.path.join(root, "tiny.bin"), b"\x00\x01\x02")
    write(os.path.join(root, "sample.atr"), data(1, 92176))
    write(os.path.join(root, "Utils", "COPY.COM"), data(2, 1500))

    games = os.path.join(root, "GAMES")
    write(os.path.join(games, "GAME.ATR"), data(3, 92176))
    for i in range(1, 6):
        write(os.path.join(games, f"GAME_WITH_A_LONG_NAME_{i:02}.XEX"), data(10 + i, 700 * i))
    write(os.path.join(games, "SCORES.TXT"), b"1000\n")

    # A folder holding a disk image of its own name: the --atr image there is Demo1.ATR.
    write(os.path.join(root, "Demo", "Demo.ATR"), data(20, 92176))
    write(os.path.join(root, "Demo", "DEMO.XEX"), data(21, 5000))

    # Names for the name mapping checks.
    for i, name in enumerate(["zażółć.txt", "zazolc.txt", "a{b}.txt", "a(b).txt", "tilde~name.txt",
                              "back`tick.txt", "café crème.doc", "multi.part.name.gz", "no ext",
                              "VeryLongFileName.xex", "VeryLongFileName_Number1.xex"]):
        write(os.path.join(root, name), data(100 + i, 10 + i))
    print(f"Test share created in {root}")


if __name__ == "__main__":
    main()
