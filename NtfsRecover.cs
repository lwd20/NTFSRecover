/*
 * NtfsRecover - deleted file recovery for NTFS
 *
 * Copyright (c) 2026 Jylees. All rights reserved.
 * This file is published for viewing only. See LICENSE in the repository for terms.
 *
 * Walks the whole MFT, collects file records whose "in use" flag is cleared,
 * and reads the content back using the $DATA information left in each record.
 * The source volume is only read.
 *
 * Structures used: boot sector (BPB), FILE record header, $STANDARD_INFORMATION (0x10),
 *                  $ATTRIBUTE_LIST (0x20), $FILE_NAME (0x30), $DATA (0x80), data runs.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NtfsRecover
{
    interface IRawSource : IDisposable
    {
        byte[] Read(long offset, int count);
    }

    // A raw volume image (e.g. made with dd). Reads past the end return zeros.
    class ImageSource : IRawSource
    {
        readonly FileStream fs;
        public ImageSource(string path)
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        public byte[] Read(long offset, int count)
        {
            byte[] buf = new byte[count];
            if (offset < 0 || offset >= fs.Length) return buf;
            fs.Seek(offset, SeekOrigin.Begin);
            int total = 0;
            while (total < count)
            {
                int n = fs.Read(buf, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return buf;
        }
        public void Dispose() { fs.Dispose(); }
    }

    // Opens a volume directly, like \\.\C:. This needs administrator rights.
    // .NET FileStream refuses device paths, so CreateFile/ReadFile are used as they are.
    // Device reads must be sector aligned, so reads are widened to 4K and trimmed.
    class VolumeSource : IRawSource
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFilePointerEx(SafeFileHandle h, long distance, out long newPos, uint method);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle h, byte[] buffer, int toRead, out int read, IntPtr overlapped);

        const uint GENERIC_READ = 0x80000000;
        const uint FILE_SHARE_READ_WRITE = 3;
        const uint OPEN_EXISTING = 3;
        const int Align = 4096;
        readonly SafeFileHandle h;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FlushFileBuffers(SafeFileHandle h);
        const uint GENERIC_WRITE = 0x40000000;

        public VolumeSource(char letter)
        {
            // The MFT change from a file deleted moments ago may still be only in the cache,
            // so flush the volume first (FlushFileBuffers on a volume handle flushes all of it; needs admin).
            // A busy system drive can take long to flush, so wait at most 10 seconds and carry on.
            Console.Write("[*] Flushing the disk cache... ");
            var flusher = new System.Threading.Thread(() =>
            {
                using (var w = CreateFile(@"\\.\" + letter + ":", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (!w.IsInvalid) FlushFileBuffers(w);
                }
            });
            flusher.IsBackground = true;
            flusher.Start();
            Console.WriteLine(flusher.Join(10000) ? "done" : "took over 10 s, skipped");
            h = CreateFile(@"\\.\" + letter + ":", GENERIC_READ, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 5)
                    throw new UnauthorizedAccessException("Reading a drive needs administrator rights. Open Command Prompt or PowerShell with 'Run as administrator' and try again.");
                throw new IOException("Cannot open drive " + letter + ": (error code " + err + ").");
            }
        }

        public byte[] Read(long offset, int count)
        {
            long start = offset / Align * Align;
            long end = (offset + count + Align - 1) / Align * Align;
            int len = (int)(end - start);
            byte[] tmp = new byte[len];
            long np;
            int got = 0;
            if (SetFilePointerEx(h, start, out np, 0))
            {
                if (!ReadFile(h, tmp, len, out got, IntPtr.Zero)) got = 0;
            }
            byte[] result = new byte[count];
            int skip = (int)(offset - start);
            int avail = Math.Max(0, Math.Min(count, got - skip));
            if (avail > 0) Buffer.BlockCopy(tmp, skip, result, 0, avail);
            return result;
        }

        public void Dispose() { h.Dispose(); }
    }

    class Run
    {
        public long Lcn;      // -1 = sparse, -2 = location lost (filled with zeros)
        public long Length;   // in clusters
    }

    // One piece of a non-resident $DATA attribute. A heavily fragmented file keeps
    // its run list in several pieces, spread over the base record and extension records.
    class Seg
    {
        public long StartVcn;
        public long Size = -1;   // real size, only known in the piece that starts at VCN 0
        public List<Run> Runs;
        public bool Compressed, Encrypted;
    }

    class Rec
    {
        public long No;
        public ushort Seq;
        public bool InUse, IsDir, HasAttrList, HasData, Resident;
        public bool IsExtension;            // an extension record that belongs to BaseNo
        public long BaseNo;
        public ushort BaseSeq;
        public List<Seg> Segs;
        public bool Compressed, Encrypted;
        public long LostClusters;           // clusters whose location could not be found
        public string Name;
        public int NameSpace = -1;
        public long ParentNo;
        public ushort ParentSeq;
        public DateTime? Modified;
        public long DataSize;
        public byte[] ResidentData;
        public List<Run> Runs;
        public string Path;       // for display (marks deleted folders)
        public string CleanPath;  // for matching (\Users\me\test.txt), null when the path is unknown
    }

    class DirInfo
    {
        public string Name;
        public long ParentNo;
        public ushort ParentSeq;
        public ushort Seq;
        public bool InUse;
    }

    class Ntfs
    {
        public const long RootRecord = 5;
        readonly IRawSource src;
        public int BytesPerSector, ClusterSize, RecordSize;
        public long MftLcn, TotalClusters;

        public Ntfs(IRawSource source)
        {
            src = source;
            byte[] b = src.Read(0, 512);
            if (Encoding.ASCII.GetString(b, 3, 8) != "NTFS    ")
                throw new InvalidDataException("This is not an NTFS volume (FAT32, exFAT and others are not supported).");
            BytesPerSector = BitConverter.ToUInt16(b, 0x0B);
            int spc = b[0x0D];
            if (spc > 0x80) spc = 1 << (256 - spc);
            ClusterSize = BytesPerSector * spc;
            ClusterSizeHint = ClusterSize;
            long totalSectors = BitConverter.ToInt64(b, 0x28);
            TotalClusters = totalSectors / spc;
            MftLcn = BitConverter.ToInt64(b, 0x30);
            sbyte c = (sbyte)b[0x40];
            RecordSize = c > 0 ? c * ClusterSize : 1 << (-c);
            if (BytesPerSector < 256 || ClusterSize <= 0 || RecordSize < 512 || RecordSize > 65536)
                throw new InvalidDataException("The boot sector values are not valid.");
        }

        static ushort U16(byte[] b, int o) { return BitConverter.ToUInt16(b, o); }
        static uint U32(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }

        // In a FILE record the last 2 bytes of every 512-byte block are replaced by the USN.
        // The original bytes are kept in the update sequence array in the header; put them back.
        // A USN mismatch means a half-written record, which is dropped.
        public static bool ApplyFixup(byte[] r, int off, int recSize)
        {
            if (r[off] != 'F' || r[off + 1] != 'I' || r[off + 2] != 'L' || r[off + 3] != 'E') return false;
            int usaOff = U16(r, off + 4), usaCnt = U16(r, off + 6);
            if (usaCnt < 2 || usaOff + usaCnt * 2 > recSize) return false;
            ushort usn = U16(r, off + usaOff);
            for (int i = 1; i < usaCnt; i++)
            {
                int p = off + i * 512 - 2;
                if (p + 2 > off + recSize) break;
                if (U16(r, p) != usn) return false;
                r[p] = r[off + usaOff + 2 * i];
                r[p + 1] = r[off + usaOff + 2 * i + 1];
            }
            return true;
        }

        // Data runs: 1 header byte (low 4 bits = length field size, high 4 bits = offset field size).
        // The offset is signed and relative to the previous run; an offset size of 0 is a sparse run.
        public static List<Run> DecodeRuns(byte[] b, int off, int limit)
        {
            var runs = new List<Run>();
            long lcn = 0;
            while (off < limit)
            {
                byte h = b[off];
                if (h == 0) break;
                int ls = h & 0x0F, os = h >> 4;
                off++;
                if (ls == 0 || ls > 8 || os > 8 || off + ls + os > limit) break;
                long len = 0;
                for (int i = 0; i < ls; i++) len |= (long)b[off + i] << (8 * i);
                off += ls;
                if (os == 0)
                {
                    runs.Add(new Run { Lcn = -1, Length = len });
                }
                else
                {
                    long delta = 0;
                    for (int i = 0; i < os; i++) delta |= (long)b[off + i] << (8 * i);
                    if (os < 8 && (b[off + os - 1] & 0x80) != 0) delta |= -1L << (8 * os);
                    off += os;
                    lcn += delta;
                    runs.Add(new Run { Lcn = lcn, Length = len });
                }
            }
            return runs;
        }

        // Parses one record after fixup.
        // Extension records (non-zero base reference) are returned with IsExtension set;
        // only their $DATA pieces matter, and they are joined to the base record later.
        public static Rec Parse(byte[] r, int baseOff, int recSize, long no)
        {
            ulong baseRef = BitConverter.ToUInt64(r, baseOff + 0x20);
            int flags = U16(r, baseOff + 0x16);
            var x = new Rec { No = no, Seq = U16(r, baseOff + 0x10), InUse = (flags & 1) != 0, IsDir = (flags & 2) != 0 };
            if ((baseRef & 0xFFFFFFFFFFFFUL) != 0)
            {
                x.IsExtension = true;
                x.BaseNo = (long)(baseRef & 0xFFFFFFFFFFFFUL);
                x.BaseSeq = (ushort)(baseRef >> 48);
            }
            int end = baseOff + recSize;
            int off = baseOff + U16(r, baseOff + 0x14);
            while (off + 0x18 <= end)
            {
                uint type = U32(r, off);
                if (type == 0xFFFFFFFF) break;
                int len = (int)U32(r, off + 4);
                if (len < 0x18 || off + len > end) break;
                bool nonRes = r[off + 8] != 0;
                int nameLen = r[off + 9];
                int co = off + U16(r, off + 0x14);
                int cs = (int)U32(r, off + 0x10);
                bool resOk = !nonRes && cs >= 0 && co + cs <= off + len;

                if (type == 0x10 && resOk && cs >= 0x10)
                {
                    x.Modified = FromFileTime(BitConverter.ToInt64(r, co + 0x08));
                }
                else if (type == 0x20)
                {
                    x.HasAttrList = true;
                }
                else if (type == 0x30 && resOk && cs >= 0x42)
                {
                    // With several names (8.3 short names etc.), prefer one that is not in the DOS namespace (2)

                    int nl = r[co + 0x40], ns = r[co + 0x41];
                    bool better = x.Name == null || (x.NameSpace == 2 && ns != 2);
                    if (better && co + 0x42 + nl * 2 <= co + cs)
                    {
                        ulong pref = BitConverter.ToUInt64(r, co);
                        x.ParentNo = (long)(pref & 0xFFFFFFFFFFFFUL);
                        x.ParentSeq = (ushort)(pref >> 48);
                        x.Name = Encoding.Unicode.GetString(r, co + 0x42, nl * 2);
                        x.NameSpace = ns;
                    }
                }
                else if (type == 0x80 && nameLen == 0)
                {
                    // The unnamed $DATA is the file content (named ones are alternate data streams).
                    // Small files live inside the record (resident), so they often survive even on SSDs.

                    if (!nonRes)
                    {
                        if (resOk)
                        {
                            x.HasData = true;
                            x.Resident = true;
                            x.DataSize = cs;
                            x.ResidentData = new byte[cs];
                            Buffer.BlockCopy(r, co, x.ResidentData, 0, cs);
                        }
                    }
                    else if (len >= 0x40)
                    {
                        int attrFlags = U16(r, off + 0x0C);
                        var seg = new Seg
                        {
                            StartVcn = BitConverter.ToInt64(r, off + 0x10),
                            Runs = DecodeRuns(r, off + U16(r, off + 0x20), off + len),
                            Compressed = (attrFlags & 0x00FF) != 0,
                            Encrypted = (attrFlags & 0x4000) != 0,
                        };
                        if (seg.StartVcn == 0) seg.Size = BitConverter.ToInt64(r, off + 0x30);
                        if (x.Segs == null) x.Segs = new List<Seg>();
                        x.Segs.Add(seg);
                        if (seg.StartVcn == 0)
                        {
                            x.HasData = true;
                            x.DataSize = seg.Size;
                            x.Runs = seg.Runs;
                            x.Compressed = seg.Compressed;
                            x.Encrypted = seg.Encrypted;
                        }
                    }
                }
                off += len;
            }
            return x;
        }

        static DateTime? FromFileTime(long ft)
        {
            try { return ft > 0 ? (DateTime?)DateTime.FromFileTimeUtc(ft).ToLocalTime() : null; }
            catch { return null; }
        }

        // $MFT itself can be fragmented, so follow the run list of record 0.
        // A record can straddle a run boundary, so leftover bytes are carried over.
        public void ScanMft(Action<Rec> onRecord, Action<long, long> progress)
        {
            byte[] r0 = src.Read(MftLcn * ClusterSize, RecordSize);
            if (!ApplyFixup(r0, 0, RecordSize)) throw new InvalidDataException("Could not read the $MFT record.");
            Rec mft = Parse(r0, 0, RecordSize, 0);
            if (mft == null || mft.Runs == null || mft.Runs.Count == 0) throw new InvalidDataException("Could not find where the $MFT is stored.");

            long totalRecords = mft.DataSize / RecordSize;
            long recNo = 0;
            byte[] carry = new byte[0];
            const int Chunk = 1 << 20;
            foreach (Run run in mft.Runs)
            {
                if (recNo >= totalRecords) break;
                long runBytes = run.Length * ClusterSize;
                for (long done = 0; done < runBytes && recNo < totalRecords; )
                {
                    int n = (int)Math.Min(Chunk, runBytes - done);
                    byte[] chunk = run.Lcn < 0 ? new byte[n] : src.Read(run.Lcn * ClusterSize + done, n);
                    done += n;
                    byte[] data = chunk;
                    if (carry.Length > 0)
                    {
                        data = new byte[carry.Length + chunk.Length];
                        Buffer.BlockCopy(carry, 0, data, 0, carry.Length);
                        Buffer.BlockCopy(chunk, 0, data, carry.Length, chunk.Length);
                    }
                    int pos = 0;
                    while (pos + RecordSize <= data.Length && recNo < totalRecords)
                    {
                        if (ApplyFixup(data, pos, RecordSize))
                        {
                            Rec rec = Parse(data, pos, RecordSize, recNo);
                            if (rec != null) onRecord(rec);
                        }
                        pos += RecordSize;
                        recNo++;
                        if ((recNo & 0xFFFF) == 0 && progress != null) progress(recNo, totalRecords);
                    }
                    int left = data.Length - pos;
                    carry = new byte[left];
                    if (left > 0) Buffer.BlockCopy(data, pos, carry, 0, left);
                }
            }
            if (progress != null) progress(recNo, totalRecords);
        }

        // Writes the content to output. Returns whether any non-zero byte was seen.
        // SSDs often return zeros for TRIMmed clusters, so this tells "already erased" apart.
        public bool ExtractTo(Rec rec, Stream output, out string problem)
        {
            problem = null;
            if (rec.Resident)
            {
                output.Write(rec.ResidentData, 0, rec.ResidentData.Length);
                return !AllZero(rec.ResidentData, rec.ResidentData.Length);
            }
            bool nonZero = false;
            long remaining = rec.DataSize;
            const int Chunk = 1 << 20;
            foreach (Run run in rec.Runs)
            {
                if (remaining <= 0) break;
                long runBytes = Math.Min(run.Length * ClusterSize, remaining);
                if (run.Lcn >= 0 && (run.Lcn + run.Length) > TotalClusters)
                {
                    problem = "cluster location is outside the volume (damaged record)";
                    return nonZero;
                }
                if (run.Lcn == -2) problem = (rec.LostClusters * ClusterSize) + " bytes could not be located and were filled with zeros";
                for (long done = 0; done < runBytes; )
                {
                    int n = (int)Math.Min(Chunk, runBytes - done);
                    byte[] buf = run.Lcn < 0 ? new byte[n] : src.Read(run.Lcn * ClusterSize + done, n);
                    if (!nonZero && run.Lcn >= 0 && !AllZero(buf, n)) nonZero = true;
                    output.Write(buf, 0, n);
                    done += n;
                }
                remaining -= runBytes;
            }
            if (remaining > 0) problem = remaining + " bytes could not be filled (location data missing)";
            return nonZero;
        }

        static bool AllZero(byte[] b, int n)
        {
            for (int i = 0; i < n; i++) if (b[i] != 0) return false;
            return true;
        }

        // ---- Fragmented files -------------------------------------------
        // Joins the $DATA pieces from the base record and its extension records, in VCN order.
        // A deleted record has its sequence number bumped by one, while its extension records
        // still point to the old number, so both are accepted. Gaps become "lost" runs.
        public static void MergeSegments(Rec r, List<Rec> exts)
        {
            var segs = new List<Seg>();
            if (r.Segs != null) segs.AddRange(r.Segs);
            if (exts != null)
                foreach (Rec e in exts)
                    if (e.Segs != null && (e.BaseSeq == r.Seq || (ushort)(e.BaseSeq + 1) == r.Seq))
                        segs.AddRange(e.Segs);
            if (segs.Count == 0) return;
            segs.Sort((a, b) => a.StartVcn.CompareTo(b.StartVcn));

            var runs = new List<Run>();
            long vcn = 0;
            r.LostClusters = 0;
            foreach (Seg s in segs)
            {
                if (s.StartVcn < vcn) continue;   // duplicate piece
                if (s.StartVcn > vcn)
                {
                    runs.Add(new Run { Lcn = -2, Length = s.StartVcn - vcn });
                    r.LostClusters += s.StartVcn - vcn;
                }
                runs.AddRange(s.Runs);
                long len = 0;
                foreach (Run run in s.Runs) len += run.Length;
                vcn = s.StartVcn + len;
                if (s.StartVcn == 0)
                {
                    r.HasData = true;
                    r.DataSize = s.Size;
                    r.Compressed = s.Compressed;
                    r.Encrypted = s.Encrypted;
                }
            }
            if (!r.HasData) return;   // the first piece is gone, so the size is unknown
            r.Runs = runs;
            long need = (r.DataSize + ClusterSizeHint - 1) / ClusterSizeHint;
            if (vcn < need) r.LostClusters += need - vcn;
        }

        // MergeSegments is static, so the cluster size is shared through this field.
        public static long ClusterSizeHint = 4096;

        // ---- Cluster bitmap ---------------------------------------------
        // $Bitmap (record 6) has one bit per cluster: 1 = in use. It tells whether the
        // clusters of a deleted file have been taken by another file since, and which
        // clusters are free for carving.

        byte[] bitmap;
        public bool HasBitmap { get { return bitmap != null; } }

        public void LoadBitmap()
        {
            byte[] raw = src.Read(MftLcn * ClusterSize + 6 * (long)RecordSize, RecordSize);
            if (!ApplyFixup(raw, 0, RecordSize)) return;
            Rec b = Parse(raw, 0, RecordSize, 6);
            if (b == null || !b.HasData) return;
            using (var ms = new MemoryStream())
            {
                string problem;
                ExtractTo(b, ms, out problem);
                if (problem == null) bitmap = ms.ToArray();
            }
        }

        public bool InUse(long lcn)
        {
            if (bitmap == null || lcn < 0) return false;
            long i = lcn >> 3;
            return i >= bitmap.Length || (bitmap[i] & (1 << (int)(lcn & 7))) != 0;
        }

        // Percent of the file's clusters now used by something else, or -1 when unknown.
        public int OverwrittenPercent(Rec r)
        {
            if (bitmap == null || r.Runs == null) return -1;
            long total = 0, used = 0;
            foreach (Run run in r.Runs)
            {
                if (run.Lcn < 0) continue;
                for (long k = 0; k < run.Length; k++)
                {
                    total++;
                    if (InUse(run.Lcn + k)) used++;
                }
            }
            return total == 0 ? -1 : (int)(used * 100 / total);
        }

        // ---- Carving ----------------------------------------------------
        // When no record is left, free clusters are scanned for known file headers, and each
        // format is followed to its end marker. Only files stored in one piece come back whole,
        // and the original names are not known.

        class Carver
        {
            public string Ext;
            public byte[] Sig;
            public Func<byte[], int, int, long> End;   // (buffer, length, cluster size) -> length, 0 = need more, -1 = not this format
        }

        static readonly Carver[] Carvers =
        {
            new Carver { Ext = "jpg", Sig = new byte[] { 0xFF, 0xD8, 0xFF }, End = JpegEnd },
            new Carver { Ext = "png", Sig = new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }, End = PngEnd },
            new Carver { Ext = "pdf", Sig = Encoding.ASCII.GetBytes("%PDF-"), End = PdfEnd },
            new Carver { Ext = "zip", Sig = new byte[] { (byte)'P', (byte)'K', 3, 4 }, End = ZipEnd },
        };

        static int BE16(byte[] b, int p) { return (b[p] << 8) | b[p + 1]; }
        static long BE32(byte[] b, int p) { return ((long)b[p] << 24) | ((long)b[p + 1] << 16) | ((long)b[p + 2] << 8) | b[p + 3]; }

        static long JpegEnd(byte[] b, int n, int cs)
        {
            int p = 2;
            while (true)
            {
                if (p + 4 > n) return 0;
                if (b[p] != 0xFF) return -1;
                while (p < n && b[p] == 0xFF) p++;
                if (p + 3 > n) return 0;
                byte m = b[p]; p++;
                if (m == 0xD9) return p;
                if ((m >= 0xD0 && m <= 0xD7) || m == 0x01) continue;
                int len = BE16(b, p);
                if (len < 2) return -1;
                p += len;
                if (m == 0xDA)
                {
                    while (true)
                    {
                        if (p + 2 > n) return 0;
                        if (b[p] == 0xFF)
                        {
                            byte nb = b[p + 1];
                            if (nb == 0x00 || (nb >= 0xD0 && nb <= 0xD7)) { p += 2; continue; }
                            if (nb == 0xFF) { p++; continue; }
                            break;
                        }
                        p++;
                    }
                }
            }
        }

        static long PngEnd(byte[] b, int n, int cs)
        {
            long p = 8;
            while (true)
            {
                if (p + 12 > n) return 0;
                long len = BE32(b, (int)p);
                if (len > 0x7FFFFFFF) return -1;
                for (int i = 4; i < 8; i++)
                {
                    byte c = b[p + i];
                    if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))) return -1;
                }
                bool iend = b[p + 4] == 'I' && b[p + 5] == 'E' && b[p + 6] == 'N' && b[p + 7] == 'D';
                p += 12 + len;
                if (iend) return p <= n ? p : 0;
            }
        }

        static long PdfEnd(byte[] b, int n, int cs)
        {
            for (int p = 5; p + 5 <= n; p++)
            {
                if (b[p] != '%' || b[p + 1] != '%' || b[p + 2] != 'E' || b[p + 3] != 'O' || b[p + 4] != 'F') continue;
                int e = p + 5;
                while (e < n && (b[e] == '\r' || b[e] == '\n')) e++;
                // An incrementally saved PDF has several %%EOF marks; the real end is followed
                // by zeros up to the end of the cluster.
                long clusterEnd = ((long)e + cs - 1) / cs * cs;
                if (clusterEnd > n) return 0;
                bool zeros = true;
                for (long k = e; k < clusterEnd; k++) if (b[k] != 0) { zeros = false; break; }
                if (zeros) return e;
            }
            return 0;
        }

        static long ZipEnd(byte[] b, int n, int cs)
        {
            for (int p = 4; p + 22 <= n; p++)
            {
                if (b[p] != 'P' || b[p + 1] != 'K' || b[p + 2] != 5 || b[p + 3] != 6) continue;
                long cdSize = BitConverter.ToUInt32(b, p + 12), cdOff = BitConverter.ToUInt32(b, p + 16);
                int clen = BitConverter.ToUInt16(b, p + 20);
                if (cdOff + cdSize != p) continue;
                if (p + 22 + clen > n) return 0;
                return p + 22 + clen;
            }
            return 0;
        }

        // Office files are ZIP archives; name them by what is inside.
        static string ZipKind(byte[] b, long n)
        {
            string head = Encoding.ASCII.GetString(b, 0, (int)Math.Min(n, 1 << 16));
            if (head.IndexOf("[Content_Types].xml", StringComparison.Ordinal) < 0) return "zip";
            if (head.IndexOf("word/", StringComparison.Ordinal) >= 0) return "docx";
            if (head.IndexOf("xl/", StringComparison.Ordinal) >= 0) return "xlsx";
            if (head.IndexOf("ppt/", StringComparison.Ordinal) >= 0) return "pptx";
            return "zip";
        }

        static bool StartsWith(byte[] b, int off, byte[] sig)
        {
            if (off + sig.Length > b.Length) return false;
            for (int i = 0; i < sig.Length; i++) if (b[off + i] != sig[i]) return false;
            return true;
        }

        // Scans free clusters and writes every file found to outDir. Returns the number of files.
        public int Carve(string outDir, long maxSize, Action<long, string, long, string> onFile, Action<long, long> progress)
        {
            if (bitmap == null) throw new InvalidDataException("Could not read the cluster bitmap ($Bitmap), so free space is unknown.");
            const int ChunkClusters = 256;
            int found = 0;
            long lcn = 0, nextReport = 0;
            while (lcn < TotalClusters)
            {
                if (progress != null && lcn >= nextReport) { progress(lcn, TotalClusters); nextReport = lcn + (TotalClusters / 200 + 1); }
                if (InUse(lcn)) { lcn++; continue; }
                long runEnd = lcn;
                while (runEnd < TotalClusters && runEnd - lcn < ChunkClusters && !InUse(runEnd)) runEnd++;
                byte[] chunk = src.Read(lcn * ClusterSize, (int)((runEnd - lcn) * ClusterSize));
                long next = runEnd;
                for (long k = 0; k < runEnd - lcn; k++)
                {
                    int off = (int)(k * ClusterSize);
                    Carver cv = null;
                    foreach (Carver c in Carvers) if (StartsWith(chunk, off, c.Sig)) { cv = c; break; }
                    if (cv == null) continue;

                    long start = lcn + k;
                    byte[] buf;
                    long end = FollowFile(start, cv, maxSize, out buf);
                    if (end <= 0) continue;

                    string ext = cv.Ext == "zip" ? ZipKind(buf, end) : cv.Ext;
                    string dest = Path.Combine(outDir, "carved_" + start + "." + ext);
                    using (var fs = new FileStream(dest, FileMode.Create, FileAccess.Write)) fs.Write(buf, 0, (int)end);
                    found++;
                    if (onFile != null) onFile(start, ext, end, Path.GetFileName(dest));
                    next = start + (end + ClusterSize - 1) / ClusterSize;
                    break;
                }
                lcn = Math.Max(next, lcn + 1);
            }
            if (progress != null) progress(TotalClusters, TotalClusters);
            return found;
        }

        // Reads free clusters from start onward until the format's end marker is found.
        long FollowFile(long start, Carver cv, long maxSize, out byte[] buf)
        {
            buf = new byte[Math.Min(maxSize, 1L << 20)];
            int len = 0;
            long lcn = start;
            while (len + ClusterSize <= maxSize)
            {
                if (lcn != start && (lcn >= TotalClusters || InUse(lcn))) return 0;   // free space ends
                if (len + ClusterSize > buf.Length)
                {
                    byte[] bigger = new byte[Math.Min(maxSize, (long)buf.Length * 2)];
                    Buffer.BlockCopy(buf, 0, bigger, 0, len);
                    buf = bigger;
                }
                byte[] c = src.Read(lcn * ClusterSize, ClusterSize);
                Buffer.BlockCopy(c, 0, buf, len, ClusterSize);
                len += ClusterSize;
                lcn++;
                long end = cv.End(buf, len, ClusterSize);
                if (end != 0) return end;
            }
            return 0;
        }
    }

    static class Program
    {
        const string Version = "1.4.0";

        // ---- Colors -----------------------------------------------------
        // Consoles on Windows 10 and later understand ANSI color codes once VT mode is on.
        // When output is redirected, or VT cannot be enabled, plain text is written.

        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
        [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr h, out uint mode);
        [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr h, uint mode);

        static bool outColor, errColor;

        static bool EnableVt(int std)
        {
            IntPtr h = GetStdHandle(std);
            uint mode;
            if (!GetConsoleMode(h, out mode)) return false;
            return (mode & 4) != 0 || SetConsoleMode(h, mode | 4);   // ENABLE_VIRTUAL_TERMINAL_PROCESSING
        }

        static void InitColor()
        {
            try
            {
                if (Environment.GetEnvironmentVariable("NO_COLOR") != null) return;
                outColor = !Console.IsOutputRedirected && EnableVt(-11);
                errColor = !Console.IsErrorRedirected && EnableVt(-12);
            }
            catch { }
        }

        // Nord palette (24-bit): muted blue-grey tones instead of pure primaries.
        const string Cyan   = "38;2;136;192;208";   // logo, numbers
        const string Blue   = "38;2;129;161;193";   // [*]
        const string Green  = "38;2;163;190;140";   // success
        const string Yellow = "38;2;235;203;139";   // warning
        const string Red    = "38;2;191;97;106";    // error
        const string Dim    = "38;2;110;120;140";   // secondary text
        const string Bold   = "38;2;236;239;244";   // emphasis

        static string C(string s, string code) { return outColor ? "\x1b[" + code + "m" + s + "\x1b[0m" : s; }
        static string CErr(string s, string code) { return errColor ? "\x1b[" + code + "m" + s + "\x1b[0m" : s; }

        static void Info(string s) { Console.WriteLine(C("[*]", Blue) + " " + s); }
        static void Good(string s) { Console.WriteLine(C("[+]", Green) + " " + s); }
        static void Warn(string s) { Console.WriteLine(C("[!]", Yellow) + " " + s); }

        // ---- Prompts ----------------------------------------------------
        // Questions are only asked when a person is at the console.
        // In scripts (input or output redirected) the default answer is used.

        static bool Interactive { get { return !Console.IsInputRedirected && !Console.IsOutputRedirected; } }

        static bool Ask(string question, bool defaultYes)
        {
            if (!Interactive) return defaultYes;
            Console.Write(C("? ", Cyan) + question + C(defaultYes ? " [Y/n] " : " [y/N] ", Dim));
            string a = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
            if (a.Length == 0) return defaultYes;
            return a == "y" || a == "yes";
        }

        // ---- Banner -----------------------------------------------------
        // Small Slant logo with a small info table underneath.
        // When output goes to a file (> out.txt) only a single plain line is written.

        static readonly string[] Logo =
        {
            "   _  ____  ___    ___                          ",
            "  / |/ / /_/ _/__ / _ \\___ _______ _  _____ ____",
            " /    / __/ _(_-</ , _/ -_) __/ _ \\ |/ / -_) __/",
            "/_/|_/\\__/_//___/_/|_|\\__/\\__/\\___/___/\\__/_/   ",
        };

        const int KeyWidth = 8, ValueWidth = 39;

        static void TableRow(string key, string value, int visibleLen)
        {
            Console.WriteLine(C("│ ", Dim) + C(key.PadRight(KeyWidth), Dim) + C(" │ ", Dim) +
                value + new string(' ', Math.Max(0, ValueWidth - visibleLen)) + C(" │", Dim));
        }

        static bool IsAdmin()
        {
            try
            {
                var p = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent());
                return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        static void Banner()
        {
            if (Console.IsOutputRedirected)
            {
                Console.WriteLine("NtfsRecover v" + Version + " - Made by Jyle2.kr - (c) 2026 Jylees");
                Console.WriteLine();
                return;
            }

            string line1 = new string('─', KeyWidth + 2), line2 = new string('─', ValueWidth + 2);
            bool admin = IsAdmin();
            string statusText = admin ? "Administrator" : "Standard user - drives need admin";

            Console.WriteLine();
            foreach (string l in Logo) Console.WriteLine(C(l, Cyan));
            Console.WriteLine(C("┌" + line1 + "┬" + line2 + "┐", Dim));
            TableRow("version", C(Version, Bold), Version.Length);
            TableRow("author", C("Jyle2.kr", Bold), 8);
            TableRow("status", (admin ? C("[+]", Green) : C("[!]", Yellow)) + " " + statusText, 4 + statusText.Length);
            Console.WriteLine(C("└" + line1 + "┴" + line2 + "┘", Dim));
            Console.WriteLine();
        }

        static int Main(string[] args)
        {
            // Switch to UTF-8 so box and line characters print correctly, and restore it on exit.
            Encoding before = Console.OutputEncoding;
            try { if (!Console.IsOutputRedirected) Console.OutputEncoding = new UTF8Encoding(false); } catch { }
            InitColor();
            try
            {
                Banner();
                return Run(args);
            }
            catch (OperationCanceledException e)
            {
                Console.WriteLine(C("[-] ", Yellow) + e.Message);
                return 3;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(CErr("[-] Error: ", Red) + e.Message);
                return 1;
            }
            finally
            {
                try { if (!Console.IsOutputRedirected) Console.OutputEncoding = before; } catch { }
            }
        }

        // ---- Help -------------------------------------------------------

        static void ShortUsage()
        {
            Console.WriteLine(C("Usage:", Bold));
            Console.WriteLine("  NtfsRecover " + C("<deleted file path>", Cyan) + "   find it and recover it");
            Console.WriteLine("  NtfsRecover " + C("<folder path>", Cyan) + "         recover everything deleted under it");
            Console.WriteLine("  NtfsRecover " + C("<drive>", Cyan) + "               list deleted files and pick by number");
            Console.WriteLine("  NtfsRecover " + C("<drive> --carve", Cyan) + "       deep scan free space for photos and documents");
            Console.WriteLine();
            Console.WriteLine(C("Example:", Bold) + "  NtfsRecover C:\\Users\\me\\Desktop\\report.docx");
            Console.WriteLine(C("Help:", Bold) + "     NtfsRecover --help");
            Console.WriteLine(C("Run it from an administrator command prompt to read a drive.", Dim));
        }

        static void Usage()
        {
            Console.WriteLine(@"Finds and recovers deleted files on NTFS drives (Windows).
The source drive is only read. Recovered files are saved to another drive.

Usage:
  NtfsRecover <deleted file path>   Find that file and recover it.
                                    e.g. NtfsRecover C:\Users\me\Desktop\report.docx
  NtfsRecover <folder path>         Recover every deleted file under the folder,
                                    keeping the folder structure. The folder may
                                    itself be deleted.
                                    e.g. NtfsRecover C:\Users\me\Documents\Project
  NtfsRecover <drive>               List deleted files, then type the numbers to recover.
                                    e.g. NtfsRecover C:
  NtfsRecover <image file>          Same as a drive, for a raw volume image (dd).

  Reading a drive needs an administrator command prompt.

If the record of a deleted file is gone, previous versions (shadow copies) are
checked automatically. For photos and documents deleted long ago, try --carve.

Where files are saved:
  By default, to <another drive>:\NtfsRecover-recovered, picked automatically
  (a USB stick works). If there is no other drive, you are asked before saving
  to the same drive, because that can overwrite other deleted files.

Options (all optional):
  --name <text>        Only files whose name contains this text, e.g. --name .jpg
  --out <folder>       Save to this folder instead of the automatic location
  --all                Recover every match without asking
  --recover <n,...>    Recover these MFT numbers without asking
  --limit <n>          Max rows in the list (default 200, 0 = all)
  --path <path>        For an image file: the path inside it, e.g. --path \Users\me\a.txt
  --carve              Deep scan: find JPG, PNG, PDF, ZIP and Office files in free space
                       (for files deleted long ago; names are not recovered)
  --shadow             Look only in Windows previous versions (shadow copies)
  --allow-same-drive   Save to the source drive without asking (for scripts)

Examples:
  NtfsRecover C:\Users\me\Desktop\photo.jpg
  NtfsRecover C: --name .docx
  NtfsRecover D: --name .jpg --all --out E:\photos
  NtfsRecover C: --carve
  NtfsRecover C:\Users\me\Documents\report.docx --shadow");
        }

        // ---- Main flow --------------------------------------------------

        enum Mode { List, File, Folder }

        static int Run(string[] args)
        {
            if (args.Length == 0) { ShortUsage(); return 2; }
            if (args[0] == "-h" || args[0] == "--help" || args[0] == "/?" || args[0] == "help") { Usage(); return 0; }

            string source = args[0].Trim().Trim('"');
            string nameFilter = null, outArg = null;
            int limit = 200;
            bool all = false, allowSame = false, carve = false, shadowOnly = false;
            string imagePath = null;   // path inside an image file, e.g. \Users\me\file.txt
            var wanted = new HashSet<long>();
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                Func<string> next = () =>
                {
                    if (i + 1 >= args.Length) throw new ArgumentException(args[i] + " needs a value after it.");
                    return args[++i];
                };
                if (a == "--name") nameFilter = next();
                else if (a == "--out") outArg = next();
                else if (a == "--all" || a == "--recover-all") all = true;
                else if (a == "--limit") limit = ParseInt(next(), "--limit");
                else if (a == "--allow-same-drive") allowSame = true;
                else if (a == "--path") imagePath = next();
                else if (a == "--carve") carve = true;
                else if (a == "--shadow") shadowOnly = true;
                else if (a == "--recover")
                {
                    foreach (string s in next().Split(','))
                        if (s.Trim().Length > 0) wanted.Add(ParseInt(s.Trim(), "--recover"));
                }
                else throw new ArgumentException("Unknown option: " + args[i] + "  (see NtfsRecover --help)");
            }

            // What was given: a drive, a path on a drive, or an image file
            char drive = '\0';
            string pathFilter = null;   // \Users\me\file.txt, without the drive letter
            bool pathIsLiveDir = false;
            bool driveForm = source.Length >= 2 && source[1] == ':' && char.IsLetter(source[0]);
            if (driveForm && (source.Length == 2 || (source.Length == 3 && source[2] == '\\')))
            {
                drive = char.ToUpperInvariant(source[0]);
            }
            else if (driveForm && !(File.Exists(source) && LooksLikeNtfsImage(source)))
            {
                drive = char.ToUpperInvariant(source[0]);
                pathIsLiveDir = Directory.Exists(source);
                string p = source.Substring(2).Replace('/', '\\');
                if (!p.StartsWith("\\")) p = "\\" + p;
                pathFilter = p.TrimEnd('\\');
                if (pathFilter.Length <= 1) throw new ArgumentException("Not a valid file path: " + source);
            }
            else if (!File.Exists(source))
            {
                throw new FileNotFoundException("Not found: " + source +
                    "\n    Give a deleted file path (C:\\Users\\me\\file.txt), a drive (C:) or an image file.");
            }

            if (imagePath != null)
            {
                if (drive != '\0') throw new ArgumentException("--path is only for image files. For a drive, give the full path instead, e.g. C:\\Users\\me\\file.txt");
                string p = imagePath.Replace('/', '\\');
                if (p.Length >= 2 && p[1] == ':') p = p.Substring(2);
                if (!p.StartsWith("\\")) p = "\\" + p;
                pathFilter = p.TrimEnd('\\');
            }

            if (shadowOnly)
            {
                if (drive == '\0' || pathFilter == null)
                    throw new ArgumentException("--shadow needs the path of a file or folder, e.g. NtfsRecover C:\\Users\\me\\file.txt --shadow");
                int sr = RecoverFromShadows(drive, pathFilter, outArg, allowSame);
                if (sr < 0) { Console.WriteLine(); Warn("Nothing was found in the previous versions."); return 2; }
                return sr;
            }
            if (carve && pathFilter != null)
                throw new ArgumentException("--carve scans a whole drive, so give only the drive, e.g. NtfsRecover C: --carve");

            IRawSource src = drive != '\0' ? (IRawSource)new VolumeSource(drive) : new ImageSource(source);
            using (src)
            {
                var ntfs = new Ntfs(src);
                current = ntfs;
                Info(string.Format("NTFS volume: {0}-byte clusters, {1}-byte MFT records", ntfs.ClusterSize, ntfs.RecordSize));
                try { ntfs.LoadBitmap(); } catch { }
                if (carve) return CarveFreeSpace(ntfs, drive, outArg, allowSame);
                if (pathFilter != null) Info("Looking for: " + C(Disp(drive, pathFilter), Bold));
                Info("Reading the MFT (a large drive can take a few minutes)...");

                var dirs = new Dictionary<long, DirInfo>();
                var found = new List<Rec>();
                string filter = nameFilter == null ? null : nameFilter.ToLowerInvariant();
                int lastPct = -1;

                var extByBase = new Dictionary<long, List<Rec>>();
                ntfs.ScanMft(rec =>
                {
                    if (rec.IsExtension)
                    {
                        // Keep the $DATA pieces of freed extension records for fragmented deleted files
                        if (!rec.InUse && rec.Segs != null)
                        {
                            List<Rec> l;
                            if (!extByBase.TryGetValue(rec.BaseNo, out l)) extByBase[rec.BaseNo] = l = new List<Rec>();
                            l.Add(rec);
                        }
                        return;
                    }
                    if (rec.Name == null) return;
                    if (rec.IsDir)
                    {
                        dirs[rec.No] = new DirInfo { Name = rec.Name, ParentNo = rec.ParentNo, ParentSeq = rec.ParentSeq, Seq = rec.Seq, InUse = rec.InUse };
                        return;
                    }
                    if (rec.InUse) return;
                    if (filter != null && rec.Name.ToLowerInvariant().IndexOf(filter, StringComparison.Ordinal) < 0) return;
                    if (wanted.Count > 0 && !wanted.Contains(rec.No)) return;
                    found.Add(rec);
                },
                (doneRecs, total) =>
                {
                    int pct = total == 0 ? 100 : (int)(doneRecs * 100 / total);
                    if (pct / 10 != lastPct / 10 && !Console.IsErrorRedirected)
                    {
                        Console.Error.Write("\r    {0,3}%  ({1:N0} / {2:N0} records)", pct, doneRecs, total);
                        lastPct = pct;
                    }
                });
                if (!Console.IsErrorRedirected) Console.Error.WriteLine();

                foreach (Rec r in found)
                {
                    BuildPath(r, dirs);
                    List<Rec> pieces;
                    extByBase.TryGetValue(r.No, out pieces);
                    if (r.HasAttrList || pieces != null) Ntfs.MergeSegments(r, pieces);
                }
                found.Sort((a, b) => Nullable.Compare(b.Modified, a.Modified));

                // Decide what to recover
                Mode mode = Mode.List;
                string folderName = null;
                if (pathFilter != null)
                {
                    string leaf = pathFilter.Substring(pathFilter.LastIndexOf('\\') + 1);
                    var exact = found.FindAll(r => r.CleanPath != null && r.CleanPath.Equals(pathFilter, StringComparison.OrdinalIgnoreCase));
                    var under = found.FindAll(r => r.CleanPath != null && r.CleanPath.StartsWith(pathFilter + "\\", StringComparison.OrdinalIgnoreCase));
                    if (!pathIsLiveDir && exact.Count > 0)
                    {
                        mode = Mode.File;
                        found = exact;
                    }
                    else if (under.Count > 0)
                    {
                        mode = Mode.Folder;
                        folderName = leaf;
                        found = under;
                        Info(string.Format("Folder mode: {0} deleted file(s) under {1}", under.Count, Disp(drive, pathFilter)));
                    }
                    else
                    {
                        found = found.FindAll(r => r.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase));
                        if (pathIsLiveDir && found.Count == 0)
                        {
                            Console.WriteLine();
                            Warn("No deleted files were found under this folder.");
                            int sr = RecoverFromShadows(drive, pathFilter, outArg, allowSame);
                            return sr >= 0 ? sr : 2;
                        }
                        if (found.Count > 0)
                        {
                            Console.WriteLine();
                            Warn("Nothing was deleted at that exact path, but these deleted files have the same name:");
                        }
                    }
                }

                if (found.Count == 0)
                {
                    // The record is gone, but Windows may still have the file in a previous version.
                    if (drive != '\0' && pathFilter != null)
                    {
                        Console.WriteLine();
                        Warn("No deleted record was found for this path.");
                        int sr = RecoverFromShadows(drive, pathFilter, outArg, allowSame);
                        if (sr >= 0) return sr;
                    }
                    PrintNothingFound(nameFilter != null || wanted.Count > 0);
                    return 2;
                }

                // Pick the files
                List<Rec> targets;
                if (mode != Mode.List || all) targets = found;
                else if (wanted.Count > 0)
                {
                    targets = found;
                    foreach (long n in wanted)
                        if (!found.Exists(t => t.No == n))
                            Warn("MFT #" + n + ": no deleted file record (its slot may already be reused).");
                }
                else
                {
                    PrintList(found, limit);
                    if (!Interactive)
                    {
                        Console.WriteLine(C("To recover, add  --all  or  --recover <MFT number>", Dim));
                        return 0;
                    }
                    targets = PickFromList(found, limit);
                    if (targets.Count == 0) { Console.WriteLine("Nothing selected."); return 0; }
                }

                // Where to save
                long totalBytes = 0;
                foreach (Rec r in targets) totalBytes += Math.Max(0, r.DataSize);
                string outDir = ResolveOutDir(drive, outArg, allowSame, totalBytes);
                Console.WriteLine();
                Info("Saving to: " + C(outDir, Bold));

                string baseDir = outDir;
                if (mode == Mode.Folder)
                {
                    baseDir = UniqueDir(Path.Combine(outDir, SafeName(folderName)));
                }

                // Recover
                var saved = new List<KeyValuePair<Rec, string>>();
                foreach (Rec r in targets)
                {
                    string dest;
                    if (mode == Mode.Folder)
                    {
                        string rel = r.CleanPath.Substring(pathFilter.Length + 1);
                        dest = Path.Combine(baseDir, SafeRelPath(rel));
                    }
                    else
                    {
                        dest = Path.Combine(outDir, SafeName(r.Name));
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    dest = UniqueFile(dest);

                    string note;
                    int result = Recover(ntfs, r, dest, out note);
                    string shown = mode == Mode.Folder ? dest.Substring(baseDir.Length + 1) : Path.GetFileName(dest);
                    if (result == 2) Good(string.Format("MFT {0}  {1}  ->  {2}", C(r.No.ToString(), Cyan), r.Path, C(shown, Green)));
                    else if (result == 1) Warn(string.Format("MFT {0}  {1}  ->  {2}  ({3})", C(r.No.ToString(), Cyan), r.Path, shown, note));
                    else Warn(string.Format("MFT {0}  {1}  skipped: {2}", C(r.No.ToString(), Cyan), r.Path, note));
                    if (result > 0) saved.Add(new KeyValuePair<Rec, string>(r, dest));
                }

                Console.WriteLine();
                Console.WriteLine(C(string.Format("Saved {0} of {1} to: ", saved.Count, targets.Count), Bold) + baseDir);
                Console.WriteLine(C("* Open the files to check them: other data may have overwritten parts.", Dim));
                if (saved.Count == 0) return 2;

                // Offer to put files back (only for a real drive and a path the user named)
                bool restored = false;
                if (drive != '\0' && mode != Mode.List)
                {
                    Console.WriteLine();
                    string q = saved.Count == 1 ? "Put it back where it was?" : string.Format("Put {0} files back where they were?", saved.Count);
                    if (Ask(q, true))
                    {
                        RestoreAll(drive, saved);
                        restored = true;
                    }
                }

                if (!restored && Interactive && Ask("Open the folder with the recovered files?", true))
                {
                    try { System.Diagnostics.Process.Start("explorer.exe", "\"" + baseDir + "\""); } catch { }
                }
                return 0;
            }
        }

        static string Disp(char drive, string path) { return drive == '\0' ? path : drive + ":" + path; }

        static int ParseInt(string s, string option)
        {
            int n;
            if (!int.TryParse(s, out n) || n < 0) throw new ArgumentException(option + " needs a number, not \"" + s + "\".");
            return n;
        }

        // A path that exists and starts with an NTFS boot sector is an image file, not a file to look for.
        static bool LooksLikeNtfsImage(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 512) return false;
                    byte[] b = new byte[11];
                    fs.Read(b, 0, 11);
                    return Encoding.ASCII.GetString(b, 3, 8) == "NTFS    ";
                }
            }
            catch { return false; }
        }

        // ---- List and selection -----------------------------------------

        static Ntfs current;   // the open volume, for the overwrite check in the list

        static string Chance(Rec r)
        {
            if (r.Encrypted) return "Encrypted";
            if (r.Compressed) return "Compressed";
            if (!r.HasData) return r.HasAttrList ? "Pieces lost" : "No data";
            if (r.DataSize == 0) return "Empty file";
            if (r.Resident) return "High (in MFT)";
            if (r.LostClusters > 0) return "Partial";
            int pct = current == null ? -1 : current.OverwrittenPercent(r);
            if (pct < 0) return "Check after";
            if (pct == 0) return "High";
            if (pct >= 100) return "Overwritten";
            return "Overwritten " + pct + "%";
        }

        static string ChanceTone(string chance)
        {
            if (chance.StartsWith("High")) return Green;
            if (chance == "Check after" || chance == "Partial" || chance.StartsWith("Overwritten ")) return Yellow;
            return Dim;
        }

        static void PrintList(List<Rec> found, int limit)
        {
            Console.WriteLine();
            Console.WriteLine(C(string.Format("{0,4}  {1,-10} {2,14}  {3,-16}  {4,-16} {5}", "#", "MFT", "Size", "Modified", "Chance", "Path"), Bold));
            int shown = 0;
            foreach (Rec r in found)
            {
                if (limit > 0 && shown >= limit) break;
                string when = r.Modified.HasValue ? r.Modified.Value.ToString("yyyy-MM-dd HH:mm") : "-";
                // Pad first, then color, so the color codes do not count toward column width.
                string chance = Chance(r);
                string tone = ChanceTone(chance);
                Console.WriteLine("{0}  {1} {2,14:N0}  {3}  {4} {5}",
                    C(string.Format("{0,4}", shown + 1), Cyan), C(string.Format("{0,-10}", r.No), Dim), r.DataSize,
                    C(string.Format("{0,-16}", when), Dim), C(string.Format("{0,-16}", chance), tone), r.Path);
                shown++;
            }
            Console.WriteLine();
            Console.Write(C(string.Format("{0} deleted file(s)", found.Count), Bold));
            if (limit > 0 && found.Count > limit) Console.Write(C(string.Format(" (first {0} shown, --limit 0 shows all)", limit), Dim));
            Console.WriteLine();
            Console.WriteLine(C("\"Chance\": High = its clusters are still free. Overwritten N% = that share is now used by other files.", Dim));
        }

        // Reads "1,3,5-8", "a" (all shown) or an empty line (cancel).
        static List<Rec> PickFromList(List<Rec> found, int limit)
        {
            int shown = limit > 0 ? Math.Min(limit, found.Count) : found.Count;
            while (true)
            {
                Console.Write(C("? ", Cyan) + "Numbers to recover " + C("(e.g. 1,3,5-8 · a = all · Enter = quit)", Dim) + ": ");
                string line = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
                var picked = new List<Rec>();
                if (line.Length == 0) return picked;
                if (line == "a" || line == "all") return found.GetRange(0, shown);

                bool ok = true;
                var seen = new HashSet<int>();
                foreach (string part in line.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int from, to;
                    string[] range = part.Split('-');
                    if (range.Length == 2 && int.TryParse(range[0], out from) && int.TryParse(range[1], out to)) { }
                    else if (range.Length == 1 && int.TryParse(range[0], out from)) to = from;
                    else { ok = false; break; }
                    if (from < 1 || to > shown || from > to) { ok = false; break; }
                    for (int k = from; k <= to; k++)
                        if (seen.Add(k)) picked.Add(found[k - 1]);
                }
                if (ok) return picked;
                Console.WriteLine(C(string.Format("    Type numbers from 1 to {0}, for example 1,3 or 2-5.", shown), Yellow));
            }
        }

        static void PrintNothingFound(bool filtered)
        {
            Console.WriteLine();
            Warn("No matching deleted file was found. Common reasons:");
            Console.WriteLine("    - It is still in the Recycle Bin (deleted with the Delete key). Restore it from there.");
            Console.WriteLine("    - Its MFT record has already been reused by a new file.");
            if (!filtered)
                Console.WriteLine("    - The path is a little different. Search by name:  NtfsRecover C: --name <part of the name>");
            Console.WriteLine("    - For photos, PDF, ZIP or Office files deleted long ago, try a deep scan:  NtfsRecover C: --carve");
        }

        // ---- Output location --------------------------------------------

        static string ResolveOutDir(char drive, string outArg, bool allowSame, long needBytes)
        {
            if (outArg != null)
            {
                string full = Path.GetFullPath(outArg);
                if (drive != '\0' && SameDrive(full, drive)) ConfirmSameDrive(drive, allowSame, "--out " + outArg);
                return full;
            }

            // An image file can be recovered next to where the tool runs.
            if (drive == '\0') return Path.Combine(Environment.CurrentDirectory, "NtfsRecover-recovered");

            // Pick the other drive with the most free space that fits everything.
            DriveInfo best = null;
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || char.ToUpperInvariant(d.Name[0]) == drive) continue;
                    if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable && d.DriveType != DriveType.Network) continue;
                    if (d.AvailableFreeSpace < needBytes + (16L << 20)) continue;
                    if (best == null || d.AvailableFreeSpace > best.AvailableFreeSpace) best = d;
                }
                catch { }
            }
            if (best != null) return Path.Combine(best.RootDirectory.FullName, "NtfsRecover-recovered");

            Console.WriteLine();
            Warn("No other drive with enough free space was found.");
            ConfirmSameDrive(drive, allowSame, null);
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NtfsRecover-recovered");
        }

        static bool SameDrive(string fullPath, char drive)
        {
            string root = Path.GetPathRoot(fullPath) ?? "";
            return root.Length >= 2 && root[1] == ':' && char.ToUpperInvariant(root[0]) == drive;
        }

        // Saving to the source drive can overwrite deleted files that are not recovered yet.
        static void ConfirmSameDrive(char drive, bool allowSame, string outOption)
        {
            Warn("This saves to " + drive + ":, the same drive the files were deleted from.");
            Console.WriteLine(C("    New files there can overwrite other deleted files that are not recovered yet.", Dim));
            Console.WriteLine(C("    A USB stick or another drive is safer.", Dim));
            if (allowSame) return;
            if (!Interactive)
                throw new OperationCanceledException("Stopped. Add --allow-same-drive to save to " + drive + ": anyway.");
            if (!Ask("Save to " + drive + ": anyway?", false))
                throw new OperationCanceledException("Cancelled. Plug in a USB drive and run again, or use --out <folder on another drive>.");
        }

        // ---- File names -------------------------------------------------

        static string SafeName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name.Length == 0 ? "_" : name;
        }

        static string SafeRelPath(string rel)
        {
            string[] parts = rel.Split('\\');
            for (int i = 0; i < parts.Length; i++) parts[i] = SafeName(parts[i]);
            return string.Join("\\", parts);
        }

        // report.docx -> report (2).docx when the name is taken
        static string UniqueFile(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            string dir = Path.GetDirectoryName(path), stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
            for (int n = 2; ; n++)
            {
                string p = Path.Combine(dir, stem + " (" + n + ")" + ext);
                if (!File.Exists(p) && !Directory.Exists(p)) return p;
            }
        }

        static string UniqueDir(string path)
        {
            if (!Directory.Exists(path) && !File.Exists(path)) return path;
            for (int n = 2; ; n++)
            {
                string p = path + " (" + n + ")";
                if (!Directory.Exists(p) && !File.Exists(p)) return p;
            }
        }

        // ---- Recovery ---------------------------------------------------

        static void BuildPath(Rec r, Dictionary<long, DirInfo> dirs)
        {
            var shown = new List<string> { r.Name };
            var clean = new List<string> { r.Name };
            long cur = r.ParentNo;
            ushort seq = r.ParentSeq;
            for (int depth = 0; depth < 64; depth++)
            {
                if (cur == Ntfs.RootRecord)
                {
                    shown.Reverse(); clean.Reverse();
                    r.Path = "\\" + string.Join("\\", shown);
                    r.CleanPath = "\\" + string.Join("\\", clean);
                    return;
                }
                DirInfo d;
                // A deleted folder has its sequence number bumped by one, so that still counts
                // as the same folder. Any other mismatch means the record was reused.
                if (!dirs.TryGetValue(cur, out d) || !(d.Seq == seq || (!d.InUse && d.Seq == (ushort)(seq + 1))))
                    break;
                shown.Add(d.InUse ? d.Name : d.Name + "(deleted folder)");
                clean.Add(d.Name);
                cur = d.ParentNo;
                seq = d.ParentSeq;
            }
            shown.Reverse();
            r.Path = "<unknown path>\\" + string.Join("\\", shown);
            r.CleanPath = null;
        }

        // 2 = saved with content, 1 = saved with a problem, 0 = skipped
        static int Recover(Ntfs ntfs, Rec r, string dest, out string note)
        {
            note = null;
            if (!r.HasData) { note = "no data location left in the record"; return 0; }
            if (r.Encrypted) { note = "EFS-encrypted: the content cannot be read without the owner's key"; return 0; }
            if (r.Compressed) { note = "NTFS-compressed files are not supported"; return 0; }
            if (!r.Resident && r.Runs == null) { note = "the pieces of this fragmented file are gone (records reused)"; return 0; }
            string problem;
            bool nonZero;
            using (var fs = new FileStream(dest, FileMode.CreateNew, FileAccess.Write))
                nonZero = ntfs.ExtractTo(r, fs, out problem);
            try { if (r.Modified.HasValue) File.SetLastWriteTime(dest, r.Modified.Value); } catch { }
            if (r.DataSize == 0) { note = "empty file"; return 1; }
            if (!nonZero) { note = "content is all zeros - likely erased by SSD TRIM or overwritten"; return 1; }
            if (problem != null) { note = "partial: " + problem; return 1; }
            return 2;
        }

        // Copies recovered files to their original paths. Existing files are never replaced.
        static void RestoreAll(char drive, List<KeyValuePair<Rec, string>> saved)
        {
            int ok = 0;
            string last = null;
            foreach (var kv in saved)
            {
                Rec r = kv.Key;
                if (r.CleanPath == null) continue;
                string target = drive + ":" + r.CleanPath;
                try
                {
                    if (File.Exists(target)) { Warn("Skipped, a file already exists: " + target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(kv.Value, target, false);
                    last = target;
                    try { if (r.Modified.HasValue) File.SetLastWriteTime(target, r.Modified.Value); } catch { }
                    ok++;
                }
                catch (Exception e)
                {
                    Warn("Could not put back " + target + ": " + e.Message);
                }
            }
            if (ok > 0)
                Good(ok == 1 ? "Put back: " + last
                             : string.Format("Put back {0} file(s) to their original folders.", ok));
            Console.WriteLine(C("  The copies in the recovery folder are kept as a backup.", Dim));
        }

        // ---- Deep scan (carving) ----------------------------------------

        static int CarveFreeSpace(Ntfs ntfs, char drive, string outArg, bool allowSame)
        {
            if (!ntfs.HasBitmap) throw new InvalidDataException("Could not read the cluster bitmap, so free space is unknown.");
            string outDir = ResolveOutDir(drive, outArg, allowSame, 0);
            string carveDir = UniqueDir(Path.Combine(outDir, "carved"));
            Directory.CreateDirectory(carveDir);
            Console.WriteLine();
            Info("Deep scan: looking for JPG, PNG, PDF, ZIP and Office files in free space.");
            Console.WriteLine(C("    This reads the whole free area, which can take a long time on a large drive.", Dim));
            Info("Saving to: " + C(carveDir, Bold));

            bool tty = !Console.IsErrorRedirected;
            int lastPct = -1;
            int n = ntfs.Carve(carveDir, 256L << 20,
                (lcn, ext, size, name) =>
                {
                    if (tty) Console.Error.Write("\r                                        \r");
                    Good(string.Format("cluster {0,-12} {1,-5} {2,12:N0} bytes  ->  {3}", lcn, ext, size, C(name, Green)));
                },
                (done, total) =>
                {
                    int pct = total == 0 ? 100 : (int)(done * 100 / total);
                    if (tty && pct != lastPct) { Console.Error.Write("\r    scanning {0,3}%", pct); lastPct = pct; }
                });
            if (tty) Console.Error.Write("\r                                        \r");

            Console.WriteLine();
            Console.WriteLine(C(string.Format("Found {0} file(s): ", n), Bold) + carveDir);
            Console.WriteLine(C("* Names are not known in a deep scan. Files stored in pieces may not open.", Dim));
            if (n == 0) { try { Directory.Delete(carveDir); } catch { } return 2; }
            if (Interactive && Ask("Open the folder with the found files?", true))
            {
                try { System.Diagnostics.Process.Start("explorer.exe", "\"" + carveDir + "\""); } catch { }
            }
            return 0;
        }

        // ---- Previous versions (shadow copies) --------------------------
        // Returns -1 when nothing was found, so the caller can go on with its own message.

        static int RecoverFromShadows(char drive, string path, string outArg, bool allowSame)
        {
            Console.WriteLine();
            Info("Checking Windows previous versions (shadow copies) of " + drive + ":...");
            List<Shadows.Snapshot> snaps;
            try { snaps = Shadows.List(drive); }
            catch (Exception e)
            {
                Console.WriteLine(C("    Could not list shadow copies" + (IsAdmin() ? ": " + e.Message.Trim() : ". Run as administrator to check them."), Dim));
                return -1;
            }
            if (snaps.Count == 0)
            {
                Console.WriteLine(C("    There are no shadow copies of " + drive + ": (System Protection may be off).", Dim));
                return -1;
            }

            var hits = new List<Shadows.Snapshot>();
            var hitFiles = new List<List<Shadows.Entry>>();
            bool isFolder = false;
            foreach (Shadows.Snapshot s in snaps)
            {
                bool dir;
                List<Shadows.Entry> files = Shadows.Find(s, path, out dir);
                if (files.Count == 0) continue;
                hits.Add(s);
                hitFiles.Add(files);
                isFolder |= dir;
            }
            if (hits.Count == 0)
            {
                Console.WriteLine(C(string.Format("    Checked {0} shadow cop{1}; none of them has this path.", snaps.Count, snaps.Count == 1 ? "y" : "ies"), Dim));
                return -1;
            }

            Good(string.Format("Found in {0} previous version(s):", hits.Count));
            Console.WriteLine();
            Console.WriteLine(C(string.Format("{0,4}  {1,-16}  {2,8}  {3,16}", "#", "Snapshot taken", "Files", "Size"), Bold));
            for (int i = 0; i < hits.Count; i++)
            {
                long size = 0;
                foreach (Shadows.Entry e in hitFiles[i]) size += e.Size;
                Console.WriteLine("{0}  {1}  {2,8:N0}  {3,16:N0}", C(string.Format("{0,4}", i + 1), Cyan),
                    C(string.Format("{0,-16}", hits[i].Created.ToString("yyyy-MM-dd HH:mm")), Dim), hitFiles[i].Count, size);
            }
            Console.WriteLine();

            int pick = 0;
            if (hits.Count > 1 && Interactive)
            {
                while (true)
                {
                    Console.Write(C("? ", Cyan) + "Which one to recover " + C(string.Format("(1-{0} · Enter = 1, the newest · q = quit)", hits.Count), Dim) + ": ");
                    string line = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
                    if (line == "q") { Console.WriteLine("Nothing selected."); return 0; }
                    if (line.Length == 0) break;
                    int k;
                    if (int.TryParse(line, out k) && k >= 1 && k <= hits.Count) { pick = k - 1; break; }
                    Console.WriteLine(C(string.Format("    Type a number from 1 to {0}.", hits.Count), Yellow));
                }
            }
            else if (!Ask("Recover the version from " + hits[0].Created.ToString("yyyy-MM-dd HH:mm") + "?", true))
            {
                Console.WriteLine("Nothing selected.");
                return 0;
            }

            List<Shadows.Entry> chosen = hitFiles[pick];
            long need = 0;
            foreach (Shadows.Entry e in chosen) need += e.Size;
            string outDir = ResolveOutDir(drive, outArg, allowSame, need);
            string leaf = path.Substring(path.LastIndexOf('\\') + 1);
            string baseDir = isFolder ? UniqueDir(Path.Combine(outDir, SafeName(leaf))) : outDir;
            Console.WriteLine();
            Info("Saving to: " + C(baseDir, Bold));

            var saved = new List<KeyValuePair<string, string>>();   // original path -> recovered copy
            foreach (Shadows.Entry e in chosen)
            {
                string dest = isFolder ? Path.Combine(baseDir, SafeRelPath(e.Rel)) : Path.Combine(outDir, SafeName(leaf));
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    dest = UniqueFile(dest);
                    Shadows.CopyOut(e.Full, dest);
                    try { File.SetLastWriteTime(dest, e.Modified); } catch { }
                    string original = drive + ":" + path + (isFolder ? "\\" + e.Rel : "");
                    saved.Add(new KeyValuePair<string, string>(original, dest));
                    Good((isFolder ? e.Rel : leaf) + "  ->  " + C(isFolder ? dest.Substring(baseDir.Length + 1) : Path.GetFileName(dest), Green));
                }
                catch (Exception ex)
                {
                    Warn((isFolder ? e.Rel : leaf) + "  failed: " + ex.Message);
                }
            }

            Console.WriteLine();
            Console.WriteLine(C(string.Format("Saved {0} of {1} from the {2} snapshot to: ", saved.Count, chosen.Count, hits[pick].Created.ToString("yyyy-MM-dd HH:mm")), Bold) + baseDir);
            if (saved.Count == 0) return 2;
            Console.WriteLine(C("* This is the file as it was when the snapshot was taken; later changes are not in it.", Dim));

            Console.WriteLine();
            string q = saved.Count == 1 ? "Put it back where it was?" : string.Format("Put {0} files back where they were? (existing files are kept)", saved.Count);
            if (Ask(q, true))
            {
                int ok = 0;
                foreach (var kv in saved)
                {
                    try
                    {
                        if (File.Exists(kv.Key)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(kv.Key));
                        File.Copy(kv.Value, kv.Key, false);
                        ok++;
                    }
                    catch (Exception ex) { Warn("Could not put back " + kv.Key + ": " + ex.Message); }
                }
                Good(string.Format("Put back {0} file(s). Files that already existed were left as they are.", ok));
                Console.WriteLine(C("  The copies in the recovery folder are kept as a backup.", Dim));
            }
            else if (Interactive && Ask("Open the folder with the recovered files?", true))
            {
                try { System.Diagnostics.Process.Start("explorer.exe", "\"" + baseDir + "\""); } catch { }
            }
            return 0;
        }
    }

    // ---- Volume Shadow Copies (Windows "Previous Versions") ----------------
    // System Restore, backups and some updates keep read-only snapshots of a volume.
    // A file deleted today may still be in one of them, whole and with its name.
    // Snapshots are listed through WMI and read through \\?\GLOBALROOT\Device\... paths.
    static class Shadows
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder name, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFileAttributes(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFile(string pattern, out FindData data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextFile(IntPtr h, out FindData data);
        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        struct FindData
        {
            public uint Attributes;
            public long CreationTime, LastAccessTime, LastWriteTime;
            public uint SizeHigh, SizeLow, Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
        }

        public class Snapshot { public string Device; public DateTime Created; }
        public class Entry { public string Rel, Full; public long Size; public DateTime Modified; }

        const uint Invalid = 0xFFFFFFFF, DirFlag = 0x10, ReparseFlag = 0x400;

        // Snapshots of the given drive, newest first.
        public static List<Snapshot> List(char drive)
        {
            var list = new List<Snapshot>();
            var sb = new StringBuilder(260);
            if (!GetVolumeNameForVolumeMountPoint(drive + ":\\", sb, sb.Capacity)) return list;
            string volume = sb.ToString();
            using (var q = new System.Management.ManagementObjectSearcher("SELECT DeviceObject, VolumeName, InstallDate FROM Win32_ShadowCopy"))
            {
                foreach (System.Management.ManagementObject o in q.Get())
                {
                    if (!string.Equals(o["VolumeName"] as string, volume, StringComparison.OrdinalIgnoreCase)) continue;
                    DateTime t = DateTime.MinValue;
                    try { t = System.Management.ManagementDateTimeConverter.ToDateTime(o["InstallDate"] as string); } catch { }
                    list.Add(new Snapshot { Device = o["DeviceObject"] as string, Created = t });
                }
            }
            list.Sort((a, b) => b.Created.CompareTo(a.Created));
            return list;
        }

        // The file at path in the snapshot, or every file below it when it is a folder.
        public static List<Entry> Find(Snapshot s, string path, out bool isDir)
        {
            var result = new List<Entry>();
            isDir = false;
            string full = s.Device + path;
            uint a = GetFileAttributes(full);
            if (a == Invalid) return result;
            if ((a & DirFlag) == 0)
            {
                FindData d;
                IntPtr h = FindFirstFile(full, out d);
                if (h == new IntPtr(-1)) return result;
                FindClose(h);
                result.Add(ToEntry(d, full, d.Name));
                return result;
            }
            isDir = true;
            Walk(full, "", result, 0);
            return result;
        }

        static void Walk(string dir, string rel, List<Entry> result, int depth)
        {
            if (depth > 64) return;
            FindData d;
            IntPtr h = FindFirstFile(dir + "\\*", out d);
            if (h == new IntPtr(-1)) return;
            try
            {
                do
                {
                    if (d.Name == "." || d.Name == "..") continue;
                    string childRel = rel.Length == 0 ? d.Name : rel + "\\" + d.Name;
                    string childFull = dir + "\\" + d.Name;
                    if ((d.Attributes & DirFlag) != 0)
                    {
                        if ((d.Attributes & ReparseFlag) == 0) Walk(childFull, childRel, result, depth + 1);
                    }
                    else result.Add(ToEntry(d, childFull, childRel));
                } while (FindNextFile(h, out d));
            }
            finally { FindClose(h); }
        }

        static Entry ToEntry(FindData d, string full, string rel)
        {
            DateTime t = DateTime.MinValue;
            try { t = DateTime.FromFileTime(d.LastWriteTime); } catch { }
            return new Entry { Rel = rel, Full = full, Size = ((long)d.SizeHigh << 32) | d.SizeLow, Modified = t };
        }

        public static void CopyOut(string full, string dest)
        {
            using (SafeFileHandle h = CreateFile(full, 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) throw new IOException("cannot open it (error " + Marshal.GetLastWin32Error() + ")");
                using (var src = new FileStream(h, FileAccess.Read))
                using (var dst = new FileStream(dest, FileMode.CreateNew, FileAccess.Write))
                    src.CopyTo(dst);
            }
        }
    }
}
