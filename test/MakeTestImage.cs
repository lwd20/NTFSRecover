/*
 * MakeTestImage - builds a small NTFS image for testing NtfsRecover
 *
 * Copyright (c) 2026 Jylees. All rights reserved.
 *
 * Writes a handful of MFT records straight into a 1 MB image: a normal file, a fragmented
 * file, a file inside a deleted folder, a zeroed (TRIMmed) file, an orphan, a partly
 * overwritten file, a large file whose runs are split over an extension record, a cluster
 * bitmap, and JPG / PNG / PDF / ZIP files left in free space with no record at all.
 * The expected contents are written next to the image for hash comparison.
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

static class MakeTestImage
{
    const int Bps = 512, Spc = 8, Cluster = Bps * Spc, RecSize = 1024, MftLcn = 4, MftRecords = 32, BitmapLcn = 12;
    static byte[] img = new byte[256 * Cluster];   // 1 MiB
    static string outDir;

    static void Main(string[] args)
    {
        outDir = Path.GetDirectoryName(Path.GetFullPath(args[0]));

        // Boot sector
        Encoding.ASCII.GetBytes("NTFS    ").CopyTo(img, 3);
        BitConverter.GetBytes((ushort)Bps).CopyTo(img, 0x0B);
        img[0x0D] = Spc;
        BitConverter.GetBytes((long)(img.Length / Bps)).CopyTo(img, 0x28);
        BitConverter.GetBytes((long)MftLcn).CopyTo(img, 0x30);
        img[0x40] = 0xF6; // -10 => 1024-byte records

        long ft = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Local).ToFileTimeUtc();

        Rec(0, 1, true, false, "$MFT", 5, 5, ft, null, Runs(new long[] { 8, MftLcn }), MftRecords * RecSize);
        Rec(5, 5, true, true, ".", 5, 5, ft, null, null, 0);

        // $Bitmap: clusters 0-12 (boot, MFT, bitmap) and 61 are in use, the rest is free
        var bitmap = new byte[256 / 8];
        for (int c = 0; c <= BitmapLcn; c++) bitmap[c >> 3] |= (byte)(1 << (c & 7));
        bitmap[61 >> 3] |= (byte)(1 << (61 & 7));
        Put(BitmapLcn, bitmap);
        Rec(6, 6, true, false, "$Bitmap", 5, 5, ft, null, Runs(new long[] { 1, BitmapLcn }), bitmap.Length);

        Rec(16, 2, false, false, "test.txt", 5, 5, ft + 1, Encoding.UTF8.GetBytes("hello recover\r\n"), null, 0);

        byte[] photo = Pattern(6000, 7);
        Put(20, photo);
        Rec(17, 4, false, false, "photo.jpg", 5, 5, ft + 2, null, Runs(new long[] { 2, 20 }), photo.Length);

        Rec(18, 1, true, false, "alive.txt", 5, 5, ft + 3, Encoding.UTF8.GetBytes("still here"), null, 0);
        Rec(19, 3, false, true, "docs", 5, 5, ft + 4, null, null, 0);              // deleted folder (seq 2 -> 3)
        Rec(20, 2, false, false, "note.txt", 19, 2, ft + 5, Encoding.UTF8.GetBytes("in deleted folder"), null, 0);
        Rec(21, 2, false, false, "trimmed.bin", 5, 5, ft + 6, null, Runs(new long[] { 1, 30 }), 100); // cluster 30 is zeros
        byte[] frag = Pattern(8000, 13);
        byte[] a = new byte[Cluster], b = new byte[Cluster];
        Array.Copy(frag, 0, a, 0, Cluster);
        Array.Copy(frag, Cluster, b, 0, frag.Length - Cluster);
        Put(40, a); Put(25, b);
        Rec(22, 2, false, false, "frag.dat", 5, 5, ft + 7, null, Runs(new long[] { 1, 40, 1, 25 }), frag.Length); // negative run offset
        Rec(23, 2, false, false, "orphan.txt", 99, 1, ft + 8, Encoding.UTF8.GetBytes("orphan"), null, 0);

        // Half overwritten: cluster 61 is marked in use by the bitmap
        Put(60, Pattern(2 * Cluster, 3));
        Rec(24, 2, false, false, "reused.dat", 5, 5, ft + 9, null, Runs(new long[] { 2, 60 }), 2 * Cluster);

        // Large fragmented file: VCN 0-1 in the base record, VCN 2-4 in extension record 27.
        // The base was deleted (seq 2 -> 3); the extension still points to seq 2.
        byte[] big = Pattern(5 * Cluster - 123, 17);
        Put(100, Slice(big, 0, 2 * Cluster));
        Put(120, Slice(big, 2 * Cluster, big.Length - 2 * Cluster));
        Rec(26, 3, false, false, "big.bin", 5, 5, ft + 10, null, Runs(new long[] { 2, 100 }), big.Length, attrList: true);
        Rec(27, 2, false, false, null, 0, 0, ft, null, Runs(new long[] { 3, 120 }), 0, baseNo: 26, baseSeq: 2, startVcn: 2);

        // Files in free space with no record at all, for --carve
        byte[] jpg = MakeJpeg(), png = MakePng(), pdf = MakePdf(), zip = MakeZip();
        Put(150, jpg); Put(170, png); Put(180, pdf); Put(190, zip);

        File.WriteAllBytes(args[0], img);
        Save("expected_photo.jpg", photo);
        Save("expected_frag.dat", frag);
        Save("expected_big.bin", big);
        Save("expected_carve.jpg", jpg);
        Save("expected_carve.png", png);
        Save("expected_carve.pdf", pdf);
        Save("expected_carve.zip", zip);
        Console.WriteLine("test image written");
    }

    static void Save(string name, byte[] data) { File.WriteAllBytes(Path.Combine(outDir, name), data); }
    static byte[] Pattern(int n, int mul) { var p = new byte[n]; for (int i = 0; i < n; i++) p[i] = (byte)(i * mul + 1); return p; }
    static byte[] Slice(byte[] s, int off, int n) { var r = new byte[n]; Array.Copy(s, off, r, 0, n); return r; }
    static void Put(long lcn, byte[] data) { Array.Copy(data, 0, img, lcn * Cluster, data.Length); }

    static byte[] MakeJpeg()
    {
        var o = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        o.AddRange(Encoding.ASCII.GetBytes("JFIF\0"));
        o.AddRange(new byte[] { 1, 1, 0, 0, 1, 0, 1, 0, 0 });
        o.AddRange(new byte[] { 0xFF, 0xDA, 0x00, 0x08, 1, 1, 0, 0, 0x3F, 0 });
        for (int i = 0; i < 5000; i++) o.Add((byte)((i * 7) % 255));   // never 0xFF
        o.Add(0xFF); o.Add(0xD9);
        return o.ToArray();
    }

    static void Chunk(List<byte> o, string type, byte[] data)
    {
        o.Add((byte)(data.Length >> 24)); o.Add((byte)(data.Length >> 16)); o.Add((byte)(data.Length >> 8)); o.Add((byte)data.Length);
        o.AddRange(Encoding.ASCII.GetBytes(type));
        o.AddRange(data);
        o.AddRange(new byte[4]);   // CRC is not checked by the carver
    }

    static byte[] MakePng()
    {
        var o = new List<byte> { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };
        Chunk(o, "IHDR", new byte[13]);
        Chunk(o, "IDAT", Pattern(3000, 5));
        Chunk(o, "IEND", new byte[0]);
        return o.ToArray();
    }

    static byte[] MakePdf()
    {
        var sb = new StringBuilder("%PDF-1.4\n");
        for (int i = 0; i < 100; i++) sb.Append("% filler line ").Append(i).Append('\n');
        sb.Append("%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    static byte[] MakeZip()
    {
        var o = new List<byte>();
        byte[] name = Encoding.ASCII.GetBytes("a.txt"), data = Encoding.ASCII.GetBytes("hi");
        o.AddRange(new byte[] { (byte)'P', (byte)'K', 3, 4, 20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        o.AddRange(BitConverter.GetBytes(data.Length)); o.AddRange(BitConverter.GetBytes(data.Length));
        o.AddRange(BitConverter.GetBytes((ushort)name.Length)); o.AddRange(new byte[2]);
        o.AddRange(name); o.AddRange(data);
        int cdOff = o.Count;
        o.AddRange(new byte[] { (byte)'P', (byte)'K', 1, 2, 20, 0, 20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        o.AddRange(BitConverter.GetBytes(data.Length)); o.AddRange(BitConverter.GetBytes(data.Length));
        o.AddRange(BitConverter.GetBytes((ushort)name.Length));
        o.AddRange(new byte[12]);                     // extra, comment, disk, internal and external attributes
        o.AddRange(BitConverter.GetBytes(0));         // local header offset
        o.AddRange(name);
        int cdSize = o.Count - cdOff;
        o.AddRange(new byte[] { (byte)'P', (byte)'K', 5, 6, 0, 0, 0, 0, 1, 0, 1, 0 });
        o.AddRange(BitConverter.GetBytes(cdSize)); o.AddRange(BitConverter.GetBytes(cdOff));
        o.AddRange(new byte[2]);
        return o.ToArray();
    }

    // Encodes (length, LCN) pairs as data runs
    static byte[] Runs(long[] pairs)
    {
        var o = new List<byte>();
        long prev = 0;
        for (int i = 0; i < pairs.Length; i += 2)
        {
            byte[] len = Signed(pairs[i], false), off = Signed(pairs[i + 1] - prev, true);
            prev = pairs[i + 1];
            o.Add((byte)((off.Length << 4) | len.Length));
            o.AddRange(len); o.AddRange(off);
        }
        o.Add(0);
        return o.ToArray();
    }
    static byte[] Signed(long v, bool signed)
    {
        for (int n = 1; n <= 8; n++)
        {
            long min = -(1L << (8 * n - 1)), max = (1L << (8 * n - 1)) - 1;
            if (!signed) { min = 0; max = n == 8 ? long.MaxValue : (1L << (8 * n - 1)) - 1; }
            if (v >= min && v <= max) { var r = new byte[n]; for (int i = 0; i < n; i++) r[i] = (byte)(v >> (8 * i)); return r; }
        }
        throw new Exception();
    }

    static int Align8(int n) { return (n + 7) & ~7; }

    // name == null writes an extension record: no $STANDARD_INFORMATION or $FILE_NAME, only $DATA
    static void Rec(int no, ushort seq, bool inUse, bool dir, string name, long parent, ushort parentSeq, long ft,
                    byte[] residentData, byte[] runs, long realSize,
                    bool attrList = false, long baseNo = 0, ushort baseSeq = 0, long startVcn = 0)
    {
        var r = new byte[RecSize];
        Encoding.ASCII.GetBytes("FILE").CopyTo(r, 0);
        BitConverter.GetBytes((ushort)0x30).CopyTo(r, 4);
        BitConverter.GetBytes((ushort)3).CopyTo(r, 6);
        BitConverter.GetBytes(seq).CopyTo(r, 0x10);
        BitConverter.GetBytes((ushort)1).CopyTo(r, 0x12);
        BitConverter.GetBytes((ushort)0x38).CopyTo(r, 0x14);
        BitConverter.GetBytes((ushort)((inUse ? 1 : 0) | (dir ? 2 : 0))).CopyTo(r, 0x16);
        BitConverter.GetBytes(RecSize).CopyTo(r, 0x1C);
        BitConverter.GetBytes((ulong)baseNo | ((ulong)baseSeq << 48)).CopyTo(r, 0x20);
        int off = 0x38;

        if (name != null)
        {
            var si = new byte[0x48];
            for (int k = 0; k < 4; k++) BitConverter.GetBytes(ft).CopyTo(si, k * 8);
            off = Resident(r, off, 0x10, si);

            if (attrList) off = Resident(r, off, 0x20, new byte[0x20]);   // content is not read by NtfsRecover

            byte[] nameBytes = Encoding.Unicode.GetBytes(name);
            var fn = new byte[0x42 + nameBytes.Length];
            BitConverter.GetBytes((ulong)parent | ((ulong)parentSeq << 48)).CopyTo(fn, 0);
            BitConverter.GetBytes(realSize).CopyTo(fn, 0x30);
            fn[0x40] = (byte)name.Length; fn[0x41] = 1;
            nameBytes.CopyTo(fn, 0x42);
            off = Resident(r, off, 0x30, fn);
        }

        if (residentData != null) off = Resident(r, off, 0x80, residentData);
        else if (runs != null)
        {
            int len = Align8(0x40 + runs.Length);
            BitConverter.GetBytes(0x80u).CopyTo(r, off);
            BitConverter.GetBytes(len).CopyTo(r, off + 4);
            r[off + 8] = 1;
            BitConverter.GetBytes((ushort)0x40).CopyTo(r, off + 0x0A);
            BitConverter.GetBytes(startVcn).CopyTo(r, off + 0x10);
            BitConverter.GetBytes((ushort)0x40).CopyTo(r, off + 0x20);
            BitConverter.GetBytes(startVcn == 0 ? realSize : 0).CopyTo(r, off + 0x30);
            BitConverter.GetBytes(startVcn == 0 ? realSize : 0).CopyTo(r, off + 0x38);
            runs.CopyTo(r, off + 0x40);
            off += len;
        }
        BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(r, off);
        BitConverter.GetBytes(off + 8).CopyTo(r, 0x18);

        // Fixup (update sequence)
        ushort usn = 0x0007;
        BitConverter.GetBytes(usn).CopyTo(r, 0x30);
        for (int i = 1; i <= 2; i++)
        {
            int p = i * 512 - 2;
            r[0x30 + 2 * i] = r[p]; r[0x30 + 2 * i + 1] = r[p + 1];
            BitConverter.GetBytes(usn).CopyTo(r, p);
        }
        Array.Copy(r, 0, img, (long)MftLcn * Cluster + no * RecSize, RecSize);
    }

    static int Resident(byte[] r, int off, uint type, byte[] content)
    {
        int len = Align8(0x18 + content.Length);
        BitConverter.GetBytes(type).CopyTo(r, off);
        BitConverter.GetBytes(len).CopyTo(r, off + 4);
        BitConverter.GetBytes((ushort)0x18).CopyTo(r, off + 0x0A);
        BitConverter.GetBytes(content.Length).CopyTo(r, off + 0x10);
        BitConverter.GetBytes((ushort)0x18).CopyTo(r, off + 0x14);
        content.CopyTo(r, off + 0x18);
        return off + len;
    }
}
