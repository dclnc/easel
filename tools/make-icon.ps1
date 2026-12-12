# Renders the Easel logo into
# src/Easel/Assets/app.ico (multi-size) and logo.png. Run with Windows PowerShell.
param([string]$OutDir = (Join-Path $PSScriptRoot '..\src\Easel\Assets'))

Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $OutDir | Out-Null

function New-LogoBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 32.0
    $g.ScaleTransform($s, $s)

    # Rounded square, rx = 7
    $r = 7.0; $d = $r * 2
    $bg = New-Object System.Drawing.Drawing2D.GraphicsPath
    $bg.AddArc(0, 0, $d, $d, 180, 90)
    $bg.AddArc(32 - $d, 0, $d, $d, 270, 90)
    $bg.AddArc(32 - $d, 32 - $d, $d, $d, 0, 90)
    $bg.AddArc(0, 32 - $d, $d, $d, 90, 90)
    $bg.CloseFigure()
    $blue = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0x2f, 0x8a, 0xe0))
    $g.FillPath($blue, $bg)

    # Easel legs, top peg and tray
    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 2.4)
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawLine($pen, 12.0, 20.0, 8.6, 27.0)
    $g.DrawLine($pen, 20.0, 20.0, 23.4, 27.0)
    $g.DrawLine($pen, 16.0, 20.0, 16.0, 25.6)
    $g.DrawLine($pen, 16.0, 4.6, 16.0, 7.0)
    $g.DrawLine($pen, 6.6, 21.2, 25.4, 21.2)

    # The canvas: a white sheet with a sun and a hill
    $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $sheet = New-Object System.Drawing.Drawing2D.GraphicsPath
    $cr = 1.6; $cd = $cr * 2
    $sheet.AddArc(7.5, 7.0, $cd, $cd, 180, 90)
    $sheet.AddArc(24.5 - $cd, 7.0, $cd, $cd, 270, 90)
    $sheet.AddArc(24.5 - $cd, 19.5 - $cd, $cd, $cd, 0, 90)
    $sheet.AddArc(7.5, 19.5 - $cd, $cd, $cd, 90, 90)
    $sheet.CloseFigure()
    $g.FillPath($white, $sheet)
    $yellow = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0xff, 0xb8, 0x2e))
    $g.FillEllipse($yellow, 18.2, 9.2, 4.2, 4.2)
    $hill = New-Object System.Drawing.Drawing2D.GraphicsPath
    $hill.AddBezier(9.2, 17.9, 11.5, 12.6, 14.5, 12.6, 17.0, 15.6)
    $hill.AddBezier(17.0, 15.6, 18.8, 17.4, 20.8, 16.2, 22.8, 17.9)
    $hill.CloseFigure()
    $navy = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 0x1f, 0x5f, 0xa8))
    $g.FillPath($navy, $hill)

    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = @()
foreach ($sz in $sizes) {
    $bmp = New-LogoBitmap $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
    $bmp.Dispose()
}

# ICO container with PNG-compressed entries.
$icoPath = Join-Path $OutDir 'app.ico'
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]
    $dim = if ($sz -ge 256) { 0 } else { $sz }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($png in $pngs) { $bw.Write($png) }
$bw.Dispose(); $fs.Dispose()

$logo = New-LogoBitmap 256
$logo.Save((Join-Path $OutDir 'logo.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$logo.Dispose()
Write-Host "Wrote $icoPath and logo.png"
