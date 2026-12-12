# Draws SyncDeck's icon (a blue tile with two arrows going round, one white, one warm) as icon-256.png + a multi-size icon.ico.
param([string]$Out = (Join-Path $PSScriptRoot '..\SyncDeck\Assets'))
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-Frame([int]$s) {
  $bmp = New-Object System.Drawing.Bitmap $s, $s
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'; $g.Clear([System.Drawing.Color]::Transparent)
  $f = $s / 256.0
  function RoundRect($x, $y, $w, $h, $r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddArc([float]$x, [float]$y, [float]($r * 2), [float]($r * 2), 180, 90)
    $p.AddArc([float]($x + $w - $r * 2), [float]$y, [float]($r * 2), [float]($r * 2), 270, 90)
    $p.AddArc([float]($x + $w - $r * 2), [float]($y + $h - $r * 2), [float]($r * 2), [float]($r * 2), 0, 90)
    $p.AddArc([float]$x, [float]($y + $h - $r * 2), [float]($r * 2), [float]($r * 2), 90, 90)
    $p.CloseFigure(); $p
  }
  # the tile: a blue rounded square filling the icon
  $tile = RoundRect (8 * $f) (8 * $f) (240 * $f) (240 * $f) (52 * $f)
  $p0 = New-Object System.Drawing.PointF 0, 0
  $p1 = New-Object System.Drawing.PointF 0, ([float](256 * $f))
  $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $p0, $p1, ([System.Drawing.Color]::FromArgb(255, 0x4F, 0xA3, 0xFF)), ([System.Drawing.Color]::FromArgb(255, 0x1E, 0x5F, 0xD6))
  $g.FillPath($grad, $tile)
  # two arrows chasing each other round a circle (white, and a warm one)
  if ($s -ge 32) { $w = [float](26 * $f) } else { $w = [float](34 * $f) }
  $r = 70 * $f; $cx = 128 * $f; $cy = 128 * $f
  $rect = New-Object System.Drawing.RectangleF ([float]($cx - $r)), ([float]($cy - $r)), ([float]($r * 2)), ([float]($r * 2))
  foreach ($arc in @(@(200, 125, 0xFF, 0xFF, 0xFF), @(20, 125, 0xFF, 0xD3, 0x6E))) {
    $col = [System.Drawing.Color]::FromArgb(255, $arc[2], $arc[3], $arc[4])
    $pen = New-Object System.Drawing.Pen $col, $w
    $pen.StartCap = 'Round'; $pen.EndCap = 'Flat'
    $g.DrawArc($pen, $rect, [float]$arc[0], [float]$arc[1])
    # the arrow head at the arc's end, pointing along the circle
    $end = ($arc[0] + $arc[1]) * [Math]::PI / 180
    $ex = $cx + $r * [Math]::Cos($end); $ey = $cy + $r * [Math]::Sin($end)
    $tx = -[Math]::Sin($end); $ty = [Math]::Cos($end)   # direction of travel
    $nx = [Math]::Cos($end); $ny = [Math]::Sin($end)    # outwards
    $hl = 46 * $f; $hw = 34 * $f
    $pts = @((New-Object System.Drawing.PointF ([float]($ex + $tx * $hl * 0.75)), ([float]($ey + $ty * $hl * 0.75))),
             (New-Object System.Drawing.PointF ([float]($ex + $nx * $hw - $tx * $hl * 0.25)), ([float]($ey + $ny * $hw - $ty * $hl * 0.25))),
             (New-Object System.Drawing.PointF ([float]($ex - $nx * $hw - $tx * $hl * 0.25)), ([float]($ey - $ny * $hw - $ty * $hl * 0.25))))
    $g.FillPolygon((New-Object System.Drawing.SolidBrush $col), [System.Drawing.PointF[]]$pts)
  }
  $g.Dispose(); $bmp
}

$big = New-Frame 256; $big.Save((Join-Path $Out 'icon-256.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) { $ms = New-Object IO.MemoryStream; (New-Frame $s).Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); ,$ms.ToArray() }
$fs = [IO.File]::Create((Join-Path $Out 'icon.ico')); $w = New-Object IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
  $d = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
  $w.Write([byte]$d); $w.Write([byte]$d); $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
  $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset); $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Close()
"icon written to $Out"
