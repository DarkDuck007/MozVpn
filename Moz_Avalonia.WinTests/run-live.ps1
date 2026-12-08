# Runs the live Wintun tests elevated, with an independent watchdog.
# Usage (from a normal shell; triggers one UAC prompt):
#   powershell -ExecutionPolicy Bypass -File Moz_Avalonia.WinTests\run-live.ps1 [-Mode live|real] [-Filter text] [-Raw] [-Log path]
#   -Mode real connects to the public Moz servers (JP-Mirai, falling back to JP-Oracle).
param(
    [string]$Filter = "",
    [string]$Log = "$env:TEMP\moz-wintests\live.log",
    [int]$WatchdogSeconds = 240,
    [switch]$Elevated,
    [switch]$Raw,
    [ValidateSet('live', 'real')][string]$Mode = 'live'
)

$dll = Join-Path $PSScriptRoot "bin\Release\net11.0-windows\Moz_Avalonia.WinTests.dll"

if (-not $Elevated) {
    New-Item -ItemType Directory -Force (Split-Path $Log) | Out-Null
    Remove-Item $Log -ErrorAction SilentlyContinue
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Elevated -Log `"$Log`" -WatchdogSeconds $WatchdogSeconds"
    if ($Filter) { $argList += " -Filter `"$Filter`"" }
    if ($Raw) { $argList += " -Raw" }
    $argList += " -Mode $Mode"
    $p = Start-Process powershell.exe -Verb RunAs -WindowStyle Hidden -ArgumentList $argList -PassThru -Wait
    Get-Content $Log -ErrorAction SilentlyContinue
    exit $p.ExitCode
}

# Watchdog: whatever happens, after N seconds kill the harness and every sing-box it started, which removes the
# MozTun adapter and its routes. Runs as a separate elevated process so a hung harness cannot block it.
$wd = Start-Process powershell.exe -WindowStyle Hidden -PassThru -ArgumentList @(
    "-NoProfile", "-Command",
    "Start-Sleep $WatchdogSeconds; " +
    "Get-CimInstance Win32_Process -Filter `"Name='dotnet.exe'`" | Where-Object { `$_.CommandLine -like '*Moz_Avalonia.WinTests*' } | ForEach-Object { Stop-Process -Id `$_.ProcessId -Force }; " +
    "Get-Process sing-box -ErrorAction SilentlyContinue | Stop-Process -Force; " +
    "Add-Content '$Log' 'WATCHDOG FIRED: harness and sing-box killed'")

try {
    $args2 = @($dll, $Mode)
    if ($Filter) { $args2 += $Filter }
    & dotnet @args2 *>&1 | Where-Object { $Raw -or $_ -notmatch '\[(WinTun|VoM)\]' } | Out-File -FilePath $Log -Encoding utf8
    $code = $LASTEXITCODE
}
finally {
    Stop-Process -Id $wd.Id -Force -ErrorAction SilentlyContinue
    # Belt and braces: never leave a tunnel behind.
    Get-Process sing-box -ErrorAction SilentlyContinue | Stop-Process -Force
    $left = Get-NetAdapter -Name MozTun -ErrorAction SilentlyContinue
    Add-Content $Log ("post-run: sing-box=" + @(Get-Process sing-box -ErrorAction SilentlyContinue).Count + " MozTun=" + [bool]$left)
}
exit $code


