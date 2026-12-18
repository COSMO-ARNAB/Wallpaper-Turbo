# Run on Windows in an STA PowerShell process. Render every size directly from the WPF geometry.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$dir = Join-Path $PSScriptRoot '..\src\WallpaperTurbo.UI\Assets\Branding'
$resources = [Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText((Join-Path $dir 'BrandMark.xaml')))
$mark = $resources['WallpaperTurboMark']
function Export-MarkFrame([int]$size) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $context = $visual.RenderOpen()
    $context.DrawImage($mark, [Windows.Rect]::new(0, 0, $size, $size))
    $context.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    try {
        $encoder.Save($stream)
        return ,$stream.ToArray()
    } finally { $stream.Dispose() }
}

$sizes = 16,20,24,28,30,32,36,40,42,44,48,56,60,64,72,80,96,128,256
$frames = @{}
$output = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($output)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    foreach ($size in $sizes) {
        $frames[$size] = Export-MarkFrame $size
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
    [IO.File]::WriteAllBytes((Join-Path $dir 'wallpaper-turbo.ico'), $output.ToArray())
    [IO.File]::WriteAllBytes((Join-Path $dir 'wallpaper-turbo.png'), (Export-MarkFrame 1254))
} finally { $writer.Dispose() }
