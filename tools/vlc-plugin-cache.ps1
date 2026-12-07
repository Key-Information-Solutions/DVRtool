<#
.SYNOPSIS
  Writes LibVLC's plugin cache (plugins\plugins.dat) next to a libvlc.dll.

.DESCRIPTION
  Without plugins.dat, every `new LibVLC()` loads all ~320 plugin DLLs just to read their
  manifests. Warm that is ~250 ms; cold (first launch after a boot or an install, with the
  endpoint AV scanning each freshly-touched DLL) it was measured at 9.6 s on KIS-SHOP26 —
  most of DVRTool's launch time. With the cache, LibVLC reads one file and loads only the
  plugins a stream actually needs (~35 ms).

  This is what VLC's own vlc-cache-gen does, which the NuGet package does not ship: start
  libvlc once with --reset-plugins-cache, which scans and saves. Cache entries are keyed by
  each plugin's path, size and mtime, and the MSI preserves file mtimes, so a cache built in
  the publish folder stays valid once installed. A stale or missing entry is not an error —
  LibVLC just loads that plugin the slow way.

  Runs in its own powershell.exe so the native libvlc.dll is unloaded with the process and
  never locks the build output.

.PARAMETER LibVlcDir
  The folder holding libvlc.dll and plugins\ (e.g. bin\...\libvlc\win-x64).
#>
param([Parameter(Mandatory)][string]$LibVlcDir)

$ErrorActionPreference = "Stop"
$LibVlcDir = (Resolve-Path $LibVlcDir).Path
if (-not (Test-Path (Join-Path $LibVlcDir "libvlc.dll"))) { throw "No libvlc.dll in $LibVlcDir" }
if (-not [Environment]::Is64BitProcess) { throw "Needs a 64-bit PowerShell to load the x64 libvlc." }

$cache = Join-Path $LibVlcDir "plugins\plugins.dat"
Remove-Item $cache -ErrorAction SilentlyContinue

Add-Type -Namespace DVRToolBuild -Name LibVlc -MemberDefinition @'
[DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
public static extern bool SetDllDirectory(string path);
[DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
public static extern IntPtr libvlc_new(int argc, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string[] argv);
[DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
public static extern void libvlc_release(IntPtr instance);
'@

[void][DVRToolBuild.LibVlc]::SetDllDirectory($LibVlcDir)
$env:VLC_PLUGIN_PATH = Join-Path $LibVlcDir "plugins"
$vlc = [DVRToolBuild.LibVlc]::libvlc_new(2, [string[]]@("--reset-plugins-cache", "--quiet"))
if ($vlc -eq [IntPtr]::Zero) { throw "libvlc_new failed in $LibVlcDir" }
[DVRToolBuild.LibVlc]::libvlc_release($vlc)

if (-not (Test-Path $cache)) { throw "libvlc ran but wrote no $cache" }
Write-Host "LibVLC plugin cache: $cache ($((Get-Item $cache).Length) bytes)"
