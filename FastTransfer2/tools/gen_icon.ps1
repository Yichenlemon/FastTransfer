$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$dir = Join-Path $PSScriptRoot '..\Assets'
New-Item -ItemType Directory -Force -Path $dir | Out-Null

$sizes = @(16,24,32,48,64,128,256)
$pngBytes = @{}
foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap -ArgumentList $s,$s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush `
        -ArgumentList (New-Object System.Drawing.RectangleF 0,0,$s,$s) `
        ,([System.Drawing.Color]::FromArgb(255,0,120,212)) `
        ,([System.Drawing.Color]::FromArgb(255,16,110,190)) `
        ,45.0

    $pad = [int]($s*0.04)
    $rect = New-Object System.Drawing.RectangleF -ArgumentList $pad,$pad,($s-2*$pad),($s-2*$pad)
    $radius = [int]($s*0.20)
    $d = [float](2*$radius)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
    $path.AddArc($rect.Right-$d, $rect.Y, $d, $d, 270, 90)
    $path.AddArc($rect.Right-$d, $rect.Bottom-$d, $d, $d, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom-$d, $d, $d, 90, 90)
    $path.CloseFigure()
    $g.FillPath($grad, $path)

    $pw = [Math]::Max(1, [int]($s*0.09))
    $pen = New-Object System.Drawing.Pen -ArgumentList ([System.Drawing.Color]::White), $pw
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    $y1 = $s*0.30; $y2 = $s*0.70
    # 顶/底横杠
    $g.DrawLine($pen, [float]($s*0.22), [float]$y1, [float]($s*0.78), [float]$y1)
    $g.DrawLine($pen, [float]($s*0.22), [float]$y2, [float]($s*0.78), [float]$y2)
    # 双向箭头
    $o = $s*0.10
    $g.DrawLine($pen, [float]($s*0.78), [float]$y1, [float]($s*0.62), [float]($y1-$o))
    $g.DrawLine($pen, [float]($s*0.78), [float]$y1, [float]($s*0.62), [float]($y1+$o))
    $g.DrawLine($pen, [float]($s*0.22), [float]$y2, [float]($s*0.38), [float]($y2-$o))
    $g.DrawLine($pen, [float]($s*0.22), [float]$y2, [float]($s*0.38), [float]($y2+$o))

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBytes[$s] = $ms.ToArray()
    $g.Dispose(); $bmp.Dispose(); $path.Dispose(); $pen.Dispose(); $grad.Dispose()
}

$ico = Join-Path $dir 'App.ico'
$fs = [System.IO.File]::Create($ico)
$bw = New-Object System.IO.BinaryWriter -ArgumentList $fs
$count = $sizes.Count
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$count)
$offset = 6 + 16*$count
foreach ($s in $sizes) {
    $b = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$b); $bw.Write([byte]$b)
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $len = $pngBytes[$s].Length
    $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($s in $sizes) { $bw.Write($pngBytes[$s]) }
$bw.Close(); $fs.Close()
Write-Output ("OK " + (Get-Item $ico).Length + " bytes, " + $count + " sizes")