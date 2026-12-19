# Draws the Computah icon (dark screen, glowing blue eyes) and packs it into computah.ico.
# Variants keep the face and change its eyes and add a corner badge: canvas (amber eyes, a pencil) -> canvas.ico,
# browser (green eyes, a globe) -> browser.ico. Original artwork drawn with GDI+; re-run after tweaking to regenerate:
#   tools\make-icon.ps1; tools\make-icon.ps1 -Variant canvas; tools\make-icon.ps1 -Variant browser
param([ValidateSet('computah', 'canvas', 'browser')][string]$Variant = 'computah', [string]$Out = "", [string]$PreviewDir = "")
if (-not $Out) { $Out = "$PSScriptRoot\..\$Variant.ico" }
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Min($r * 2, [Math]::Min($w, $h))
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw-Face([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.Clear([System.Drawing.Color]::Transparent)

    $m = [single]($s * 0.03)            # side margin
    $w = [single]($s - 2 * $m)
    # landscape screen: clearly wider than tall. Snap to whole pixels so small sizes stay crisp and flat.
    $h = [single][Math]::Floor($w * 0.62)
    $top = [single][Math]::Floor(($s - $h) / 2)
    $body = New-RoundRect $m $top $w $h ([single]($s * 0.17))

    # dark screen with a soft top-to-bottom gradient
    $rect = New-Object System.Drawing.RectangleF $m, ($top - 1), $w, ($h + 2)
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 44, 50, 74)), ([System.Drawing.Color]::FromArgb(255, 16, 18, 30)), 90
    $g.FillPath($bg, $body)

    # subtle glass highlight on the upper half
    $g.SetClip($body)
    $hl = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.RectangleF $m, ($top - 1), $w, ($h * 0.5 + 1)), ([System.Drawing.Color]::FromArgb(40, 255, 255, 255)), ([System.Drawing.Color]::FromArgb(0, 255, 255, 255)), 90
    $g.FillRectangle($hl, $m, $top, $w, $h * 0.5)
    $g.ResetClip()

    if ($s -ge 24) {
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(90, 120, 140, 200)), ([single][Math]::Max(1, $s / 64))
        $g.DrawPath($pen, $body)
    }

    # the eyes' colour (and their glow) tells the windows apart
    $eye, $glow, $core = switch ($Variant) {
        'canvas'  { [System.Drawing.Color]::FromArgb(255, 255, 184, 77), [System.Drawing.Color]::FromArgb(150, 255, 150, 40), [System.Drawing.Color]::FromArgb(200, 255, 240, 214) }
        'browser' { [System.Drawing.Color]::FromArgb(255, 96, 232, 156), [System.Drawing.Color]::FromArgb(150, 50, 210, 120), [System.Drawing.Color]::FromArgb(200, 222, 255, 236) }
        default   { [System.Drawing.Color]::FromArgb(255, 92, 225, 255), [System.Drawing.Color]::FromArgb(150, 60, 190, 255), [System.Drawing.Color]::FromArgb(200, 225, 250, 255) }
    }
    $ew = [single]($s * 0.165); $eh = [single]($h * 0.42)
    $ey = [single]($top + ($h - $eh) / 2)          # vertically centred on the screen
    foreach ($cx in @([single]($s * 0.34), [single]($s * 0.66))) {
        # glow: radial falloff behind each eye
        if ($s -ge 24) {
            $gr = [single]($s * 0.20)
            $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
            $gp.AddEllipse($cx - $gr, $ey + $eh / 2 - $gr * 1.15, $gr * 2, $gr * 2.3)
            $pg = New-Object System.Drawing.Drawing2D.PathGradientBrush $gp
            $pg.CenterColor = $glow
            $pg.SurroundColors = @([System.Drawing.Color]::FromArgb(0, $glow.R, $glow.G, $glow.B))
            $g.FillPath($pg, $gp)
        }
        $ep = New-RoundRect ($cx - $ew / 2) $ey $ew $eh ($ew / 2)
        $g.FillPath((New-Object System.Drawing.SolidBrush $eye), $ep)   # flat: no lighter spot on the eyes
    }

    # the badge: a disc in the eyes' colour on the bottom-right corner, ringed in the screen's dark, with its sign
    if ($Variant -ne 'computah') {
        # (in the corner, clear of the right eye, inside the icon)
        $r = [single]($s * 0.165); $ring = [single]([Math]::Max(1, $s * 0.03))
        $cx = [single]($s - $r - $ring - $s * 0.01); $cy = $cx
        $dark = [System.Drawing.Color]::FromArgb(255, 18, 20, 32)
        $g.FillEllipse((New-Object System.Drawing.SolidBrush $dark), $cx - $r - $ring, $cy - $r - $ring, 2 * ($r + $ring), 2 * ($r + $ring))
        $g.FillEllipse((New-Object System.Drawing.SolidBrush $eye), $cx - $r, $cy - $r, 2 * $r, 2 * $r)
        if ($s -ge 24) {
            $pw = [single]([Math]::Max(1.2, $r * 0.16))
            $pen = New-Object System.Drawing.Pen $dark, $pw
            $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
            if ($Variant -eq 'browser') {
                # a globe: its outline, a meridian, the equator
                $gr = [single]($r * 0.62)
                $g.DrawEllipse($pen, $cx - $gr, $cy - $gr, 2 * $gr, 2 * $gr)
                $g.DrawEllipse($pen, $cx - $gr * 0.45, $cy - $gr, $gr * 0.9, 2 * $gr)
                $g.DrawLine($pen, $cx - $gr, $cy, $cx + $gr, $cy)
            } else {
                # a pencil, tip down-left
                $st = $g.Save()
                $g.TranslateTransform($cx, $cy); $g.RotateTransform(-45)
                $L = [single]($r * 1.35); $W = [single]($r * 0.42)
                $bodyP = New-RoundRect (-$L / 2 + $W * 0.55) (-$W / 2) ($L - $W * 0.55) $W ($W * 0.18)
                $g.FillPath((New-Object System.Drawing.SolidBrush $dark), $bodyP)
                $tip = New-Object System.Drawing.Drawing2D.GraphicsPath
                $tip.AddPolygon([System.Drawing.PointF[]]@(
                    (New-Object System.Drawing.PointF (-$L / 2 + $W * 0.55), (-$W / 2)),
                    (New-Object System.Drawing.PointF (-$L / 2), 0),
                    (New-Object System.Drawing.PointF (-$L / 2 + $W * 0.55), ($W / 2))))
                $g.FillPath((New-Object System.Drawing.SolidBrush $dark), $tip)
                # the band between the body and its eraser
                $g.FillRectangle((New-Object System.Drawing.SolidBrush $eye), [single]($L / 2 - $W * 0.75), [single](-$W / 2 - 1), [single]([Math]::Max(1, $W * 0.14)), [single]($W + 2))
                $g.Restore($st)
            }
        }
    }

    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = foreach ($sz in $sizes) {
    $b = Draw-Face $sz
    $ms = New-Object System.IO.MemoryStream
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($PreviewDir) { $b.Save((Join-Path $PreviewDir "icon-$sz.png")) }
    $b.Dispose()
    , $ms.ToArray()
}

# ICO container with PNG-compressed entries
$fs = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $pngs[$i].Length
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz }))); $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
[System.IO.File]::WriteAllBytes((Resolve-Path (Split-Path $Out)).Path + "\" + (Split-Path $Out -Leaf), $fs.ToArray())
Write-Host "Wrote $Out"
