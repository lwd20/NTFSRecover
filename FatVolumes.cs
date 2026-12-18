/*
 * NTFSRecover - FAT12/16/32 and exFAT support (USB sticks, SD cards, cameras, dashcams)
 *
 * Copyright (c) 2026 Jylees. All rights reserved.
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NtfsRecover
{
    // A folder waiting to be read while walking the directory tree
    class DirJob
    {
        public byte[] Data;
        public string Path = "";    // \Photos\2026
        public string Shown = "";   // same, with deleted folders marked
        public bool Deleted;
        public int Depth;
    }

    // FAT12 / FAT16 / FAT32.
    // Deleting a file sets the first byte of its name to 0xE5 and frees its cluster chain in the FAT,
    // so the chain is gone. The start cluster and the size stay in the directory entry, and the file
    // is read as one contiguous piece from there. That is how most files on a camera card or USB
    // stick are stored, since they are written in one go onto mostly empty space.
    class Fat : Volume
    {
        int bps, fatBits;
        long fatOffset, fatBytes, rootOffset, rootEntries, dataOffset, rootCluster;
        uint[] fat;
        int nextId = 1;

        static int U16(byte[] b, int o) { return BitConverter.ToUInt16(b, o); }
        static long U32(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }

        public static bool Looks(byte[] b)
        {
            if (b.Length < 512 || b[510] != 0x55 || b[511] != 0xAA) return false;
            int bps = U16(b, 11), spc = b[13];
            if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096) return false;
            if (spc == 0 || (spc & (spc - 1)) != 0) return false;
            if (U16(b, 14) == 0 || b[16] == 0 || b[16] > 4) return false;
            return Encoding.ASCII.GetString(b, 0x52, 5) == "FAT32" || Encoding.ASCII.GetString(b, 0x36, 3) == "FAT";
        }

        public Fat(IRawSource s, byte[] b)
        {
            src = s;
            bps = U16(b, 11);
            ClusterSize = bps * b[13];
            int reserved = U16(b, 14), fats = b[16];
            rootEntries = U16(b, 17);
            long total = U16(b, 19);
            if (total == 0) total = U32(b, 32);
            long fatSectors = U16(b, 22);
            if (fatSectors == 0) fatSectors = U32(b, 36);
            fatOffset = reserved * (long)bps;
            fatBytes = fatSectors * bps;
            rootOffset = fatOffset + fats * fatBytes;
            long rootBytes = (rootEntries * 32 + bps - 1) / bps * bps;
            dataOffset = rootOffset + rootBytes;
            long clusters = (total * bps - dataOffset) / ClusterSize;
            fatBits = clusters < 4085 ? 12 : clusters < 65525 ? 16 : 32;
            if (fatBits == 32) rootCluster = U32(b, 44);
            TotalClusters = clusters + 2;
            TotalBytes = total * bps;
            if (clusters <= 0) throw new InvalidDataException("The FAT boot sector values are not valid.");

            // Read the first FAT into memory: one entry per cluster
            long need = Math.Min(fatBytes, (TotalClusters * fatBits + 7) / 8);
            byte[] raw = src.Read(fatOffset, (int)need);
            fat = new uint[TotalClusters];
            for (long c = 0; c < TotalClusters; c++)
            {
                if (fatBits == 32)
                {
                    if (c * 4 + 4 > raw.Length) break;
                    fat[c] = BitConverter.ToUInt32(raw, (int)(c * 4)) & 0x0FFFFFFF;
                }
                else if (fatBits == 16)
                {
                    if (c * 2 + 2 > raw.Length) break;
                    fat[c] = BitConverter.ToUInt16(raw, (int)(c * 2));
                }
                else
                {
                    long p = c * 3 / 2;
                    if (p + 2 > raw.Length) break;
                    int v = raw[p] | (raw[p + 1] << 8);
                    fat[c] = (uint)((c & 1) == 0 ? v & 0xFFF : v >> 4);
                }
            }
        }

        public override string FsName { get { return "FAT" + fatBits; } }
        public override long FirstCluster { get { return 2; } }
        public override long ClusterOffset(long c) { return dataOffset + (c - 2) * ClusterSize; }
        public override string Describe() { return string.Format("{0} volume: {1}-byte clusters", FsName, ClusterSize); }

        // A cluster is in use when its FAT entry is not zero.
        public override void LoadBitmap()
        {
            var map = new byte[(TotalClusters + 7) / 8];
            for (long c = 0; c < TotalClusters; c++)
                if (c < 2 || fat[c] != 0) map[c >> 3] |= (byte)(1 << (int)(c & 7));
            bitmapBase = 0;
            bitmap = map;
        }

        bool EndOfChain(uint v)
        {
            if (fatBits == 32) return v >= 0x0FFFFFF8;
            if (fatBits == 16) return v >= 0xFFF8;
            return v >= 0xFF8;
        }

        // Clusters of a live chain, at most maxBytes worth
        List<long> Chain(long start, long maxBytes)
        {
            var list = new List<long>();
            var seen = new HashSet<long>();
            long c = start;
            while (c >= 2 && c < TotalClusters && seen.Add(c) && list.Count * (long)ClusterSize < maxBytes)
            {
                list.Add(c);
                uint next = fat[c];
                if (next == 0 || EndOfChain(next)) break;
                c = next;
            }
            return list;
        }

        byte[] ReadClusters(List<long> clusters)
        {
            var ms = new MemoryStream();
            foreach (long c in clusters) ms.Write(src.Read(ClusterOffset(c), ClusterSize), 0, ClusterSize);
            return ms.ToArray();
        }

        public override List<Rec> ScanDeleted(Action<long, long> progress)
        {
            var found = new List<Rec>();
            var queue = new Queue<DirJob>();
            var seen = new HashSet<long>();
            byte[] root = fatBits == 32 ? ReadClusters(Chain(rootCluster, 32 << 20)) : src.Read(rootOffset, (int)(rootEntries * 32));
            if (fatBits == 32) seen.Add(rootCluster);
            queue.Enqueue(new DirJob { Data = root });
            long done = 0;
            while (queue.Count > 0)
            {
                ParseDir(queue.Dequeue(), found, queue, seen);
                done++;
                if (progress != null) progress(done, done + queue.Count);
            }
            return found;
        }

        static byte LfnChecksum(byte[] d, int off, byte first)
        {
            byte sum = 0;
            for (int i = 0; i < 11; i++)
                sum = (byte)((((sum & 1) << 7) | (sum >> 1)) + (i == 0 ? first : d[off + i]));
            return sum;
        }

        static string ShortName(byte[] d, int off, char first)
        {
            string n = (first + Encoding.Default.GetString(d, off + 1, 7)).TrimEnd();
            string e = Encoding.Default.GetString(d, off + 8, 3).TrimEnd();
            return e.Length > 0 ? n + "." + e : n;
        }

        internal static DateTime? DosTime(int date, int time)
        {
            try
            {
                if (date == 0) return null;
                return new DateTime(1980 + (date >> 9), (date >> 5) & 15, date & 31, time >> 11, (time >> 5) & 63, (time & 31) * 2, DateTimeKind.Local);
            }
            catch { return null; }
        }

        void ParseDir(DirJob job, List<Rec> found, Queue<DirJob> queue, HashSet<long> seen)
        {
            byte[] d = job.Data;
            var lfn = new List<int>();   // offsets of long-name entries before the current entry
            for (int off = 0; off + 32 <= d.Length; off += 32)
            {
                byte first = d[off];
                if (first == 0x00) break;   // end of the directory
                byte attr = d[off + 11];
                if (attr == 0x0F) { lfn.Add(off); continue; }
                if ((attr & 0x08) != 0 || first == '.') { lfn.Clear(); continue; }
                bool deleted = first == 0xE5;

                // The long name is spread over the entries just before this one, last part first.
                // For a deleted file the first byte of the short name is lost, so the checksum
                // stored in the long-name entries is used to find it again.
                string name = null;
                char shortFirst = deleted ? '_' : (char)first;
                if (lfn.Count > 0)
                {
                    byte want = d[lfn[lfn.Count - 1] + 13];
                    int match = -1;
                    if (!deleted) match = LfnChecksum(d, off, first) == want ? first : -1;
                    else for (int x = 0x20; x < 0x100 && match < 0; x++) if (x != 0xE5 && LfnChecksum(d, off, (byte)x) == want) match = x;
                    if (match >= 0)
                    {
                        if (deleted) shortFirst = Encoding.Default.GetString(new[] { (byte)match })[0];
                        var sb = new StringBuilder();
                        for (int k = lfn.Count - 1; k >= 0; k--)
                        {
                            int p = lfn[k];
                            foreach (int o in new[] { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 })
                            {
                                char ch = (char)BitConverter.ToUInt16(d, p + o);
                                if (ch == 0 || ch == 0xFFFF) { k = -1; break; }
                                sb.Append(ch);
                            }
                        }
                        if (sb.Length > 0) name = sb.ToString();
                    }
                }
                lfn.Clear();
                if (name == null) name = ShortName(d, off, shortFirst);
                if (name.Trim().Length == 0) continue;

                long hi = fatBits == 32 ? U16(d, off + 20) : 0;
                long cluster = U16(d, off + 26) + (hi << 16);
                long size = U32(d, off + 28);
                bool isDir = (attr & 0x10) != 0;
                bool gone = deleted || job.Deleted;

                if (isDir)
                {
                    if (cluster < 2 || cluster >= TotalClusters || job.Depth > 32 || !seen.Add(cluster)) continue;
                    // A deleted folder's chain is freed too: read its first clusters as they are.
                    byte[] data = gone ? src.Read(ClusterOffset(cluster), (int)Math.Min(8L * ClusterSize, (TotalClusters - cluster) * ClusterSize))
                                       : ReadClusters(Chain(cluster, 32 << 20));
                    // A real folder starts with the "." entry; anything else means the space was reused.
                    if (data.Length < 32 || data[0] != '.' || data[1] != ' ') continue;
                    queue.Enqueue(new DirJob
                    {
                        Data = data,
                        Path = job.Path + "\\" + name,
                        Shown = job.Shown + "\\" + (deleted ? name + "(deleted folder)" : name),
                        Deleted = gone,
                        Depth = job.Depth + 1
                    });
                    continue;
                }
                if (!gone) continue;

                var r = new Rec
                {
                    No = nextId++,
                    Name = name,
                    DataSize = size,
                    Modified = DosTime(U16(d, off + 24), U16(d, off + 22)),
                    Path = job.Shown + "\\" + name,
                    CleanPath = job.Path + "\\" + name,
                };
                if (size == 0) r.HasData = true;
                else if (cluster >= 2 && cluster < TotalClusters)
                {
                    long count = (size + ClusterSize - 1) / ClusterSize;
                    r.HasData = true;
                    r.Runs = new List<Run> { new Run { Lcn = cluster, Length = Math.Min(count, TotalClusters - cluster) } };
                    if (count > TotalClusters - cluster) r.LostClusters = count - (TotalClusters - cluster);
                }
                found.Add(r);
            }
        }
    }

    // exFAT (SD cards over 32 GB, many USB drives).
    // Deleting a file only clears the "in use" bit of its directory entries and frees its clusters
    // in the allocation bitmap. The name, size and start cluster all stay, and most files are
    // marked as stored in one piece, so a deleted file can usually be read back whole.
    class ExFat : Volume
    {
        long fatOffset, heapOffset, rootCluster;
        uint[] fat;
        int nextId = 1;

        static long U32(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }

        public ExFat(IRawSource s, byte[] b)
        {
            src = s;
            int bps = 1 << b[0x6C];
            ClusterSize = bps << b[0x6D];
            fatOffset = U32(b, 0x50) * bps;
            heapOffset = U32(b, 0x58) * bps;
            long count = U32(b, 0x5C);
            rootCluster = U32(b, 0x60);
            TotalClusters = count + 2;
            TotalBytes = (long)BitConverter.ToUInt64(b, 0x48) * bps;
            if (ClusterSize <= 0 || count <= 0) throw new InvalidDataException("The exFAT boot sector values are not valid.");
            byte[] raw = src.Read(fatOffset, (int)Math.Min(TotalClusters * 4, U32(b, 0x54) * bps));
            fat = new uint[TotalClusters];
            for (long c = 0; c < TotalClusters && c * 4 + 4 <= raw.Length; c++) fat[c] = BitConverter.ToUInt32(raw, (int)(c * 4));
        }

        public override string FsName { get { return "exFAT"; } }
        public override long FirstCluster { get { return 2; } }
        public override long ClusterOffset(long c) { return heapOffset + (c - 2) * ClusterSize; }
        public override string Describe() { return string.Format("exFAT volume: {0}-byte clusters", ClusterSize); }

        // Clusters of a stream: contiguous when NoFatChain is set, otherwise follow the FAT.
        // Returns null when a FAT chain is broken.
        List<Run> StreamRuns(long first, long length, bool noFatChain)
        {
            if (first < 2 || first >= TotalClusters) return null;
            long count = (length + ClusterSize - 1) / ClusterSize;
            if (count == 0) return new List<Run>();
            if (noFatChain) return new List<Run> { new Run { Lcn = first, Length = Math.Min(count, TotalClusters - first) } };
            var runs = new List<Run>();
            long c = first;
            var seen = new HashSet<long>();
            for (long i = 0; i < count; i++)
            {
                if (c < 2 || c >= TotalClusters || !seen.Add(c)) return null;
                if (runs.Count > 0 && runs[runs.Count - 1].Lcn + runs[runs.Count - 1].Length == c) runs[runs.Count - 1].Length++;
                else runs.Add(new Run { Lcn = c, Length = 1 });
                if (i + 1 < count) c = fat[c];
            }
            return runs;
        }

        byte[] ReadRuns(List<Run> runs, long max)
        {
            var ms = new MemoryStream();
            foreach (Run r in runs)
            {
                if (ms.Length >= max) break;
                int n = (int)Math.Min(r.Length * ClusterSize, max - ms.Length);
                ms.Write(src.Read(ClusterOffset(r.Lcn), n), 0, n);
            }
            return ms.ToArray();
        }

        byte[] RootData()
        {
            var runs = new List<Run>();
            var seen = new HashSet<long>();
            for (long c = rootCluster; c >= 2 && c < TotalClusters && seen.Add(c); c = fat[c])
            {
                runs.Add(new Run { Lcn = c, Length = 1 });
                if (fat[c] >= 0xFFFFFFF7) break;
            }
            return ReadRuns(runs, 32 << 20);
        }

        // The allocation bitmap is a file listed in the root folder (entry type 0x81).
        public override void LoadBitmap()
        {
            byte[] root = RootData();
            for (int off = 0; off + 32 <= root.Length; off += 32)
            {
                if (root[off] == 0) break;
                if (root[off] != 0x81) continue;
                long first = U32(root, off + 20);
                long len = (long)BitConverter.ToUInt64(root, off + 24);
                List<Run> runs = StreamRuns(first, len, false) ?? StreamRuns(first, len, true);
                if (runs == null) return;
                byte[] map = ReadRuns(runs, len);
                bitmapBase = 2;
                bitmap = map;
                return;
            }
        }

        public override List<Rec> ScanDeleted(Action<long, long> progress)
        {
            var found = new List<Rec>();
            var queue = new Queue<DirJob>();
            var seen = new HashSet<long> { rootCluster };
            queue.Enqueue(new DirJob { Data = RootData() });
            long done = 0;
            while (queue.Count > 0)
            {
                ParseDir(queue.Dequeue(), found, queue, seen);
                done++;
                if (progress != null) progress(done, done + queue.Count);
            }
            return found;
        }

        static bool KnownType(byte t)
        {
            switch (t & 0x7F)
            {
                case 0x00: return t == 0;
                case 0x01: case 0x02: case 0x03: case 0x05: case 0x40: case 0x41: return true;
                default: return false;
            }
        }

        void ParseDir(DirJob job, List<Rec> found, Queue<DirJob> queue, HashSet<long> seen)
        {
            byte[] d = job.Data;
            int entries = d.Length / 32;
            for (int i = 0; i < entries; i++)
            {
                int off = i * 32;
                byte type = d[off];
                if (type == 0x00) break;
                if ((type & 0x7F) != 0x05) continue;   // only File entries (0x85 live, 0x05 deleted) start a set
                int secondary = d[off + 1];
                if (secondary < 2) continue;
                if (i + secondary >= entries) break;
                int so = off + 32;
                if ((d[so] & 0x7F) != 0x40) continue;   // stream extension must follow
                bool deleted = (type & 0x80) == 0;
                bool isDir = (BitConverter.ToUInt16(d, off + 4) & 0x10) != 0;
                uint ts = BitConverter.ToUInt32(d, off + 12);
                bool noFatChain = (d[so + 1] & 0x02) != 0;
                int nameLen = d[so + 3];
                long first = U32(d, so + 20);
                long length = (long)BitConverter.ToUInt64(d, so + 24);

                var sb = new StringBuilder();
                for (int k = 2; k <= secondary && sb.Length < nameLen; k++)
                {
                    int no = off + k * 32;
                    if (no + 32 > d.Length || (d[no] & 0x7F) != 0x41) break;
                    for (int c = 0; c < 15 && sb.Length < nameLen; c++) sb.Append((char)BitConverter.ToUInt16(d, no + 2 + c * 2));
                }
                i += secondary;
                string name = sb.ToString();
                if (name.Length == 0) continue;
                bool gone = deleted || job.Deleted;

                if (isDir)
                {
                    if (job.Depth > 32 || first < 2 || first >= TotalClusters || !seen.Add(first)) continue;
                    List<Run> runs = StreamRuns(first, length, noFatChain);
                    if (runs == null) runs = StreamRuns(first, length, true);
                    if (runs == null) continue;
                    byte[] data = ReadRuns(runs, 32 << 20);
                    if (data.Length < 32 || !KnownType(data[0])) continue;   // the space was reused
                    queue.Enqueue(new DirJob
                    {
                        Data = data,
                        Path = job.Path + "\\" + name,
                        Shown = job.Shown + "\\" + (deleted ? name + "(deleted folder)" : name),
                        Deleted = gone,
                        Depth = job.Depth + 1
                    });
                    continue;
                }
                if (!gone) continue;

                var r = new Rec
                {
                    No = nextId++,
                    Name = name,
                    DataSize = length,
                    Modified = Fat.DosTime((int)(ts >> 16), (int)(ts & 0xFFFF)),
                    Path = job.Shown + "\\" + name,
                    CleanPath = job.Path + "\\" + name,
                    HasData = true
                };
                if (length > 0)
                {
                    // A deleted file's FAT chain may be stale; fall back to one contiguous piece.
                    List<Run> runs = StreamRuns(first, length, noFatChain);
                    if (runs == null && !noFatChain) runs = StreamRuns(first, length, true);
                    if (runs == null) r.HasData = false;
                    else r.Runs = runs;
                }
                found.Add(r);
            }
        }
    }
}
