<#
.SYNOPSIS
  アプリのアイコンの原本(assets/icon/ohanami-icon.png)から、icon.ico と icon-256.png を作り直す。手で動かす(pwsh 7)。

.DESCRIPTION
  icon.ico は、16・20・24・32・40・48・64・256 の 8 枠(32bpp、枠は全部 PNG)。小さい枠も、原本をそのまま縮める(簡単な版は作らない)。
  枠の組の理由: WPF が窓に付けるアイコンは、小 = 16×倍率、大 = 32×倍率の大きさ。倍率 100・125・150・200% の、どれにもぴったりの枠がある(16・20・24・32 と、32・40・48・64)。256 はエクスプローラーの大きい表示用。
  全部 PNG にする理由: 8bit の alpha をそのまま持てて、BMP の形(マスクつき)に直す手順が要らない。作る側は、PNG のバイト列を目録の後ろに並べるだけで済む。
  icon-256.png は README 用で、icon.ico の 256 の枠と同じ画像。
  縮小は System.Drawing(Graphics.DrawImage、HighQualityBicubic)。C# を Add-Type -TypeDefinition で埋め込まない(pwsh 7 では参照が足りずに通らない)。
  縮小は乗算済みアルファの形式で行う(透明な画素の色が、縁に滲まないように)。
  出力のバイト列は、PC の System.Drawing によって変わりうる。コミットした icon.ico が正で、テストは、その目録(大きさと 32bpp)だけを確かめる。
  道具の出力とコミットした icon.ico を、テストで比べない理由: 縮小(GDI+)と PNG の圧縮が、PC によって違うバイト列を作りうる。比べると、PC によって通らないテストになる。
  icon.ico をビルドで作らず、コミットする理由: ビルドに画像を縮める手順を足さない(依存を足さない)。縮小と圧縮が、手元とランナーで同じバイト列になる保証が無く、ビルドで作ると、配布の zip が手元とランナーで同じバイト列になる前提(ADR 0048)が崩れうる。
#>
param(
    [string]$Source = (Join-Path $PSScriptRoot '..\..\assets\icon\ohanami-icon.png'),
    [string]$OutDir = (Join-Path $PSScriptRoot '..\..\assets\icon')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$sizes = 16, 20, 24, 32, 40, 48, 64, 256

# 原本を、乗算済みアルファの 32bpp に読み込む(ファイルは、読んだらすぐ手放す)
$loaded = [System.Drawing.Bitmap]::new((Resolve-Path -LiteralPath $Source).Path)
try {
    if ($loaded.Width -ne $loaded.Height) { throw "原本が正方形ではない: $($loaded.Width)x$($loaded.Height)" }
    $original = [System.Drawing.Bitmap]::new($loaded.Width, $loaded.Height, [System.Drawing.Imaging.PixelFormat]::Format32bppPArgb)
    $g = [System.Drawing.Graphics]::FromImage($original)
    try { $g.CompositingMode = 'SourceCopy'; $g.DrawImage($loaded, 0, 0, $loaded.Width, $loaded.Height) } finally { $g.Dispose() }
} finally { $loaded.Dispose() }

function ConvertTo-PngBytes([int]$size) {
    $bmp = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppPArgb)
    $attr = [System.Drawing.Imaging.ImageAttributes]::new()
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $attr.SetWrapMode([System.Drawing.Drawing2D.WrapMode]::TileFlipXY)   # 縁の画素が、外の透明に引かれないように
        $g.CompositingMode = 'SourceCopy'
        $g.InterpolationMode = 'HighQualityBicubic'
        $g.PixelOffsetMode = 'HighQuality'
        $g.SmoothingMode = 'HighQuality'
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.DrawImage($original, [System.Drawing.Rectangle]::new(0, 0, $size, $size), 0, 0, $original.Width, $original.Height, 'Pixel', $attr)
        $ms = [System.IO.MemoryStream]::new()
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        return , $ms.ToArray()
    } finally { $g.Dispose(); $attr.Dispose(); $bmp.Dispose() }
}

$frames = foreach ($s in $sizes) { , (ConvertTo-PngBytes $s) }
$original.Dispose()

# .ico の入れ物: 先頭 6 バイト + 16 バイト x 枠の目録 + 枠(PNG)。256 の幅と高さは 0 と書く決まり
$out = [System.IO.MemoryStream]::new()
$w = [System.IO.BinaryWriter]::new($out)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$frames[$i].Length); $w.Write([uint32]$offset)
    $offset += $frames[$i].Length
}
foreach ($f in $frames) { $w.Write([byte[]]$f) }
$w.Flush()

$dir = (New-Item -ItemType Directory -Force -Path $OutDir).FullName
[System.IO.File]::WriteAllBytes((Join-Path $dir 'icon.ico'), $out.ToArray())
[System.IO.File]::WriteAllBytes((Join-Path $dir 'icon-256.png'), $frames[-1])
Write-Host "icon.ico: $($out.Length) バイト、$($sizes.Count) 枠。icon-256.png: $($frames[-1].Length) バイト。"
