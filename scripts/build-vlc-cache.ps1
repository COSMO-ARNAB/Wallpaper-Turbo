param([Parameter(Mandatory)][string]$PublishDir)

# Run in a dedicated 64-bit process so only the packaged VLC runtime is loaded.
$ErrorActionPreference = 'Stop'
$runtime = (Resolve-Path (Join-Path $PublishDir 'libvlc\win-x64')).Path
$cache = Join-Path $runtime 'plugins\plugins.dat'
$env:VLC_PLUGIN_PATH = $null
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class VlcCacheBuilder {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern IntPtr LoadLibrary(string file);
    [DllImport("libvlc.dll", CallingConvention=CallingConvention.Cdecl)]
    public static extern IntPtr libvlc_new(int count, string[] args);
    [DllImport("libvlc.dll", CallingConvention=CallingConvention.Cdecl)]
    public static extern void libvlc_release(IntPtr instance);
}
'@
foreach ($dll in 'libvlccore.dll', 'libvlc.dll') {
    if ([VlcCacheBuilder]::LoadLibrary((Join-Path $runtime $dll)) -eq [IntPtr]::Zero) {
        throw "Cannot load $dll from $runtime"
    }
}
if (Test-Path -LiteralPath $cache) { Remove-Item -LiteralPath $cache }
$instance = [VlcCacheBuilder]::libvlc_new(1, @('--reset-plugins-cache'))
if ($instance -eq [IntPtr]::Zero) { throw 'LibVLC initialization failed' }
[VlcCacheBuilder]::libvlc_release($instance)
if ((Get-Item -LiteralPath $cache).Length -le 0) { throw 'Empty VLC plugin cache' }
Write-Host "Built $cache"
