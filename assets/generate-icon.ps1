# Generates multi-resolution Windows ICO (assets\MicroBeat.ico) and preview PNG (assets\logo.png)
$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.Drawing

function New-RoundedRectPath {
    param([float]$x, [float]$y, [float]$w, [float]$h, [float]$r)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Max(1.0, [Math]::Min($r * 2.0, [Math]::Min($w, $h)))
    $path.AddArc($x, $y, $d, $d, 180.0, 90.0)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270.0, 90.0)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0.0, 90.0)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90.0, 90.0)
    $path.CloseFigure()
    return $path
}

function Render-MicroBeatBitmap {
    param([int]$size)

    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.Clear([System.Drawing.Color]::Transparent)

        $s = [float]$size
        $pad = $s * 0.05
        $box = $s - 2.0 * $pad
        $rad = $box * 0.26
        $bgRect = New-Object System.Drawing.RectangleF($pad, $pad, $box, $box)

        # Vibrant indigo -> violet -> cyan squircle background
        $bgPath = New-RoundedRectPath $pad $pad $box $box $rad
        try {
            $lg = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                $bgRect,
                [System.Drawing.Color]::FromArgb(255, 79, 70, 229),
                [System.Drawing.Color]::FromArgb(255, 6, 182, 212),
                42.0)
            try {
                $blend = New-Object System.Drawing.Drawing2D.ColorBlend(3)
                $blend.Colors = [System.Drawing.Color[]]@(
                    [System.Drawing.Color]::FromArgb(255, 79, 70, 229),
                    [System.Drawing.Color]::FromArgb(255, 139, 92, 246),
                    [System.Drawing.Color]::FromArgb(255, 6, 182, 212)
                )
                $blend.Positions = [float[]]@(0.0, 0.52, 1.0)
                $lg.InterpolationColors = $blend
                $g.FillPath($lg, $bgPath)
            } finally { $lg.Dispose() }

            # Subtle top gloss sheen
            $sheenRect = New-Object System.Drawing.RectangleF($pad, $pad, $box, $box * 0.52)
            $sheen = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                $sheenRect,
                [System.Drawing.Color]::FromArgb(56, 255, 255, 255),
                [System.Drawing.Color]::FromArgb(0, 255, 255, 255),
                90.0)
            try {
                $g.SetClip($bgPath)
                $g.FillRectangle($sheen, $sheenRect)
                $g.ResetClip()
            } finally { $sheen.Dispose() }

            # Crisp translucent inner rim
            if ($size -ge 24) {
                $rimW = [Math]::Max(1.0, $s * 0.018)
                $rimPath = New-RoundedRectPath ($pad + $rimW * 0.5) ($pad + $rimW * 0.5) ($box - $rimW) ($box - $rimW) ($rad - $rimW * 0.5)
                $rimPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(65, 255, 255, 255), [float]$rimW)
                try { $g.DrawPath($rimPen, $rimPath) } finally { $rimPen.Dispose(); $rimPath.Dispose() }
            }
        } finally { $bgPath.Dispose() }

        # Helper to draw the beat bars + play triangle motif (for shadow + main white fill)
        $drawGlyph = {
            param([float]$ox, [float]$oy, [System.Drawing.Color]$col)
            $br = New-Object System.Drawing.SolidBrush($col)
            try {
                # Beat bar 1 (short, left)
                $b1w = [Math]::Max(1.6, $s * 0.082)
                $b1h = $s * 0.24
                $b1x = $s * 0.215 + $ox
                $b1y = ($s - $b1h) * 0.5 + $oy
                $p1 = New-RoundedRectPath $b1x $b1y $b1w $b1h ($b1w * 0.5)
                try { $g.FillPath($br, $p1) } finally { $p1.Dispose() }

                # Beat bar 2 (tall, middle-left)
                $b2w = $b1w
                $b2h = $s * 0.44
                $b2x = $s * 0.345 + $ox
                $b2y = ($s - $b2h) * 0.5 + $oy
                $p2 = New-RoundedRectPath $b2x $b2y $b2w $b2h ($b2w * 0.5)
                try { $g.FillPath($br, $p2) } finally { $p2.Dispose() }

                # Play triangle (right) with smooth rounded corners
                $tri = [System.Drawing.PointF[]]@(
                    (New-Object System.Drawing.PointF(([float]($s * 0.505 + $ox)), ([float]($s * 0.305 + $oy)))),
                    (New-Object System.Drawing.PointF(([float]($s * 0.775 + $ox)), ([float]($s * 0.500 + $oy)))),
                    (New-Object System.Drawing.PointF(([float]($s * 0.505 + $ox)), ([float]($s * 0.695 + $oy))))
                )
                $g.FillPolygon($br, $tri)
                $roundW = [Math]::Max(1.2, $s * 0.055)
                $pen = New-Object System.Drawing.Pen($col, [float]$roundW)
                $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
                try { $g.DrawPolygon($pen, $tri) } finally { $pen.Dispose() }
            } finally { $br.Dispose() }
        }

        # Soft drop shadow behind glyph
        if ($size -ge 24) {
            & $drawGlyph 0.0 ([float]($s * 0.025)) ([System.Drawing.Color]::FromArgb(55, 15, 10, 40))
        }

        # Crisp white foreground glyph
        & $drawGlyph 0.0 0.0 ([System.Drawing.Color]::White)
    } finally {
        $g.Dispose()
    }
    return $bmp
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngList = New-Object System.Collections.Generic.List[byte[]]

$outDir = $PSScriptRoot
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

foreach ($sz in $sizes) {
    $bmp = Render-MicroBeatBitmap -size $sz
    try {
        $ms = New-Object System.IO.MemoryStream
        try {
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            $bytes = $ms.ToArray()
            $pngList.Add($bytes)
            if ($sz -eq 256) {
                [System.IO.File]::WriteAllBytes((Join-Path $outDir "logo.png"), $bytes)
            }
        } finally { $ms.Dispose() }
    } finally { $bmp.Dispose() }
}

$icoPath = Join-Path $outDir "MicroBeat.ico"
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
try {
    # ICONDIR header
    $bw.Write([uint16]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]$sizes.Count)

    # ICONDIRENTRY table
    $offset = [uint32](6 + 16 * $sizes.Count)
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $sz = $sizes[$i]
        $data = $pngList[$i]
        $dim = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
        $bw.Write($dim)              # Width
        $bw.Write($dim)              # Height
        $bw.Write([byte]0)           # ColorCount
        $bw.Write([byte]0)           # Reserved
        $bw.Write([uint16]1)         # Planes
        $bw.Write([uint16]32)        # BitCount
        $bw.Write([uint32]$data.Length)
        $bw.Write([uint32]$offset)
        $offset += [uint32]$data.Length
    }

    # Image payloads
    foreach ($data in $pngList) {
        $bw.Write($data)
    }
} finally {
    $bw.Dispose()
    $fs.Dispose()
}

Write-Host "Generated $icoPath and $(Join-Path $outDir 'logo.png')" -ForegroundColor Green
