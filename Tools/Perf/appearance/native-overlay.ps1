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
try { $printed = [AppearanceNativeCapture]::PrintWindow($hwnd,$hdc,0) } finally { $graphics.ReleaseHdc($hdc) }
$graphics.Dispose()
$png = "C:\Evidence\native-$Label.png"
$bitmap.Save($png,[System.Drawing.Imaging.ImageFormat]::Png)
$alpha00 = $bitmap.GetPixel(0,0).A
$nonTransparent = 0
for($y=0; $y -lt $height; $y += 16) {
    for($x=0; $x -lt $width; $x += 16) { if($bitmap.GetPixel($x,$y).A -ne 0) { $nonTransparent++ } }
}
$hash = (Get-FileHash $png -Algorithm SHA256).Hash
[ordered]@{
    Label=$Label; Hwnd=$hwnd.ToInt64(); Width=$width; Height=$height
    Left=$rect.Left; Top=$rect.Top; Visible=[AppearanceNativeCapture]::IsWindowVisible($hwnd)
    PrintWindow=$printed; Alpha00=$alpha00; NonTransparentSamples=$nonTransparent; Sha256=$hash; Png=$png
} | ConvertTo-Json | Set-Content "C:\Evidence\native-$Label.json" -Encoding UTF8
$bitmap.Dispose()
Get-Content "C:\Evidence\native-$Label.json" -Raw
