#Requires -Version 7.0
<#
.SYNOPSIS
    Regenerates PredatorHelper.ico and the README's icon PNG from Infrastructure/AppIconRenderer.cs.

.DESCRIPTION
    The icon is drawn in code, so every size is sharp, and the app draws the tray icon (FanGlyph.cs, in
    the active mode's color) at runtime from the same file. Run this after changing AppIconRenderer.cs:

        pwsh PredatorHelper/src/PredatorHelper.App/Assets/make-icon.ps1

    It writes:
      - Assets/PredatorHelper.ico: 16, 20, 24, 32, 40, 48 and 64 px as 32-bit BMP frames and 256 px as
        PNG, the usual layout for Windows app icons. The App project uses it as <ApplicationIcon>.
      - docs/images/app-icon.png: the 256 px frame, shown in the README.

    The test AppIcon_IcoMatchesRenderer fails when the .ico no longer matches the renderer.
    Windows only (it uses WPF's PNG encoder).
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$icoPath = Join-Path $PSScriptRoot 'PredatorHelper.ico'
$pngPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\..\docs\images\app-icon.png'))

Add-Type -AssemblyName PresentationCore
Add-Type -Path (Join-Path $PSScriptRoot '..\Infrastructure\AppIconRenderer.cs'), (Join-Path $PSScriptRoot '..\Infrastructure\FanGlyph.cs')
$renderer = [PredatorHelper.App.Infrastructure.AppIconRenderer]

# 0xAARRGGBB in little-endian memory is B, G, R, A: the byte order of both BMP and Bgra32.
function Get-BgraBytes([uint32[]]$Pixels) {
    $bytes = [byte[]]::new($Pixels.Length * 4)
    [Buffer]::BlockCopy($Pixels, 0, $bytes, 0, $bytes.Length)
    return , $bytes
}

function Get-PngBytes([uint32[]]$Pixels, [int]$Size) {
    $bitmap = [System.Windows.Media.Imaging.BitmapSource]::Create(
        $Size, $Size, 96, 96, [System.Windows.Media.PixelFormats]::Bgra32, $null, (Get-BgraBytes $Pixels), $Size * 4)
    $encoder = [System.Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    $encoder.Save($stream)
    return , $stream.ToArray()
}

# An icon BMP frame: BITMAPINFOHEADER (height doubled for the mask), the BGRA rows bottom-up, then a
# 1-bpp AND mask (1 = transparent) for programs that ignore the alpha channel.
function Get-BmpFrameBytes([uint32[]]$Pixels, [int]$Size) {
    $rowBytes = $Size * 4
    $maskStride = [int][Math]::Floor(($Size + 31) / 32) * 4
    $colorBytes = Get-BgraBytes $Pixels
    $frame = [byte[]]::new(40 + ($rowBytes * $Size) + ($maskStride * $Size))
    $header = [IO.BinaryWriter]::new([IO.MemoryStream]::new($frame))
    $header.Write([uint32]40)
    $header.Write([int32]$Size)
    $header.Write([int32]($Size * 2))
    $header.Write([uint16]1)
    $header.Write([uint16]32)
    $header.Write([uint32]0)
    $header.Write([uint32]($frame.Length - 40))
    $header.Dispose()

    $maskOffset = 40 + ($rowBytes * $Size)
    for ($y = 0; $y -lt $Size; $y++) {
        $row = $Size - 1 - $y
        [Buffer]::BlockCopy($colorBytes, $y * $rowBytes, $frame, 40 + ($row * $rowBytes), $rowBytes)
        for ($x = 0; $x -lt $Size; $x++) {
            if (($Pixels[($y * $Size) + $x] -shr 24) -eq 0) {
                $frame[$maskOffset + ($row * $maskStride) + [int][Math]::Floor($x / 8)] = $frame[$maskOffset + ($row * $maskStride) + [int][Math]::Floor($x / 8)] -bor (0x80 -shr ($x % 8))
            }
        }
    }

    return , $frame
}

$frames = foreach ($size in $renderer::IcoSizes) {
    $pixels = $renderer::RenderAppIcon($size)
    $data = if ($size -ge 256) { Get-PngBytes $pixels $size } else { Get-BmpFrameBytes $pixels $size }
    [pscustomobject]@{ Size = $size; Data = $data; Pixels = $pixels }
}

$ico = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($ico)
$writer.Write([uint16]0)              # reserved
$writer.Write([uint16]1)              # type: icon
$writer.Write([uint16]$frames.Count)
$offset = 6 + (16 * $frames.Count)
foreach ($frame in $frames) {
    $dimension = if ($frame.Size -ge 256) { 0 } else { $frame.Size }
    $writer.Write([byte]$dimension)   # width (0 means 256)
    $writer.Write([byte]$dimension)   # height
    $writer.Write([byte]0)            # palette size
    $writer.Write([byte]0)            # reserved
    $writer.Write([uint16]1)          # planes
    $writer.Write([uint16]32)         # bits per pixel
    $writer.Write([uint32]$frame.Data.Length)
    $writer.Write([uint32]$offset)
    $offset += $frame.Data.Length
}
foreach ($frame in $frames) {
    $writer.Write([byte[]]$frame.Data)
}
$writer.Flush()
[IO.File]::WriteAllBytes($icoPath, $ico.ToArray())

$largest = $frames | Sort-Object Size | Select-Object -Last 1
[IO.File]::WriteAllBytes($pngPath, (Get-PngBytes $largest.Pixels $largest.Size))

Write-Host "Wrote $icoPath ($((Get-Item $icoPath).Length) bytes, $($frames.Count) sizes: $($frames.Size -join ', '))"
Write-Host "Wrote $pngPath"
