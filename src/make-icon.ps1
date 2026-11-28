# Renders the PC Monitor icon at every Windows size and packs them into a proper multi-size .ico
param([string]$Out = (Split-Path $PSScriptRoot))
Add-Type -AssemblyName System.Drawing

function New-IconBitmap([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.CompositingQuality = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = if ($s -le 20) { 0 } else { [math]::Round($s * 0.04) }
    $w = $s - 2 * $pad
    $r = [single]($w * 0.26)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($pad, $pad, $d, $d, 180, 90)
    $path.AddArc($pad + $w - $d, $pad, $d, $d, 270, 90)
    $path.AddArc($pad + $w - $d, $pad + $w - $d, $d, $d, 0, 90)
    $path.AddArc($pad, $pad + $w - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    # Blue -> violet diagonal gradient
    $rect = New-Object System.Drawing.RectangleF $pad, $pad, $w, $w
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 59, 130, 246)), ([System.Drawing.Color]::FromArgb(255, 139, 92, 246)), ([single]45)
    $g.FillPath($grad, $path)

    # Soft glossy highlight on the top half
    if ($s -ge 32) {
        $g.SetClip($path)
        $hi = New-Object System.Drawing.RectangleF $pad, $pad, $w, ($w * 0.55)
        $hb = New-Object System.Drawing.Drawing2D.LinearGradientBrush $hi, ([System.Drawing.Color]::FromArgb(60, 255, 255, 255)), ([System.Drawing.Color]::FromArgb(0, 255, 255, 255)), ([single]90)
        $g.FillRectangle($hb, $hi)
        $g.ResetClip()
    }

    # White pulse line
    $pw = [single]$(if ($s -le 32) { [math]::Max(1.7, $s * 0.095) } else { $s * 0.068 })
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), $pw
    $pen.LineJoin = 'Round'; $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $rel = @(@(0.20, 0.54), @(0.37, 0.54), @(0.46, 0.30), @(0.57, 0.74), @(0.66, 0.46), @(0.80, 0.46))
    $pts = $rel | ForEach-Object { New-Object System.Drawing.PointF ([single]($pad + $_[0] * $w)), ([single]($pad + $_[1] * $w)) }
    $g.DrawLines($pen, [System.Drawing.PointF[]]$pts)
    $g.Dispose()
    return $bmp
}

function Get-Png($bmp) { $ms = New-Object IO.MemoryStream; $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $ms.ToArray() }

$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$images = foreach ($s in $sizes) { $b = New-IconBitmap $s; , (Get-Png $b); $b.Dispose() }

# ICO container with PNG-compressed entries
$ms = New-Object IO.MemoryStream; $bw = New-Object IO.BinaryWriter $ms
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $images[$i].Length
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$len); $bw.Write([uint32]$offset); $offset += $len
}
foreach ($img in $images) { $bw.Write([byte[]]$img) }
$bw.Flush(); [IO.File]::WriteAllBytes((Join-Path $Out 'PCMonitor.ico'), $ms.ToArray())

$b = New-IconBitmap 32; $b.Save((Join-Path $PSScriptRoot 'tray.png'), [System.Drawing.Imaging.ImageFormat]::Png); $b.Dispose()
$b = New-IconBitmap 64; $b.Save((Join-Path $PSScriptRoot 'favicon.png'), [System.Drawing.Imaging.ImageFormat]::Png); $b.Dispose()
$b = New-IconBitmap 256; $b.Save((Join-Path $Out 'icon-256.png'), [System.Drawing.Imaging.ImageFormat]::Png); $b.Dispose()
"Icon written"
