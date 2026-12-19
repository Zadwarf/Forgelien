# Génère les images de la marque Forgelien à partir des SVG (rendu par Microsoft Edge sans fenêtre) :
# PNG de l'icône (16 à 256 px), forgelien.ico, logo PNG, et images de l'assistant d'installation (BMP).
# Usage : powershell -ExecutionPolicy Bypass -File assets\brand\build-brand.ps1
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$here = $PSScriptRoot
$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
if (-not (Test-Path $edge)) { $edge = "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe" }
$tmp = Join-Path $env:TEMP ("forgelien-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory $tmp | Out-Null

function Render([string]$svg, [int]$w, [int]$h, [string]$png, [string]$background = "transparent") {
    $uri = ([Uri](Join-Path $here $svg)).AbsoluteUri
    $html = Join-Path $tmp "page.html"
    [IO.File]::WriteAllText($html, "<html><body style='margin:0;background:$background'><img src='$uri' style='width:${w}px;height:${h}px;display:block'></body></html>")
    $color = if ($background -eq "transparent") { "00000000" } else { "FFFFFFFF" }
    $edgeArgs = "--headless --disable-gpu --hide-scrollbars --user-data-dir=`"$tmp\\edge`" --default-background-color=$color --window-size=$w,$h `"--screenshot=$png`" `"$(([Uri]$html).AbsoluteUri)`""
    Start-Process -FilePath $edge -ArgumentList $edgeArgs -Wait -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds(20)
    while (-not (Test-Path $png) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    if (-not (Test-Path $png)) { throw "rendu impossible : $png" }
}

function Resize([string]$src, [int]$size, [string]$dst) {
    $img = [Drawing.Image]::FromFile($src)
    $bmp = New-Object Drawing.Bitmap $size, $size, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.DrawImage($img, 0, 0, $size, $size)
    $g.Dispose(); $img.Dispose()
    $bmp.Save($dst, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
}

# 1. Icône : rendu en 512 px puis réductions nettes
$big = Join-Path $tmp "icon-512.png"
Render "forgelien-icon.svg" 512 512 $big
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngDir = Join-Path $here "png"
New-Item -ItemType Directory -Force $pngDir | Out-Null
foreach ($s in $sizes) { Resize $big $s (Join-Path $pngDir "forgelien-$s.png") }

# 2. forgelien.ico : une image PNG par taille (format accepté par Windows Vista et suivants)
$ico = Join-Path $here "forgelien.ico"
$entries = foreach ($s in $sizes) { ,[IO.File]::ReadAllBytes((Join-Path $pngDir "forgelien-$s.png")) }
$ms = New-Object IO.MemoryStream
$bw = New-Object IO.BinaryWriter $ms
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $entries[$i].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($e in $entries) { $bw.Write($e) }
$bw.Flush(); [IO.File]::WriteAllBytes($ico, $ms.ToArray()); $bw.Dispose()

# 3. Logo horizontal (fond transparent et fond blanc)
Render "forgelien-logo.svg" 830 256 (Join-Path $pngDir "forgelien-logo.png")
Render "forgelien-logo.svg" 830 256 (Join-Path $tmp "logo-white.png") "#ffffff"

# 4. Images de l'assistant Inno Setup (BMP 24 bits) : bandeau gauche 164 x 314 (x2 : 328 x 628) et petite image 55 x 58 (x2 : 110 x 116)
function Wizard([int]$w, [int]$h, [int]$icon, [string]$dst, [bool]$withText) {
    $bmp = New-Object Drawing.Bitmap $w, $h, ([Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    if ($withText) {
        $brush = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.Rectangle 0, 0, $w, $h), ([Drawing.Color]::FromArgb(0x34, 0x3A, 0x44)), ([Drawing.Color]::FromArgb(0x1C, 0x1F, 0x25)), 90
        $g.FillRectangle($brush, 0, 0, $w, $h)
    } else { $g.Clear([Drawing.Color]::White) }
    $img = [Drawing.Image]::FromFile($big)
    $x = [int](($w - $icon) / 2); $y = if ($withText) { [int]($h * 0.22) } else { [int](($h - $icon) / 2) }
    $g.DrawImage($img, $x, $y, $icon, $icon); $img.Dispose()
    if ($withText) {
        $font = New-Object Drawing.Font "Segoe UI Semibold", ([float]($w * 0.135)), ([Drawing.FontStyle]::Regular), ([Drawing.GraphicsUnit]::Pixel)
        $small = New-Object Drawing.Font "Segoe UI", ([float]($w * 0.065)), ([Drawing.FontStyle]::Regular), ([Drawing.GraphicsUnit]::Pixel)
        $fmt = New-Object Drawing.StringFormat; $fmt.Alignment = [Drawing.StringAlignment]::Center
        $ty = $y + $icon + [int]($h * 0.05)
        $g.DrawString("Forgelien", $font, [Drawing.Brushes]::White, (New-Object Drawing.RectangleF 0, $ty, $w, ($w * 0.2)), $fmt)
        $g.DrawString("pour Sage 100", $small, (New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0xFF, 0xB5, 0x47))), (New-Object Drawing.RectangleF 0, ($ty + $w * 0.19), $w, ($w * 0.12)), $fmt)
    }
    $g.Dispose(); $bmp.Save($dst, [Drawing.Imaging.ImageFormat]::Bmp); $bmp.Dispose()
}
Wizard 328 628 200 (Join-Path $here "wizard-large.bmp") $true
Wizard 110 116 96 (Join-Path $here "wizard-small.bmp") $false

Remove-Item $tmp -Recurse -Force
"Images de la marque générées dans $here"
