# NTFSRecover

**Made by [Jyle2.kr](https://github.com/lwd20)** · Version 1.0.0 · Windows 10 / 11

Finds and recovers deleted files on Windows drives: NTFS, FAT32 and exFAT (USB sticks, SD cards, camera cards). It comes in two forms:

- **NTFSRecoverGUI.exe**: a window that looks like File Explorer. Deleted files sit in their original folders. Tick the files you want, check them in the preview, and press **Recover**.
- **NTFSRecover.exe**: the same engine on the command line.

![A folder deleted in cmd, then recovered with NTFSRecoverGUI](docs/demo.gif)

Both are safe to use:

- The source drive is only read, never written.
- Recovered files go to a **different drive** by default, so nothing still on the source gets overwritten.
- They are built with the C# compiler that ships with Windows, so there is nothing else to install.

<p align="center"><img width="900" alt="NTFSRecover" src="https://github.com/user-attachments/assets/79d8035c-7648-4a9c-8afe-e52afda4f6fb" /><br><sub>Recovering a deleted folder and putting the files back</sub></p>

## Download

Get `NTFSRecover-1.0.0.zip` from the [Releases](../../releases) page. It has both programs. Unzip it and run either one; nothing is installed.

## The windowed version

Start `NTFSRecoverGUI.exe`, then:

1. Pick the drive and press **Scan**. Reading a drive needs administrator rights; the app offers to restart itself as administrator.
2. Browse the folder tree. Deleted folders are shown in red, and files whose folder is unknown are under *Unknown location*.
3. Select a file to preview it: pictures, text, or the first bytes of anything else.
4. Tick files or whole folders, then press **Recover selected**.

While a task runs, a bar above the list shows its progress, the time left and when it will finish. The estimate comes from the speed measured over the last seconds. **Cancel** (or Esc) stops any task; a file being written at that moment is removed, not left half-written.

Each file gets a **Chance** rating:

| Chance | Meaning |
|---|---|
| High | The space the file used has not been reused |
| Overwritten N% | That share of the file now belongs to other files |
| Zeroed | The content is already wiped (SSD TRIM) |
| In Recycle Bin | Still in the Recycle Bin and can be copied out whole |

Other features:

- **Filters**: by date (today, 7 days, 30 days, a year), by type (photos, videos, audio, documents, archives), by size, and *Recoverable only*.
- **Recycle Bin**: items still in the bin appear in their own tree node with their original paths.
- **Check after recovery**: each recovered file is checked against its format (for example, a JPEG must start with `FF D8` and end with `FF D9`). A mismatch means other data has taken its place.
- **Report**: every recovery writes a CSV file (it opens in Excel) listing each file, where it came from, where it went and any problem.
- **Put back where they were**: copies the recovered files to their original folders without replacing anything.
- **Deep scan**: searches free space for files whose records are gone. It finds JPG, PNG, TIFF, camera RAW (CR2, NEF, ARW, ...), PDF, ZIP, Office (DOCX/XLSX/PPTX and the older DOC/XLS/PPT), HWP, MP4/MOV/HEIC and MP3.
- **Previous versions**: looks for the file in Windows shadow copies (System Restore and backups).
- **File > Create disk image**: copies the whole drive into one file on another drive, so you can recover from the copy and leave the drive untouched.
- **File > Save / Open scan results**: lets you reopen a large drive later without scanning it again.

## The command-line version

Run it from an **administrator** Command Prompt or PowerShell. With no arguments it prints a short usage; `--help` shows everything.

<p align="center">
  <img width="900" alt="Recovering a deleted folder with NTFSRecover" src="https://github.com/user-attachments/assets/79d8035c-7648-4a9c-8afe-e52afda4f6fb" />
  <br>
  <sub>Recovering a deleted folder and putting the files back</sub>
</p>

### Examples

```powershell
# Give the full path of the deleted file: it is found and recovered in one step,
# then the tool offers to put it back where it was
.\NTFSRecover.exe C:\Users\me\Desktop\report.docx

# Give a folder (existing or deleted): every deleted file under it is recovered
# with its folder structure
.\NTFSRecover.exe C:\Users\me\Documents\Project

# Give a drive: the deleted files are listed, then you type the numbers to recover
# (e.g. 1,3,5-8 or a for all)
.\NTFSRecover.exe E:

# Photos deleted in the last 3 days on an SD card
.\NTFSRecover.exe F: --type photos --days 3

# Deep scan of free space for files whose records are gone
.\NTFSRecover.exe E: --carve

# Copy the whole drive to an image first, then recover from the copy
.\NTFSRecover.exe F: --save-image D:\sdcard.img
.\NTFSRecover.exe D:\sdcard.img
```

**Where files go:** by default to `<another drive>:\NTFSRecover-recovered`, picked automatically (a USB stick works). If there is no other drive, the tool asks before saving to the same drive, because that can overwrite other deleted files.

### Options

| Option | Description |
|---|---|
| `--name <text>` | Only files whose name contains this text |
| `--days <n>` | Only files changed in the last n days |
| `--type <kind>` | Only `photos`, `videos`, `audio`, `documents` or `archives` |
| `--out <folder>` | Save to this folder instead of the automatic location |
| `--all` | Recover every match without asking |
| `--recover <n,...>` | Recover these numbers (MFT or ID column) without asking |
| `--limit <n>` | Max rows in the list (default 200, 0 = all) |
| `--path <path>` | For an image file: the path inside it |
| `--carve` | Deep scan of free space (formats listed above) |
| `--shadow` | Look only in Windows previous versions (shadow copies) |
| `--save-image <file>` | Copy the whole drive into an image file and stop |
| `--allow-same-drive` | Save to the source drive without asking (for scripts) |

Instead of a drive you can also pass a raw volume image file (for example one made with `--save-image` or `dd`).

## How it works

Deleting a file usually removes only its entry, not its content. NTFSRecover reads the file system's own records for entries marked as deleted and reads the content back from where those records say it was.

- **NTFS** keeps a record for every file in the MFT. Small files (roughly under 700 bytes) live inside the record itself, so they can often be recovered even on SSDs. Larger files are read from their clusters, and the cluster bitmap (`$Bitmap`) shows how much of each file has since been taken by other files. Heavily fragmented files keep their location data in several extension records; the pieces are joined back in order.
- **FAT32** marks a deleted entry with `E5` and frees the file's cluster chain. The long file name survives, and the lost first letter of the short name is restored from the long name's checksum. Since the chain is gone, a file is read as one contiguous run from its first cluster, which is how most files on camera cards and USB sticks are stored.
- **exFAT** clears the "in use" bit of a deleted entry but keeps the name, size and first cluster. Files written in one piece (the common case) come back whole.
- **Deep scan** reads free clusters looking for known file headers and follows each format to its end (end markers for JPEG/PNG/PDF/ZIP, the box structure for MP4/MOV, the sector tables for DOC/XLS/PPT/HWP, the frame chain for MP3, the image directories for TIFF and RAW).

On SSDs, TRIM usually wipes freed clusters quickly. The app checks the first cluster of each file before you recover it and marks wiped ones as *Zeroed*.

## Limitations

- NTFS-compressed and EFS-encrypted files are detected and skipped.
- On FAT32, a fragmented deleted file comes back only up to its first gap, because the chain that linked the pieces is erased on delete. The format check after recovery points these out.
- A deep scan recovers only files stored in one piece and does not know their names.
- Previous versions exist only when System Protection or a backup made shadow copies of the drive.
- The programs are not code-signed, so Windows SmartScreen may warn the first time you run them (More info > Run anyway).

## Building

```powershell
.\build.ps1        # NTFSRecover.exe
.\build-gui.ps1    # NTFSRecoverGUI.exe
```

`make-icon.ps1` redraws `app.ico` if you change the icon.

## Testing

`test\MakeTestImage.cs` builds a small NTFS image with several kinds of deleted files, plus free-space samples for the deep scan.

```powershell
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /out:test\MakeTestImage.exe test\MakeTestImage.cs
test\MakeTestImage.exe test\test.img
.\NTFSRecover.exe test\test.img --all --out test\out
.\NTFSRecover.exe test\test.img --carve --out test\out
```

FAT32 and exFAT test images can be made on Linux or WSL with `mkfs.vfat` / `mkfs.exfat`: mount the image, copy files in, delete some, and unmount.

## License

**NTFSRecover** is written and maintained by **Jyle2.kr** ([@lwd20](https://github.com/lwd20)).

Copyright (c) 2026 Jylees. All rights reserved.

The source code is published for viewing only. Copying, modifying, redistributing, or commercial use requires prior written permission. See [LICENSE](LICENSE) for details.
