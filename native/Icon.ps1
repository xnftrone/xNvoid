# Generate multi-resolution xNvoid dark-obsidian + neon-indigo stealth vector icon
Add-Type -AssemblyName PresentationCore,WindowsBase
$outDir = Split-Path -Parent "$PSScriptRoot\..\build\xNvoid.ico"
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }

$stream = [IO.File]::Create("$PSScriptRoot\..\build\xNvoid.ico")
$writer = [IO.BinaryWriter]::new($stream)
try {
    $sizes = 16, 24, 32, 48, 64, 128, 256
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Length)
    $offset = 6 + 16 * $sizes.Length
    $blocks = @()
    foreach ($size in $sizes) {
        $v = New-Object Windows.Media.DrawingVisual
        $ctx = $v.RenderOpen()
        $ctx.PushTransform([Windows.Media.ScaleTransform]::new($size / 64.0, $size / 64.0))

        # Obsidian gradient rounded squircle background
        $bgGrad = [Windows.Media.LinearGradientBrush]::new(
            [Windows.Media.Color]::FromRgb(17, 23, 38),
            [Windows.Media.Color]::FromRgb(10, 13, 22),
            45.0)
        $borderGrad = [Windows.Media.LinearGradientBrush]::new(
            [Windows.Media.Color]::FromRgb(129, 140, 248),
            [Windows.Media.Color]::FromRgb(16, 185, 129),
            45.0)
        $borderPen = [Windows.Media.Pen]::new($borderGrad, 2.6)
        $ctx.DrawRoundedRectangle($bgGrad, $borderPen, [Windows.Rect]::new(2, 2, 60, 60), 15, 15)

        # Stylized 'V' / Stealth Eye-Slash eclipse emblem
        $accentGrad = [Windows.Media.LinearGradientBrush]::new(
            [Windows.Media.Color]::FromRgb(129, 140, 248),
            [Windows.Media.Color]::FromRgb(99, 102, 241),
            90.0)
        $emeraldBrush = [Windows.Media.SolidColorBrush]::new([Windows.Media.Color]::FromRgb(16, 185, 129))

        $vGeom = [Windows.Media.Geometry]::Parse('M15,17 L24,17 L32,37 L40,17 L49,17 L36,48 L28,48 Z')
        $ctx.DrawGeometry($accentGrad, $null, $vGeom)

        # Stealth diagonal slash laser line
        $slashPen = [Windows.Media.Pen]::new($emeraldBrush, 3.8)
        $slashPen.StartLineCap = [Windows.Media.PenLineCap]::Round
        $slashPen.EndLineCap = [Windows.Media.PenLineCap]::Round
        $ctx.DrawLine($slashPen, [Windows.Point]::new(14, 47), [Windows.Point]::new(50, 15))

        $ctx.Pop()
        $ctx.Close()

        $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
        $bitmap.Render($v)
        $png = New-Object Windows.Media.Imaging.PngBitmapEncoder
        $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
        $data = New-Object IO.MemoryStream
        $png.Save($data)

        $writer.Write([byte]($size % 256))
        $writer.Write([byte]($size % 256))
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$data.Length)
        $writer.Write([uint32]$offset)
        $offset += $data.Length
        $blocks += ,$data.ToArray()
        $data.Dispose()
    }
    foreach ($block in $blocks) { $writer.Write([byte[]]$block) }
} finally {
    $writer.Dispose()
}
