param([Parameter(Mandatory=$true)][string]$Label)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class AppearanceNativeCapture {
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    public struct RECT { public int Left, Top, Right, Bottom; }
}
'@
$hwnd = [AppearanceNativeCapture]::FindWindow('ReTranOverlay', $null)
if ($hwnd -eq [IntPtr]::Zero) { throw 'ReTranOverlay window was not found.' }
$rect = New-Object AppearanceNativeCapture+RECT
if (-not [AppearanceNativeCapture]::GetWindowRect($hwnd, [ref]$rect)) { throw 'GetWindowRect failed.' }
$width = $rect.Right-$rect.Left; $height = $rect.Bottom-$rect.Top
if ($width -le 0 -or $height -le 0) { throw "Invalid overlay bounds ${width}x${height}." }
$bitmap = New-Object System.Drawing.Bitmap -ArgumentList @($width,$height,[System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$hdc = $graphics.GetHdc()
try { $printed = [AppearanceNativeCapture]::PrintWindow($hwnd,$hdc,2) } finally { $graphics.ReleaseHdc($hdc) }
$graphics.Dispose()
$png = "C:\Evidence\native-$Label.png"
$bitmap.Save($png,[System.Drawing.Imaging.ImageFormat]::Png)
$alpha00 = $bitmap.GetPixel(0,0).A
$nonTransparent = 0
$colored = 0
for($y=0; $y -lt $height; $y += 16) {
    for($x=0; $x -lt $width; $x += 16) {
        $pixel = $bitmap.GetPixel($x,$y)
        if($pixel.A -ne 0) { $nonTransparent++ }
        if($pixel.A -gt 100 -and ([Math]::Max($pixel.R,[Math]::Max($pixel.G,$pixel.B)) - [Math]::Min($pixel.R,[Math]::Min($pixel.G,$pixel.B))) -gt 35) { $colored++ }
    }
}
$hash = (Get-FileHash $png -Algorithm SHA256).Hash
$screenBitmap = New-Object System.Drawing.Bitmap -ArgumentList @($width,$height,[System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$screenGraphics = [System.Drawing.Graphics]::FromImage($screenBitmap)
$screenGraphics.CopyFromScreen($rect.Left,$rect.Top,0,0,$screenBitmap.Size)
$screenGraphics.Dispose()
$screenPng = "C:\Evidence\native-screen-$Label.png"
$screenBitmap.Save($screenPng,[System.Drawing.Imaging.ImageFormat]::Png)
$screenHash = (Get-FileHash $screenPng -Algorithm SHA256).Hash
$screenNonTransparent = 0
$screenColored = 0
for($y=0; $y -lt $height; $y += 16) {
    for($x=0; $x -lt $width; $x += 16) {
        $pixel = $screenBitmap.GetPixel($x,$y)
        if($pixel.A -ne 0) { $screenNonTransparent++ }
        if($pixel.A -gt 100 -and ([Math]::Max($pixel.R,[Math]::Max($pixel.G,$pixel.B)) - [Math]::Min($pixel.R,[Math]::Min($pixel.G,$pixel.B))) -gt 35) { $screenColored++ }
    }
}
$screenBitmap.Dispose()
[ordered]@{
    Label=$Label; Hwnd=$hwnd.ToInt64(); Width=$width; Height=$height
    Left=$rect.Left; Top=$rect.Top; Visible=[AppearanceNativeCapture]::IsWindowVisible($hwnd)
    PrintWindow=$printed; PrintWindowFlags=2; Alpha00=$alpha00; NonTransparentSamples=$nonTransparent; ColoredSamples=$colored; Sha256=$hash; Png=$png
    AlphaChannelUsable=$false; CaptureOracle='Style-only: PrintWindow composites alpha; full outside-pill alpha is proven only by the native-window two-background oracle.'
    ScreenSha256=$screenHash; ScreenNonTransparentSamples=$screenNonTransparent; ScreenColoredSamples=$screenColored; ScreenPng=$screenPng
} | ConvertTo-Json | Set-Content "C:\Evidence\native-$Label.json" -Encoding UTF8
$bitmap.Dispose()
Get-Content "C:\Evidence\native-$Label.json" -Raw
