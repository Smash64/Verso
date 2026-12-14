param()

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase, PresentationCore, PresentationFramework
$sizes = @(16, 20, 24, 30, 32, 40, 48, 64, 128, 256)
$frames = @{}

foreach ($size in $sizes) {
    $badge = [Windows.Controls.Border]::new()
    $badge.Width = 30
    $badge.Height = 30
    $badge.CornerRadius = [Windows.CornerRadius]::new(8)
    $badge.Background = [Windows.Media.SolidColorBrush]::new([Windows.Media.ColorConverter]::ConvertFromString('#6848A0'))
    $letter = [Windows.Controls.TextBlock]::new()
    $letter.Text = 'V'
    $letter.FontFamily = [Windows.Media.FontFamily]::new('Georgia')
    $letter.FontSize = 20
    $letter.Foreground = [Windows.Media.Brushes]::White
    $letter.HorizontalAlignment = 'Center'
    $letter.VerticalAlignment = 'Center'
    $badge.Child = $letter
    $badge.LayoutTransform = [Windows.Media.ScaleTransform]::new($size / 30.0, $size / 30.0)
    $badge.Measure([Windows.Size]::new($size, $size))
    $badge.Arrange([Windows.Rect]::new(0, 0, $size, $size))
    $image = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $image.Render($badge)
    $encoded = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoded.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($image))
    $buffer = [IO.MemoryStream]::new()
    try {
        $encoded.Save($buffer)
        $frames[$size] = $buffer.ToArray()
    } finally { $buffer.Dispose() }
}

[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'Verso.png'), $frames[128])
$writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $PSScriptRoot 'Verso.ico')))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    foreach ($size in $sizes) {
        $writer.Write([byte]($size % 256))
        $writer.Write([byte]($size % 256))
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frames[$size].Length)
        $writer.Write([uint32]$offset)
        $offset += $frames[$size].Length
    }
    foreach ($size in $sizes) { $writer.Write([byte[]]$frames[$size]) }
} finally { $writer.Dispose() }
