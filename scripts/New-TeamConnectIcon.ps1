# Generates Client/Assets/TeamConnect.ico (original artwork, MIT licensed with this repository).
# Usage: .\scripts\New-TeamConnectIcon.ps1 -OutDir .\Client\Assets
param([string]$OutDir)
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-Pen([System.Drawing.Color]$c, [float]$w) {
    $pen = New-Object System.Drawing.Pen($c, $w)
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    return $pen
}

# Draws the icon on a 256x256 design grid; $boost thickens strokes for tiny sizes.
function Render([int]$size, [float]$boost) {
    $ss = 4                                  # supersampling factor
    $big = New-Object System.Drawing.Bitmap ($size * $ss), ($size * $ss)
    $g = [System.Drawing.Graphics]::FromImage($big)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size * $ss / 256.0
    $g.ScaleTransform($s, $s)

    # Background tile: accent gradient
    $bg = New-RoundRect 8 8 240 240 56
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 8, 8), (New-Object System.Drawing.PointF 248, 248),
        [System.Drawing.Color]::FromArgb(255, 0x6A, 0x96, 0xFF), [System.Drawing.Color]::FromArgb(255, 0x34, 0x4C, 0xD6))
    $g.FillPath($grad, $bg)
    # Soft top highlight
    $hl = New-RoundRect 8 8 240 120 56
    $hlBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, 8), (New-Object System.Drawing.PointF 0, 128),
        [System.Drawing.Color]::FromArgb(40, 255, 255, 255), [System.Drawing.Color]::FromArgb(0, 255, 255, 255))
    $g.FillPath($hlBrush, $hl)

    $white = [System.Drawing.Color]::White
    # Monitor screen
    $screen = New-RoundRect 46 58 164 112 18
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0x10, 0x18, 0x34))), $screen)
    $g.DrawPath((New-Pen $white (11 * $boost)), $screen)
    # Stand
    $g.FillRectangle((New-Object System.Drawing.SolidBrush $white), 117, 170, 22, 20)
    $g.FillPath((New-Object System.Drawing.SolidBrush $white), (New-RoundRect 84 186 88 14 7))

    # Arrows: outgoing (cyan, right) and incoming (green, left)
    $sw = 12 * $boost
    $cyan = New-Pen ([System.Drawing.Color]::FromArgb(255, 0x56, 0xE0, 0xFF)) $sw
    $g.DrawLine($cyan, 82, 98, 168, 98)
    $g.DrawLines($cyan, [System.Drawing.PointF[]]@((New-Object System.Drawing.PointF 148, 80), (New-Object System.Drawing.PointF 170, 98), (New-Object System.Drawing.PointF 148, 116)))
    $green = New-Pen ([System.Drawing.Color]::FromArgb(255, 0x6E, 0xE7, 0x9A)) $sw
    $g.DrawLine($green, 174, 134, 88, 134)
    $g.DrawLines($green, [System.Drawing.PointF[]]@((New-Object System.Drawing.PointF 108, 116), (New-Object System.Drawing.PointF 86, 134), (New-Object System.Drawing.PointF 108, 152)))
    $g.Dispose()

    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g2 = [System.Drawing.Graphics]::FromImage($bmp)
    $g2.InterpolationMode = 'HighQualityBicubic'
    $g2.PixelOffsetMode = 'HighQuality'
    $g2.DrawImage($big, 0, 0, $size, $size)
    $g2.Dispose(); $big.Dispose()
    return $bmp
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = @()
foreach ($sz in $sizes) {
    $boost = if ($sz -le 16) { 1.7 } elseif ($sz -le 32) { 1.35 } else { 1.0 }
    $bmp = Render $sz $boost
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $pngs += , $ms.ToArray()
}

# ICO container with PNG-compressed entries
$out = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $out
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $pngs[$i].Length
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $OutDir 'TeamConnect.ico'), $out.ToArray())
'ok'
