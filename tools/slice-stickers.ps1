# USER_ATTENTION: slice the sticker sheet (V:\QwenShoggothAssets) into separate
# PNGs in wwwroot/assets/stickers - the default marker image pack for presets.
#
# Sheet 1: 6x4 grid of 256px cells; each cell has a text label under the
# character (height varies with the character). Per cell we find contiguous
# opaque bands and drop: the bottom band when it is label-sized (8..32 px),
# the top band when it is a thin bleed from the cell above (<=10 px). Then
# auto-trim by alpha so the sticker sits tight.
#
# Usage: powershell -File tools\slice-stickers.ps1
# (source: V:\QwenShoggothAssets\Shoggoth_stikers1.png)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$repo = Split-Path -Parent $PSScriptRoot
$src = 'V:\QwenShoggothAssets\Shoggoth_stikers1.png'
$out = Join-Path $repo 'src\Shoggoth.Host\wwwroot\assets\stickers'
New-Item -ItemType Directory -Force -Path $out | Out-Null

# Cell order: row by row, left to right (as on the sheet).
$labels = @(
    'idle', 'attention', 'question', 'success', 'error', 'thinking',
    'busy', 'sleeping', 'confused', 'happy', 'concerned', 'exhausted',
    'working', 'report-ready', 'waiting', 'critical', 'info', 'warning',
    'idea', 'done', 'asking', 'please', 'tired', 'stressed'
)

$cell = 256
$pad = 2

$img = [System.Drawing.Image]::FromFile($src)

for ($i = 0; $i -lt $labels.Count; $i++) {
    $col = $i % 6
    $row = [math]::Floor($i / 6)
    $x0 = [int]($col * $cell)
    $y0 = [int]($row * $cell)
    $rect = New-Object System.Drawing.Rectangle -ArgumentList $x0, $y0, $cell, $cell
    $bmp = $img.Clone($rect, $img.PixelFormat)

    $w = $bmp.Width
    $h = $bmp.Height
    $rectAll = New-Object System.Drawing.Rectangle -ArgumentList 0, 0, $w, $h
    $data = $bmp.LockBits($rectAll, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $bytes = New-Object byte[] ($data.Stride * $h)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $bytes, 0, $bytes.Length)
    $bmp.UnlockBits($data)

    # Opaque rows profile.
    $opaque = New-Object int[] $h
    for ($y = 0; $y -lt $h; $y++) {
        $count = 0
        $off = $y * $data.Stride
        for ($x = 0; $x -lt $w; $x++) {
            if ($bytes[$off + $x * 4 + 3] -gt 8) { $count++ }
        }
        $opaque[$y] = $count
    }

    # Bottom label band: walk up from the last opaque row; if it is a
    # label-sized detached band, cut it off.
    $top = 0
    $bottom = $h - 1
    $lastOpaque = -1
    for ($y = $h - 1; $y -ge 0; $y--) {
        if ($opaque[$y] -gt 0) { $lastOpaque = $y; break }
    }
    if ($lastOpaque -ge 0) {
        $labelTop = $lastOpaque
        while ($labelTop -gt 0 -and $opaque[$labelTop - 1] -gt 0) { $labelTop-- }
        $labelHeight = $lastOpaque - $labelTop + 1
        $gapAbove = ($labelTop -gt 0) -and ($opaque[$labelTop - 1] -eq 0)
        if ($gapAbove -and $labelHeight -ge 8 -and $labelHeight -le 32) { $bottom = $labelTop - 1 }
    }

    # Top bleed band from the cell above: thin detached band, cut it off.
    $firstOpaque = -1
    for ($y = 0; $y -lt $h; $y++) {
        if ($opaque[$y] -gt 0) { $firstOpaque = $y; break }
    }
    if ($firstOpaque -ge 0) {
        $bleedBottom = $firstOpaque
        while (($bleedBottom + 1) -lt $h -and $opaque[$bleedBottom + 1] -gt 0) { $bleedBottom++ }
        $bleedHeight = $bleedBottom - $firstOpaque + 1
        $gapBelow = (($bleedBottom + 1) -lt $h) -and ($opaque[$bleedBottom + 1] -eq 0)
        if ($gapBelow -and $bleedHeight -le 10) { $top = $bleedBottom + 1 }
    }

    # Bounding box of opaque pixels inside [top..bottom], with margin.
    $minX = $w; $minY = $h; $maxX = -1; $maxY = -1
    for ($y = $top; $y -le $bottom; $y++) {
        if ($opaque[$y] -eq 0) { continue }
        $off = $y * $data.Stride
        for ($x = 0; $x -lt $w; $x++) {
            if ($bytes[$off + $x * 4 + 3] -gt 8) {
                if ($x -lt $minX) { $minX = $x }
                if ($x -gt $maxX) { $maxX = $x }
                if ($y -lt $minY) { $minY = $y }
                if ($y -gt $maxY) { $maxY = $y }
            }
        }
    }

    if ($maxX -ge 0) {
        $minX = [math]::Max(0, $minX - $pad)
        $minY = [math]::Max($top, $minY - $pad)
        $maxX = [math]::Min($w - 1, $maxX + $pad)
        $maxY = [math]::Min($bottom, $maxY + $pad)
        $trim = New-Object System.Drawing.Rectangle -ArgumentList $minX, $minY, ($maxX - $minX + 1), ($maxY - $minY + 1)
        $trimmed = $bmp.Clone($trim, $bmp.PixelFormat)
        $bmp.Dispose()
        $bmp = $trimmed
    }

    $bmp.Save((Join-Path $out ($labels[$i] + '.png')), [System.Drawing.Imaging.ImageFormat]::Png)
    $size = '{0}x{1}' -f $bmp.Width, $bmp.Height
    $bmp.Dispose()
    Write-Host ('{0,-14} {1}' -f $labels[$i], $size)
}

$img.Dispose()
Write-Host ('Done: ' + $out)