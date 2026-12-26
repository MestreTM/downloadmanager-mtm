# Gera o ícone do programa (.ico) e os ícones da extensão (.png).
param([string]$Root = (Split-Path $PSScriptRoot))
Add-Type -AssemblyName System.Drawing
function New-Logo([int]$s) {
    $b = [Drawing.Bitmap]::new($s, $s); $g = [Drawing.Graphics]::FromImage($b)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.ScaleTransform($s / 64, $s / 64)
    $p = [Drawing.Drawing2D.GraphicsPath]::new(); $d = 26
    $p.AddArc(1, 1, $d, $d, 180, 90); $p.AddArc(63 - $d, 1, $d, $d, 270, 90); $p.AddArc(63 - $d, 63 - $d, $d, $d, 0, 90); $p.AddArc(1, 63 - $d, $d, $d, 90, 90); $p.CloseFigure()
    $bg = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Point]::new(0, 0), [Drawing.Point]::new(0, 64), [Drawing.Color]::FromArgb(255, 45, 140, 240), [Drawing.Color]::FromArgb(255, 14, 78, 180))
    $g.FillPath($bg, $p)
    $arrow = [Drawing.PointF[]]@([Drawing.PointF]::new(25, 11), [Drawing.PointF]::new(39, 11), [Drawing.PointF]::new(39, 27), [Drawing.PointF]::new(50, 27), [Drawing.PointF]::new(32, 45), [Drawing.PointF]::new(14, 27), [Drawing.PointF]::new(25, 27))
    $g.FillPolygon([Drawing.Brushes]::White, $arrow)
    $g.FillRectangle([Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(255, 126, 224, 129)), 14, 49, 36, 6)
    $g.Dispose(); $b
}
function Get-Png($bmp) { $m = [IO.MemoryStream]::new(); $bmp.Save($m, [Drawing.Imaging.ImageFormat]::Png); , $m.ToArray() }
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) { , (Get-Png (New-Logo $s)) }
$ms = [IO.MemoryStream]::new(); $w = [IO.BinaryWriter]::new($ms)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count); $offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $v = [byte]($sizes[$i] % 256); $w.Write($v); $w.Write($v); $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset); $offset += $images[$i].Length
}
foreach ($i in $images) { $w.Write([byte[]]$i) }
[IO.File]::WriteAllBytes("$Root\src\MDM.App\Assets\mdm.ico", $ms.ToArray())
foreach ($s in 16, 32, 48, 128) { [IO.File]::WriteAllBytes("$Root\extension\icons\$s.png", (Get-Png (New-Logo $s))) }
(New-Logo 256).Save("$Root\src\MDM.App\Assets\logo.png")
