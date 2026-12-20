#requires -Version 7.2
# On a raised desktop, sample one pixel of a temporary DWM thumbnail.
param([Parameter(Mandatory)][string]$ReportDirectory)
$dir=(Resolve-Path -LiteralPath $ReportDirectory).Path
$exe=(Resolve-Path "$PSScriptRoot/target/release/turbo-player.exe").Path
$p=$null
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class TurboPreview {
[StructLayout(LayoutKind.Sequential)]public struct Rect {public int left,top,right,bottom;}
[StructLayout(LayoutKind.Sequential)]public struct Prop {public uint flags; public Rect dest,src; public byte opacity; public int visible,client;}
[DllImport("user32.dll",CharSet=CharSet.Unicode)]public static extern IntPtr FindWindow(string c,string n);
[DllImport("user32.dll",CharSet=CharSet.Unicode)]public static extern IntPtr CreateWindowEx(uint ex,string c,string n,uint s,int x,int y,int w,int h,IntPtr p,IntPtr m,IntPtr i,IntPtr arg);
[DllImport("user32.dll")]public static extern bool DestroyWindow(IntPtr w);
[DllImport("user32.dll")]public static extern IntPtr WindowFromPoint(System.Drawing.Point p);
[DllImport("dwmapi.dll")]public static extern int DwmRegisterThumbnail(IntPtr dst, IntPtr src,out IntPtr thumb);
[DllImport("dwmapi.dll")]public static extern int DwmUpdateThumbnailProperties(IntPtr thumb,ref Prop p);
[DllImport("dwmapi.dll")]public static extern int DwmUnregisterThumbnail(IntPtr thumb);
[DllImport("user32.dll")]public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context); public static IntPtr Make(){return CreateWindowEx(0x08000088,"Button","Turbo desktop check",0x90000000,500,350,320,180,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);}
public static int Update(IntPtr thumb){var p=new Prop{flags=15,dest=new Rect{right=320,bottom=180},src=new Rect{left=480,top=270,right=1440,bottom=810},opacity=255,visible=1};return DwmUpdateThumbnailProperties(thumb,ref p);}
}
'@
$oldDpi=[TurboPreview]::SetThreadDpiAwarenessContext(-4); $w=[TurboPreview]::Make();$thumb=[IntPtr]::Zero
try{
$source=[TurboPreview]::FindWindow('Progman','Program Manager')
if($source -eq 0 -or $w -eq 0){throw 'No parent or preview'}
if([TurboPreview]::DwmRegisterThumbnail($w,$source,[ref]$thumb) -or [TurboPreview]::Update($thumb)){throw 'DWM registration failed'}
Add-Type -AssemblyName System.Windows.Forms

$p=Start-Process $exe -WorkingDirectory $dir -ArgumentList 'loop.mp4 --loops 3 --next blue.png --fade-ms 1000' -WindowStyle Hidden -PassThru -RedirectStandardError "$dir/colors.log"
$timer=[Diagnostics.Stopwatch]::StartNew()
$colors = while (!$p.HasExited -and $timer.ElapsedMilliseconds -lt 12000) {
    [System.Windows.Forms.Application]::DoEvents()
    Start-Sleep -Milliseconds 12
    if([TurboPreview]::WindowFromPoint([Drawing.Point]::new(660,440)) -ne $w){throw 'Preview covered'}
    $b=[Drawing.Bitmap]::new(1,1)
    $g=[Drawing.Graphics]::FromImage($b)
    try {
        $g.CopyFromScreen(660,440,0,0,$b.Size)
        $c=$b.GetPixel(0,0)
        [pscustomobject]@{ms=$timer.ElapsedMilliseconds;r=[int]$c.R;g=[int]$c.G;b=[int]$c.B}
    } finally { $g.Dispose();$b.Dispose() }
}
if(!$p.HasExited -or $p.ExitCode){throw 'Color probe playback failed'}
$colors | Export-Csv "$dir/colors.csv"
$red=$colors | Where-Object {$_.r -gt 230 -and $_.b -lt 15 -and $_.g -lt 35} | Select-Object -First 1
$blue=$colors | Where-Object {$_.b -gt 240 -and $_.r -lt 14 -and $_.ms -gt $red.ms+3300} | Select-Object -First 1
if(!$red -or !$blue){throw 'Endpoints missing'}
$window=@($colors | Where-Object {$_.ms -ge $red.ms -and $_.ms -le $blue.ms})
$mix=@($window | Where-Object {$_.r -gt 20 -and $_.b -gt 20})
if($mix.Count -lt 8 -or ($window | Where-Object {$_.r+$_.b -lt 180 -or $_.g -gt 30})){throw 'Missing blend or unexpected dark frame'}
for($i=1;$i -lt $window.Count;$i++){
    if($window[$i].b+12 -lt $window[$i-1].b -or $window[$i].ms-$window[$i-1].ms -gt 150){throw 'Blend reversed or sample gap exceeded 150 ms'}
}
Write-Host "$($window.Count) samples through two rewinds and a fade, $($mix.Count) blended"
}finally{
    if($p){if(!$p.HasExited){$p.Kill();$p.WaitForExit()};$p.Dispose()}
    if($thumb -ne 0){[void][TurboPreview]::DwmUnregisterThumbnail($thumb)}
    [void][TurboPreview]::DestroyWindow($w)
    [void][TurboPreview]::SetThreadDpiAwarenessContext($oldDpi)
}
