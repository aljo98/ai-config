# Ustvari assets/app.ico (večločljivostna ikona: drsniki "konfiguracija" na modro-vijoličnem ozadju).
# Zagon: powershell -File assets/make-icon.ps1
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
$out = Join-Path $PSScriptRoot 'app.ico'
$sizes = 16, 24, 32, 48, 64, 128, 256

function New-RoundedPath([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [single]($s * 0.04)
    $box = New-RoundedPath $pad $pad ($s - 2 * $pad) ($s - 2 * $pad) ([single]($s * 0.22))
    $rect = New-Object System.Drawing.RectangleF 0, 0, $s, $s
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 37, 99, 235)), ([System.Drawing.Color]::FromArgb(255, 124, 58, 237)), 45
    $g.FillPath($bg, $box)

    # tri drsniki: vodoravna črta + okrogel gumb
    $white = [System.Drawing.Color]::FromArgb(255, 255, 255, 255)
    $lineW = [single]([Math]::Max(1.5, $s * 0.07))
    $pen = New-Object System.Drawing.Pen $white, $lineW
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $knob = New-Object System.Drawing.SolidBrush $white
    $knobBg = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 79, 70, 229))
    $x0 = $s * 0.22; $x1 = $s * 0.78
    $rows = @(@{ y = 0.30; k = 0.62 }, @{ y = 0.50; k = 0.36 }, @{ y = 0.70; k = 0.55 })
    foreach ($r in $rows) {
        $y = [single]($s * $r.y)
        $g.DrawLine($pen, [single]$x0, $y, [single]$x1, $y)
        $kr = [single]($s * 0.085)
        $kx = [single]($s * $r.k)
        $g.FillEllipse($knob, $kx - $kr, $y - $kr, 2 * $kr, 2 * $kr)
        $ir = [single]($kr * 0.5)
        $g.FillEllipse($knobBg, $kx - $ir, $y - $ir, 2 * $ir, 2 * $ir)
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return , $ms.ToArray()
}

$pngs = @()
foreach ($s in $sizes) { $pngs += , (New-IconPng $s) }

$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Dispose(); $fs.Dispose()
Write-Host "Ikona: $out ($((Get-Item $out).Length) B)"
