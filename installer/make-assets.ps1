<#
.SYNOPSIS
Generates crisp HiDPI PNG wizard artwork for the AE Theme Studio Inno Setup installer.
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName PresentationCore

function Load-IconBitmap([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $decoder = New-Object System.Windows.Media.Imaging.IconBitmapDecoder(
            $stream,
            [System.Windows.Media.Imaging.BitmapCreateOptions]::PreservePixelFormat,
            [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad
        )
        $best = $decoder.Frames | Sort-Object PixelWidth -Descending | Select-Object -First 1
        $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
        $encoder.Frames.Add($best)
        $ms = New-Object System.IO.MemoryStream
        $encoder.Save($ms)
        $ms.Position = 0
        $img = [System.Drawing.Image]::FromStream($ms)
        $bmp = New-Object System.Drawing.Bitmap($img)
        $img.Dispose()
        $ms.Dispose()
        return $bmp
    } finally {
        $stream.Dispose()
    }
}

$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $PSScriptRoot 'assets'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$wallPath = Join-Path $root 'art\presets\snow-miku\wall.jpg'
$icoPath  = Join-Path $root 'src\AeThemeStudio\app.ico'

# 1. Sidebar image: 328x628 (200% of Inno Setup's 164x314 logical size for crisp HiDPI rendering)
$sideW = 328
$sideH = 628
$sideBmp = New-Object System.Drawing.Bitmap($sideW, $sideH, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($sideBmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
$g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit

try {
    $bgColor = [System.Drawing.Color]::FromArgb(255, 22, 23, 28) # #16171C (app Bg token)
    $g.Clear($bgColor)

    if (Test-Path $wallPath) {
        $wall = [System.Drawing.Image]::FromFile($wallPath)
        try {
            # Cover-crop the right-center moonlit area cleanly into 328x628
            $scale = [Math]::Max($sideW / [double]$wall.Width, $sideH / [double]$wall.Height)
            $drawW = [int][Math]::Ceiling($wall.Width * $scale)
            $drawH = [int][Math]::Ceiling($wall.Height * $scale)
            $offsetX = [int](($sideW - $drawW) * 0.58)
            $offsetY = [int](($sideH - $drawH) * 0.5)
            $g.DrawImage($wall, $offsetX, $offsetY, $drawW, $drawH)
        } finally {
            $wall.Dispose()
        }
    }

    # Subtle vertical dark scrim so the icon and title always read crisply
    $scrimRect = New-Object System.Drawing.Rectangle(0, 0, $sideW, $sideH)
    $scrimBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.Point(0, 0)),
        (New-Object System.Drawing.Point(0, $sideH)),
        [System.Drawing.Color]::FromArgb(155, 22, 23, 28),
        [System.Drawing.Color]::FromArgb(245, 22, 23, 28)
    )
    $scrimBrush.WrapMode = [System.Drawing.Drawing2D.WrapMode]::TileFlipXY
    $g.FillRectangle($scrimBrush, $scrimRect)
    $scrimBrush.Dispose()

    # Soft fade into #16171C along the right edge so the sidebar meets the dark wizard page cleanly
    $edgeRect = New-Object System.Drawing.Rectangle(($sideW - 56), 0, 56, $sideH)
    $edgeBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.Point(($sideW - 56), 0)),
        (New-Object System.Drawing.Point($sideW, 0)),
        [System.Drawing.Color]::FromArgb(0, 22, 23, 28),
        [System.Drawing.Color]::FromArgb(255, 22, 23, 28)
    )
    $edgeBrush.WrapMode = [System.Drawing.Drawing2D.WrapMode]::TileFlipXY
    $g.FillRectangle($edgeBrush, $edgeRect)
    $edgeBrush.Dispose()

    # Draw app icon centered in upper third
    if (Test-Path $icoPath) {
        $icoBmp = Load-IconBitmap $icoPath
        try {
            $iconSize = 112
            $iconX = [int](($sideW - $iconSize) / 2)
            $iconY = 172
            $g.DrawImage($icoBmp, $iconX, $iconY, $iconSize, $iconSize)
        } finally {
            $icoBmp.Dispose()
        }
    }

    # Clean title + subtitle underneath
    $titleFont = New-Object System.Drawing.Font('Segoe UI', 16, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Point)
    $subFont   = New-Object System.Drawing.Font('Segoe UI', 10, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Point)
    $titleBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(250, 240, 242, 255))
    $subBrush   = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(225, 206, 198, 248))
    $sf = New-Object System.Drawing.StringFormat
    $sf.Alignment = [System.Drawing.StringAlignment]::Center
    try {
        $g.DrawString('AE Theme Studio', $titleFont, $titleBrush, (New-Object System.Drawing.RectangleF(16, 306, ($sideW - 32), 40)), $sf)
        $g.DrawString('Themes for After Effects', $subFont, $subBrush, (New-Object System.Drawing.RectangleF(16, 344, ($sideW - 32), 28)), $sf)
    } finally {
        $titleFont.Dispose()
        $subFont.Dispose()
        $titleBrush.Dispose()
        $subBrush.Dispose()
        $sf.Dispose()
    }

    $sideOut = Join-Path $outDir 'wizard-side.png'
    $sideBmp.Save($sideOut, [System.Drawing.Imaging.ImageFormat]::Png)
} finally {
    $g.Dispose()
    $sideBmp.Dispose()
}

# 2. Small header image: 110x110 (200% of 55x55) with transparent background
$smallSize = 110
$smallBmp = New-Object System.Drawing.Bitmap($smallSize, $smallSize, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$gs = [System.Drawing.Graphics]::FromImage($smallBmp)
$gs.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
$gs.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
try {
    $gs.Clear([System.Drawing.Color]::Transparent)
    if (Test-Path $icoPath) {
        $icoBmp = Load-IconBitmap $icoPath
        try {
            $pad = 11
            $gs.DrawImage($icoBmp, $pad, $pad, ($smallSize - $pad * 2), ($smallSize - $pad * 2))
        } finally {
            $icoBmp.Dispose()
        }
    }
    $smallOut = Join-Path $outDir 'wizard-small.png'
    $smallBmp.Save($smallOut, [System.Drawing.Imaging.ImageFormat]::Png)
} finally {
    $gs.Dispose()
    $smallBmp.Dispose()
}

Write-Host "Generated wizard assets in $outDir"
