# fujishare

A TNFS server for FujiNet that shares a folder on your PC, Mac or Raspberry Pi with your Atari
8-bit, and **turns every folder into a disk the Atari's DOS can read**.

```
fujishare --atr .
```

Next to the folder's files FujiNet shows a disk image named after the folder (`GAMES.ATR` in
`GAMES`, in inverse video in the CONFIG screen), built on the fly from the files in it. Mount it as
D2: and the files from your computer are there for Atari DOS: `DIR`, `LOAD`, `RUN`, copy them to
another disk. No ATR tools, no rebuilding images: put a file in the folder and the disk has it the
next time you mount it.

- **Formats:** Atari DOS 2.0S while the files fit (64 files, about 88 KB), DOS 2.5 enhanced density,
  then SpartaDOS (any number of files, up to 32 MB); or choose one with
  `--atr-format dos2|mydos|sparta`.
- **Every subfolder is its own disk**, so a folder tree becomes a shelf of disks.
- **Long and accented names** are turned into names the Atari's DOS accepts; the files on your
  computer keep theirs.
- **Disk images in the folder stay out of it** (they are mounted directly), unless you ask for them.
- **The Atari can write to it, if you want** (`--atr-write memory`): mounted R/W, the disk takes the
  Atari's writes in memory while the files on your computer stay as they are; `--atr-write save`
  also saves a changed disk next to them as an ATR file (`GAMES-20261212-153012.ATR`).

Without `--atr` fujishare is a plain TNFS server: browse the folder from the Atari, mount disk
images, load programs.

## What it is good for

- **Files from your computer on an Atari disk.** `.XEX`, `.COM`, `.BAS`, `.LST` or text files
  downloaded or made on the computer are on a disk at once: no ATR editor, no copying.
- **A game and software library on your computer.** Keep your Atari collection where you already
  manage it and load it on the real machine over Wi-Fi. Runs on Windows, Linux (including
  Raspberry Pi) and macOS; one program file, no runtime to install.
- **Development on the PC, testing on the Atari.** Build an `.XEX` with your cross assembler and
  load it on the Atari a second later, from the folder or from the folder's disk under your DOS.
- **Saving from the Atari** (`-w`, with a password `-a user:pass`): mount disk images read/write,
  keep high scores and documents, copy files from the Atari to your computer.
- **Names an Atari can show**: Polish and other accented letters lose their accents, characters that
  would show as graphics are replaced, and `--names 83` gives DOS-style `GAMENAME.XEX` names; the files
  on your computer keep their names.

## Quick start

```
fujishare --atr .                  # share the current folder; each folder is also a disk (GAMES.ATR)
fujishare .                        # share the folder only, read-only
fujishare -w -a atari:secret .     # let the Atari write too, with a user name and password
```

fujishare prints the address to enter in a FujiNet **host slot** (`FujiNet  192.168.31.154`).

Packages for Windows, Linux, Raspberry Pi and macOS hold one program file and a user guide. The guide,
with installation, firewall notes and examples, is [build/README-package.md](build/README-package.md);
it is the `README.md` inside every package.

# For developers

fujishare is a TNFS server written in C# (.NET 10). MIT licence.

### Building

```
cd src/FujiShare
dotnet build -c Release
dotnet run -c Release -- .        # or: bin/Release/net10.0/fujishare .
```

For developers: building needs the .NET 10 SDK, and a program built this way (`bin/Release/...`)
needs the .NET 10 runtime to run. The packages need neither. `fujishare --help` lists all options.

Packages for every platform (into `dist/`); on Linux or macOS use `pwsh` (PowerShell 7) instead of `powershell`:

```
powershell -ExecutionPolicy Bypass -File build/publish.ps1                # all platforms
powershell -ExecutionPolicy Bypass -File build/publish.ps1 win-x64 linux-arm64
```

Each package is self-contained (the .NET runtime is inside, unused code trimmed away): about 6 MB
packed, 13 MB unpacked.

GitHub Actions (`.github/workflows/build.yml`) tests every push and pull request on Windows, Linux
and macOS (`tools/ci_test.sh`) and builds the packages (downloadable from the run's summary page).
A version tag publishes them as a release: set `<Version>` in `src/FujiShare/FujiShare.csproj`, then

```
git tag v0.1.0
git push origin v0.1.0
```

### Status (0.1.0)

Implemented:
- command-line options (`fujishare --help`)
- UDP and TCP on port 16384, all interfaces
- sessions: random ids, idle timeout, session limit, closing on TCP disconnect; a request for an unknown
  session answers `EBADSESSION` (0xFF) like tnfsd, so FujiNet mounts again by itself after a server restart
- retransmissions: a repeated request (same sequence number) gets the cached reply and is not executed again
- `MOUNT` (protocol version 1.2, optional user/password) and `UMOUNT`
- path safety: `..` cannot leave the shared directory, links pointing outside it are blocked,
  Windows device names (`CON`, `NUL`, `COM1`...) are refused, case-insensitive name lookup on case-sensitive
  file systems
- directories as FujiNet lists them: `OPENDIRX`/`READDIRX` (pattern, sort and filter options as in tnfsd:
  folders first, names sorted ignoring case, hidden and system entries skipped), `TELLDIR`/`SEEKDIR`/`CLOSEDIR`,
  8 open directories per session; names as set by the name mapping (see below)
- files: `STAT`, `OPEN`, `READ` (up to 512 bytes), `LSEEK` (set/current/end), `CLOSE`;
  16 open files per session; files stay usable by other programs
- writing with `--write`: `OPEN` with write, read/write, create, exclusive, truncate and append modes
  (create permissions are applied on Unix), `WRITE`; every write reaches the file before it is acknowledged.
  Without `--write` any mode that could change a file answers `EROFS`.
  Writing without `--auth` prints a warning at start-up
- with `--write` also `MKDIR` and `RENAME` (files and directories, also a change of letter case only);
  with `--allow-delete` also `UNLINK`, `RMDIR` (empty directories only) and `RENAME` onto an existing file,
  which replaces it (without `--allow-delete`: `EEXIST`). Deleting, renaming or removing a link affects the
  link itself, never what it points to; the mount point itself cannot be removed or renamed.
  `CHMOD` answers `ENOSYS`, as in tnfsd
- old-style commands of older clients: `OPENDIR`/`READDIR` (one name per reply, `.` and `..` first,
  hidden entries included, as in tnfsd) and `OPEN` 0x20 (translated to `OPEN` 0x29 as tnfsd does)
- `SIZE`/`FREE` (kilobytes) and `SIZE_BYTES`/`FREE_BYTES` (bytes): size and free space of the disk
  holding the share (tnfsd does not answer these)
- virtual disk image with `--atr`, optionally writable in memory, changes saved as ATR files (see below)
- request log in the console (errors in red), optional log file, Ctrl+C to stop;
  `READ`/`WRITE`/`LSEEK` are logged only with `-v`, `CLOSE` reports how many bytes were read and written

`CHMOD` and unknown commands answer `ENOSYS`.

### Names

Clients see names converted for the Atari; files on disk keep their own names. Every name a client
sees can be used to open, stat, rename or delete that file, and a name sent that does not exist yet
(a new file) is used on disk as sent.

- `--charset atascii` (default): accents dropped (`zażółć.txt` → `zazolc.txt`), other non-ASCII
  characters become `_`, and characters an Atari shows as graphics or screen controls are replaced
  (`{` `}` → `(` `)`, `~` → `-`, `` ` `` → `'`). `ascii`: only the first two. `utf8`: names unchanged.
- `--names 83`: 8.3 names, only letters, digits and `_` (`VeryLongFileName.xex` → `VERYLONG.XEX`);
  letter case upper unless `--case` says otherwise. `--names long` (default) keeps names long, case
  as on disk unless `--case upper|lower`.
- `--maxlen N` shortens longer names (long names only), keeping the extension.
- When two names come out the same, the name that was already like that keeps it and the others are
  numbered: `zazolc.txt` and `zażółć.txt` → `zazolc.txt`, `zazolc1.txt`; in 8.3 `VERYLONG.XEX`,
  `VERYLON1.XEX`, `VERYLON2.XEX`.
- Hidden files (dot names, Windows hidden attribute) are not listed unless the client asks or
  `--show-hidden` is given; the old `READDIR` lists them as tnfsd does.

### Virtual disk image (`--atr`)

With `--atr` every directory that holds files also shows a disk image named after the directory:
`GAMES.ATR` in `GAMES`, and in the root the shared folder's name (`fujishare --atr "D:\Atari"` shows
`Atari.ATR`, `fujishare --atr .` the current folder's name; a drive root shows its letter, `D.ATR`
for `D:\`, a network share its share name, and the Unix root `/` shows `FUJISHARE.ATR`). The name is
mapped like any other (`--names 83`: `Gry zręcznościowe` → `GRYZRECZ.ATR`). `--atr-name NAME` gives
one name for every directory instead. The image holds that directory's files, built when it is
listed or opened. Mount it in FujiNet like any ATR and an Atari DOS sees the files. The image holds
the directory's own files, not its subdirectories: each subdirectory has its own image.

- `--atr-format auto` (default): Atari DOS 2.0S if all files fit (64 files, 707 sectors), else
  DOS 2.5 enhanced density, else SpartaDOS (256-byte sectors, or 512 if that holds more).
  `dos2` (2.0S, 2.5 with `--atr-density ed`, 2.0D with `dd`), `mydos` (up to 64 files, up to 16 MB)
  and `sparta` (any number of files, up to 16 MB each, the image up to 32 MB) choose one.
- Disk and cassette images (`.ATR`, `.ATX`, `.XFD`, `.DCM`, `.PRO`, `.CAS`) are left out: a DOS
  cannot use them as files, and they would rarely fit. A folder holding only images shows no image.
- `--atr-filter "*.XEX;*.COM"` takes only matching files instead (it may name images too:
  `"*.ATR;*.XEX"`). Hidden and system files are left out, as in listings; files that do not fit are
  left out and named in the `-v` log.
- Names become 8.3 in upper case: accents dropped (`zażółć.txt` → `ZAZOLC.TXT`), other characters
  removed, a clash numbered (`GAMEWITH.XEX`, `GAMEWIT1.XEX`). DOS 2 and MyDOS names start with a letter.
- The image carries no DOS: booting from it shows BOOT ERROR. Boot a DOS from another drive and use
  the image as D2: (or boot SpartaDOS X from its cartridge).
- Opening the image copies all its sectors into memory: the Atari sees the folder as it was then,
  whatever happens to the files later (a file that changes while being copied makes the image be
  built again). Mount it again to see changes. Open images may take 512 MB together.
- Writing to the image (FujiNet mounts it R/W) is set by `--atr-write`, independent of `--write`:
  - `off` (default): opening it for writing answers `EROFS`.
  - `memory`: the image takes writes into its copy; the files in the folder never change, and the
    changes are gone when the image is closed (unmounted, the session ends).
  - `save`: as `memory`, and a changed image is also saved as an ATR file in its folder (or in
    `--atr-save DIR`), 3 seconds after the last write and when it is closed, always to the same file
    for one opening: `GAMES-20261212-153012.ATR`, named after the image and the time of the first
    change. Writing a sector back unchanged is not a change. A saved file is a disk image, so it is
    not put in the folder's virtual image; mount it like any ATR. This writes to the shared folder
    even without `--write`: choosing `save` allows it.

  The image cannot grow and its ATR header cannot change.
- With `--charset atascii` (default) the image's name, not its extension, is sent in inverse video,
  so it stands out in FujiNet CONFIG (`GAMES.ATR` with `GAMES` inverse). The characters go out as
  screen codes + 0x80, as CONFIG puts such bytes on the screen unchanged; the name a client sends
  back is turned back into the plain name, so the image opens either way. Other programs and the
  FujiNet web page show these characters as other symbols. `--atr-plain` sends the name plain.
- If a real file or folder already has the image's name, the image is numbered: a folder `Draconus`
  holding `Draconus.atr` shows `Draconus1.ATR` as its image, so no real file is hidden.

### Testing

`tools/tnfs_probe.py` is a small TNFS client (Python 3, no dependencies):

```
python3 tools/tnfs_probe.py                 # UDP, 127.0.0.1:16384
python3 tools/tnfs_probe.py --tcp
python3 tools/tnfs_probe.py --mount /GAMES=OK --mount /../=EACCES
python3 tools/tnfs_probe.py --list / --list /GAMES   # also print directory listings
python3 tools/tnfs_probe.py --get /GAMES/GAME.ATR    # read a file, print its size and SHA-256
python3 tools/tnfs_probe.py --write          # server started with --write; writes /_PROBE.TMP
python3 tools/tnfs_probe.py --write --delete # server with --write --allow-delete (test directory is removed)
python3 tools/tnfs_probe.py --atr /GAMES     # server with --atr: check the image GAMES.ATR in /GAMES
python3 tools/tnfs_probe.py --names-check 83 /   # server with --names 83: names valid, unique, each opens its file
python3 tools/tnfs_probe.py --get /GAMES/GAMES.ATR=games.atr   # save a file locally
```

`tools/ci_test.sh PATH-TO-fujishare` runs the probe against the server in the main configurations
(read-only, writing and deleting, `--atr`, `--names 83`, `--charset utf8`) on a test folder made by
`tools/make_test_share.py`; it is what GitHub Actions runs.

`tools/atr_check.py` reads an ATR (Atari DOS 2.0/2.5, MyDOS, SpartaDOS), lists its files and checks its
structure (sector chains and maps, VTOC/bitmap, free counts); `--compare DIR` also checks every file's
contents against the files in DIR:

```
python3 tools/atr_check.py games.atr --compare D:\atari\GAMES
```

End-to-end testing: Altirra with FujiNet-PC.

### Source layout

```
src/FujiShare/
  Program.cs                 start-up, banner, Ctrl+C
  Options.cs                 command-line options and help
  Log.cs                     coloured console log
  Protocol/Tnfs.cs           commands, status codes, packet parsing/building
  Server/TnfsServer.cs       UDP/TCP listeners and the single processing loop
  Server/CommandProcessor.cs TNFS command handlers
  Server/Session*.cs         session state and lifetime
  Server/NetworkInfo.cs      local addresses shown at start-up
  FileSystem/PathResolver.cs mapping TNFS paths to host paths safely
  FileSystem/DirectoryListing.cs  directory snapshots for OPENDIRX (filters, sorting, patterns)
  FileSystem/NameMapper.cs   name mapping per directory, both ways (--names, --case, --charset, --maxlen)
  FileSystem/Atr/            virtual disk image: AtrImage (layout, snapshot, AtrDisk: the opened
                             copy, writes, saving), AtrNames (8.3 names),
                             DosImageBuilder (DOS 2.0/2.5, MyDOS), SpartaImageBuilder, VirtualAtr (--atr)
tools/tnfs_probe.py          test client
tools/atr_check.py           ATR reader and checker
tools/ci_test.sh             server + probe in the main configurations (GitHub Actions)
tools/make_test_share.py     test folder for ci_test.sh
build/publish.ps1            packages for every platform into dist/
build/README-package.md      user guide, the README.md inside every package
.github/workflows/build.yml  tests, packages, releases
```
