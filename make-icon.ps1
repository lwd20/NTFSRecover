# Draws app.ico (a drive with an "up" arrow: bring files back) in the sizes Windows uses.
Add-Type -AssemblyName System.Drawing
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = @()
foreach ($n in $sizes) {
    $bmp = New-Object Drawing.Bitmap $n, $n
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $k = $n / 32.0

    # Rounded blue tile
    $r = [Math]::Max(2, 7 * $k); $m = [Math]::Max(0.5, 1 * $k); $w = $n - 2 * $m
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $path.AddArc($m, $m, 2 * $r, 2 * $r, 180, 90)
    $path.AddArc($m + $w - 2 * $r, $m, 2 * $r, 2 * $r, 270, 90)
    $path.AddArc($m + $w - 2 * $r, $m + $w - 2 * $r, 2 * $r, 2 * $r, 0, 90)
    $path.AddArc($m, $m + $w - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $path.CloseFigure()
    $top = [Drawing.Color]::FromArgb(255, 38, 132, 232); $bot = [Drawing.Color]::FromArgb(255, 0, 84, 180)
    $grad = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.PointF 0, 0), (New-Object Drawing.PointF 0, $n), $top, $bot
    $g.FillPath($grad, $path)

    # Drive slot at the bottom
    $dy = 21.5 * $k; $dh = 6 * $k
    $drive = New-Object Drawing.RectangleF (7 * $k), $dy, (18 * $k), $dh
    $g.FillRectangle((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(235, 255, 255, 255))), $drive)
    if ($n -ge 24) { $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 60, 200, 120))), 20.5 * $k, $dy + 1.8 * $k, 2.4 * $k, 2.4 * $k) }

    # Up arrow
    $pen = New-Object Drawing.Pen ([Drawing.Color]::White), ([Math]::Max(1.6, 3.2 * $k))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $g.DrawLine($pen, 16 * $k, 17.5 * $k, 16 * $k, 6.5 * $k)
    $g.DrawLines($pen, [Drawing.PointF[]]@((New-Object Drawing.PointF (10.5 * $k), (12 * $k)), (New-Object Drawing.PointF (16 * $k), (6.5 * $k)), (New-Object Drawing.PointF (21.5 * $k), (12 * $k))))
    $g.Dispose()

    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
    if ($n -eq 256) { $bmp.Save("$PSScriptRoot\icon-256.png") }
    $bmp.Dispose()
}

# ICO container with PNG images
$out = New-Object IO.MemoryStream
$bw = New-Object IO.BinaryWriter $out
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $n = $sizes[$i]; $d = if ($n -ge 256) { 0 } else { $n }
    $bw.Write([byte]$d); $bw.Write([byte]$d); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]$pngs[$i].Length); $bw.Write([UInt32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
[IO.File]::WriteAllBytes("$PSScriptRoot\app.ico", $out.ToArray())
"app.ico written"
