# NtfsRecover

A Windows command-line tool that finds and recovers deleted files on NTFS drives.

- The source drive is opened **read-only**.
- Recovered files go to a **different drive** by default, so nothing still left on the source gets overwritten. If there is no other drive, you are asked first.
- Builds with the C# compiler that ships with Windows. Nothing else to install.

## Download

Get `NtfsRecover.exe` from the [Releases](../../releases) page.

## Usage

The tool reads the drive directly, so run it from an **administrator** Command Prompt or PowerShell. Running it with no arguments prints a short usage; `--help` shows everything.

<p align="center">
  <img width="900" alt="Recovering a deleted folder with NtfsRecover" src="https://github.com/user-attachments/assets/79d8035c-7648-4a9c-8afe-e52afda4f6fb" />
  <br>
  <sub>Recovering a deleted folder and putting the files back</sub>
</p>

### Examples

```powershell
# Give the full path of the deleted file: it is found and recovered in one step,
# then the tool offers to put it back where it was
.\NtfsRecover.exe C:\Users\me\Desktop\report.docx

# Give a folder (existing or deleted): every deleted file under it is recovered
# with its folder structure
.\NtfsRecover.exe C:\Users\me\Documents\Project

# Give a drive: the deleted files are listed, then you type the numbers to recover
# (e.g. 1,3,5-8 or a for all)
.\NtfsRecover.exe C:

# Narrow the list by name
.\NtfsRecover.exe C: --name .jpg

# Files deleted long ago: deep scan free space for photos and documents
.\NtfsRecover.exe C: --carve

# Look only in Windows previous versions (shadow copies)
.\NtfsRecover.exe C:\Users\me\Documents\report.docx --shadow
```

**Where files go:** by default to `<another drive>:\NtfsRecover-recovered`, picked automatically (a USB stick works). If there is no other drive, the tool asks before saving to the same drive, because that can overwrite other deleted files.

### Options

| Option | Description |
|---|---|
| `--name <text>` | Only files whose name contains this text |
| `--out <folder>` | Save to this folder instead of the automatic location |
| `--all` | Recover every match without asking |
| `--recover <n,...>` | Recover these MFT numbers without asking |
| `--limit <n>` | Max rows in the list (default 200, 0 = all) |
| `--path <path>` | For an image file: the path inside it |
| `--carve` | Deep scan of free space for JPG, PNG, PDF, ZIP and Office files |
| `--shadow` | Look only in Windows previous versions (shadow copies) |
| `--allow-same-drive` | Save to the source drive without asking (for scripts) |

Instead of a drive you can also pass a raw volume image file (for example one made with `dd`).

## How it works

NTFS keeps a record for every file in a table called the MFT. Deleting a file only marks its record as unused; the contents are not wiped right away. NtfsRecover reads the whole MFT, collects records marked as deleted, and reads the file contents back using the location data still stored in each record.

- **Small files (roughly under 700 bytes)** are stored inside the MFT record itself. They can often be recovered even on SSDs, as long as the record has not been reused yet.
- **Larger files** are read from their clusters on disk. The cluster bitmap (`$Bitmap`) shows whether those clusters have been taken by other files since, so the list says how much of each file is already overwritten before you recover it.
- **Heavily fragmented files** keep their location data in several pieces spread over extension records. The pieces are joined back in order; a piece that is gone is filled with zeros and reported.
- **Previous versions.** When the record is gone, Windows shadow copies (System Restore, backups) are checked for the same path. A file found there comes back whole and with its name.
- **Deep scan (`--carve`).** For files deleted long ago, free clusters are scanned for JPEG, PNG, PDF and ZIP (also DOCX/XLSX/PPTX) headers, and each format is followed to its end marker.

On SSDs, TRIM usually wipes freed clusters quickly; when the recovered content is all zeros, the tool tells you so.

## Limitations

- NTFS only (no FAT32 / exFAT).
- NTFS-compressed and EFS-encrypted files are detected and skipped.
- A deep scan recovers only files stored in one piece and does not know their names.
- Previous versions exist only when System Protection or a backup made shadow copies of the drive.

## Building

```powershell
.\build.ps1
```

This produces `NtfsRecover.exe` in the same folder.

## Testing

`test\MakeTestImage.cs` builds a small NTFS image containing several kinds of deleted files.

```powershell
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /out:test\MakeTestImage.exe test\MakeTestImage.cs
test\MakeTestImage.exe test\test.img
.\NtfsRecover.exe test\test.img --recover-all --out test\out
.\NtfsRecover.exe test\test.img --carve --out test\out
```

## License

Copyright (c) 2026 Jylees. All rights reserved.

The source code is published for viewing only. Copying, modifying, redistributing, or commercial use requires prior written permission. See [LICENSE](LICENSE) for details.
