# fujishare

Share a folder from your PC, Mac or Raspberry Pi with your Atari 8-bit through FujiNet, and **use
every folder as a disk in Atari DOS**.

Put your games, demos and utilities (`.ATR`, `.XEX`, `.CAS`...) in a folder, start fujishare in it,
and the folder shows up in FujiNet as a host: browse it from the Atari, mount disk images, load
programs. With `--atr` each folder also shows a disk image made from its files (`GAMES.ATR` in
`GAMES`): mount it as D2: and your files are on an Atari disk, with no ATR tools and no copying.
No server to install or configure, no copying to an SD card: drop a new file in the folder and the
Atari sees it at once.

## Quick start

1. Install fujishare (see Installation below).
2. Open a terminal in the folder with your Atari files and run:

   ```
   fujishare .
   ```

3. fujishare shows the address to use:

   ```
   FujiNet  192.168.31.154  (Ethernet)
   ```

4. On the Atari, in the FujiNet CONFIG screen (or in the FujiNet web page), enter that address in a
   free **host slot**. Select the slot and browse your folder; mount a disk image in a drive slot and
   boot.

5. To have your files on an Atari disk too, start fujishare with `fujishare --atr .`; each folder
   then shows a disk image named after it (see below).

Press Ctrl+C to stop. If several addresses are listed, use the first one; addresses marked
"no gateway" usually belong to virtual adapters and will not work.

## What you can do

**Use every folder as a disk in Atari DOS.** With `--atr` every folder also shows a disk
image named after it, made on the fly from the files in that folder: `GAMES.ATR` in `GAMES`,
`Gry zrecznosciowe.ATR` in `Gry zręcznościowe`. Boot your DOS from another drive, mount the image as
D2:, and the folder's files are there. In the FujiNet CONFIG screen the image's name is shown in
inverse video, so you can tell it from real disk images (`--atr-plain` turns that off):

```
fujishare --atr .
fujishare --atr --atr-filter "*.XEX;*.COM" .      # only programs
```

The image is Atari DOS 2.0S when the files fit (64 files, about 88 KB), DOS 2.5 enhanced density
when they fit there, and SpartaDOS otherwise (any number of files, up to 32 MB). Choose one with
`--atr-format dos2|mydos|sparta`. The image has no DOS on it: booting from it gives BOOT ERROR.
Disk and cassette images in the folder (`.ATR`, `.XFD`, `.CAS`...) are not put in it (name them in
`--atr-filter` if you want them). Each subfolder has its own image; if a folder already holds a file
of the image's name (`Draconus.atr` in `Draconus`), the image is numbered (`Draconus1.ATR`).

The image shows the folder as it was when you mounted it; mount it again to see newer files.

**You can let the Atari write to it, too.** The files in your folder never change; choose what
happens to the changes when you mount the image R/W:

```
fujishare --atr .                       # writing to the image fails (the safe default)
fujishare --atr --atr-write memory .    # the Atari can write; the changes are gone when you unmount
fujishare --atr --atr-write save .      # ...and a changed image is saved as an ATR file
```

With `save` the changed image appears next to it, named after it and the time
(`GAMES-20261212-153012.ATR`), a few seconds after the Atari stops writing: mount it later or open
it in an ATR tool to take the files out. `--atr-save D:\Atari\Saved` puts these files in another
folder.

**Play and load from your folder** (read-only, the safe default):

```
fujishare .
```

**Let the Atari save**, for example to a disk image mounted read/write (high scores, documents,
your own programs). Set a user name and password, which you then enter in the FujiNet host slot:

```
fujishare -w -a atari:secret .
```

Add `--allow-delete` to also let the Atari delete files and folders.

**Names the Atari can show.** File names are adjusted for the Atari; the files themselves keep
their names:

- Polish and other accented letters lose their accents (`zażółć.xex` shows as `zazolc.xex`),
  characters the Atari would show as graphics are replaced, other characters become `_`.
- `--names 83` gives DOS-style 8.3 names in capitals (`VeryLongGameName.xex` → `VERYLONG.XEX`), handy
  for old programs that expect them. `--maxlen 20` just shortens long names.
- If two names come out the same, the next ones are numbered: `ZAZOLC.TXT`, `ZAZOLC1.TXT`.

## Installation

Each package holds one program file; nothing else is needed (no .NET or other runtime).

**Windows** (`win-x64`; `win-arm64` for ARM computers): unpack `fujishare.exe` to a folder such as
`%LOCALAPPDATA%\Programs\fujishare` and add that folder to your PATH. In PowerShell (no administrator
rights needed):

```
$d = "$env:LOCALAPPDATA\Programs\fujishare"
[Environment]::SetEnvironmentVariable('Path', [Environment]::GetEnvironmentVariable('Path', 'User') + ";$d", 'User')
```

Open a new terminal afterwards. The first time fujishare runs, Windows Firewall asks about network
access: allow it for **private networks**, or FujiNet cannot connect. If you cancelled that
question, allow fujishare in Windows Security > Firewall & network protection > Allow an app through
firewall. Windows may also warn about an "unknown publisher": choose More info > Run anyway.

**Linux and Raspberry Pi** (`linux-x64` for PCs, `linux-arm64` for 64-bit Raspberry Pi OS,
`linux-arm` for 32-bit; Raspberry Pi 2 or newer, or Zero 2 W):

```
tar -xzf fujishare-*-linux-*.tar.gz fujishare
mkdir -p ~/.local/bin && mv fujishare ~/.local/bin/ && chmod +x ~/.local/bin/fujishare
```

If a firewall is on, open port 16384 for UDP and TCP (for example `sudo ufw allow 16384`).

**macOS** (`osx-arm64` for Apple Silicon M1 and newer, `osx-x64` for Intel Macs):

```
tar -xzf fujishare-*-osx-*.tar.gz fujishare
chmod +x fujishare && codesign --force -s - fujishare && xattr -d com.apple.quarantine fujishare
mkdir -p ~/bin && mv fujishare ~/bin/
```

Add `~/bin` to your PATH if it is not there (`echo 'export PATH="$HOME/bin:$PATH"' >> ~/.zshrc`).
The `codesign` and `xattr` lines let macOS run a program downloaded from the internet (`xattr` may
say the attribute is missing; that is fine). The first time you share a folder in Documents, Desktop
or Downloads, macOS asks whether Terminal may access it.

## Good to know

- Keep fujishare on your home network. Without `-a` anyone who can reach your computer can read
  the folder, and with `-w` change it; passwords are not encrypted, so do not expose it to the
  internet.
- Only the folder you start it in (and its subfolders) is shared, nothing above it.
- If FujiNet cannot connect: check the address, the firewall, and that the Atari's FujiNet and the
  computer are on the same network. Run with `-v` to see every request FujiNet makes.
- `fujishare --help` lists all options.

fujishare is free software under the MIT licence (see LICENSE).
