param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Inspect', 'Expand', 'Collapse')]
    [string]$Action
)

$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ReTranMenuNativeProbe {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string className, string windowName);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    public struct RECT { public int Left, Top, Right, Bottom; }
}
'@

function Pack-Point([int]$X, [int]$Y) {
    return [IntPtr](($Y -shl 16) -bor ($X -band 0xFFFF))
}

$hwnd = [ReTranMenuNativeProbe]::FindWindow('ReTranMenu', $null)
if ($hwnd -eq [IntPtr]::Zero) { throw 'ReTranMenu window was not found.' }
$rect = New-Object ReTranMenuNativeProbe+RECT
if (-not [ReTranMenuNativeProbe]::GetWindowRect($hwnd, [ref]$rect)) { throw 'GetWindowRect failed.' }
$width = $rect.Right - $rect.Left
$height = $rect.Bottom - $rect.Top
if ($width -le 0 -or $height -le 0) { throw "Invalid menu bounds ${width}x${height}." }
$processId = [uint32]0
[void][ReTranMenuNativeProbe]::GetWindowThreadProcessId($hwnd, [ref]$processId)
if ($processId -eq 0) { throw 'GetWindowThreadProcessId failed.' }

if ($Action -eq 'Expand') {
    $x = 30
    $y = 30
} elseif ($Action -eq 'Collapse') {
    $x = 316
    $y = 26
} elseif ($width -eq 60 -and $height -eq 60) {
    $x = 30
    $y = 30
} else {
    $x = 316
    $y = 26
}

$hit = [ReTranMenuNativeProbe]::SendMessageW(
    $hwnd, 0x0084, [IntPtr]::Zero, (Pack-Point ($rect.Left + $x) ($rect.Top + $y))).ToInt64()
if ($Action -ne 'Inspect') {
    $clientPoint = Pack-Point $x $y
    [void][ReTranMenuNativeProbe]::SendMessageW($hwnd, 0x0201, [IntPtr]::Zero, $clientPoint)
    [void][ReTranMenuNativeProbe]::SendMessageW($hwnd, 0x0202, [IntPtr]::Zero, $clientPoint)
}

[ordered]@{
    action = $Action
    hwnd = $hwnd.ToInt64()
    processId = $processId
    visible = [ReTranMenuNativeProbe]::IsWindowVisible($hwnd)
    hit = $hit
    x = $x
    y = $y
    left = $rect.Left
    top = $rect.Top
    width = $width
    height = $height
} | ConvertTo-Json -Compress
