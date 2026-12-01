# Renders src\Access\Assets\logo.svg into src\Access\Assets\access.ico (one PNG frame per size).
# Handles only what the logo uses: one rounded <rect> and <path>s inside the transformed <g>.
Add-Type -AssemblyName PresentationCore, WindowsBase

$assets = Join-Path $PSScriptRoot '..\src\Access\Assets'
[xml]$svg = Get-Content (Join-Path $assets 'logo.svg') -Raw
$brush = [System.Windows.Media.BrushConverter]::new()
$side = [double]$svg.svg.width

$frames = foreach ($size in 16, 20, 24, 32, 40, 48, 64, 128, 256) {
    $visual = [System.Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    $dc.PushTransform([System.Windows.Media.ScaleTransform]::new($size / $side, $size / $side))
    $r = [double]$svg.svg.rect.rx
    $dc.DrawRoundedRectangle($brush.ConvertFromString($svg.svg.rect.fill), $null, [System.Windows.Rect]::new(0, 0, $side, $side), $r, $r)
    # The <g> transform is translate(c c) scale(2) translate(-x -y); WPF pushes in the same order.
    $dc.PushTransform([System.Windows.Media.TranslateTransform]::new(167.5, 167.5))
    $dc.PushTransform([System.Windows.Media.ScaleTransform]::new(2, 2))
    $dc.PushTransform([System.Windows.Media.TranslateTransform]::new(-175.15, -107.3))
    foreach ($p in $svg.svg.g.path) {
        $rule = if ($p.'fill-rule' -eq 'evenodd') { 'F0 ' } else { 'F1 ' }
        $dc.DrawGeometry($brush.ConvertFromString($p.fill), $null, [System.Windows.Media.Geometry]::Parse($rule + $p.d))
    }
    $dc.Close()

    $bitmap = [System.Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [System.Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [System.IO.MemoryStream]::new()
    $encoder.Save($stream)
    [pscustomobject]@{ Size = $size; Png = $stream.ToArray() }
}

$out = [System.IO.MemoryStream]::new()
$w = [System.IO.BinaryWriter]::new($out)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $dim = [byte]($f.Size % 256)    # 0 means 256
    $w.Write($dim); $w.Write($dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$f.Png.Length); $w.Write([uint32]$offset)
    $offset += $f.Png.Length
}
foreach ($f in $frames) { $w.Write($f.Png) }
[System.IO.File]::WriteAllBytes((Join-Path $assets 'access.ico'), $out.ToArray())
