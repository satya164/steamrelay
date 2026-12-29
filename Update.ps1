#Requires -Version 5.1
param([Parameter(Mandatory)][string]$InstallDirectory)
$ErrorActionPreference = 'Stop'
$target = Get-Item -LiteralPath (Join-Path $InstallDirectory 'SteamRelay.exe')
$exe = $target.FullName
$stage = "$exe.$([guid]::NewGuid()).tmp"
$backup = "$exe.previous"

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed. Installation unchanged." }
}

Push-Location $PSScriptRoot
try {
    Invoke-Dotnet restore --locked-mode
    Invoke-Dotnet build -c Release --no-restore -warnaserror
    Invoke-Dotnet test -c Release --no-build
    Invoke-Dotnet publish src/SteamRelay.csproj -c Release -r win-x64 --self-contained true --no-restore -o artifacts
    Copy-Item -LiteralPath artifacts/SteamRelay.exe -Destination $stage
    $running = @(Get-Process SteamRelay -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq (Get-Process -Id $PID).SessionId })
    if ($running.Count -gt 1 -or ($running.Count -and $running[0].Path -ne $exe)) {
        throw 'Exit other Steam Relay instances before updating.'
    }
    if ($running.Count) {
        try { $signal = [Threading.EventWaitHandle]::OpenExisting('Local\SteamRelayMonitor.ExitForUpdate') }
        catch { throw 'Exit Steam Relay from the tray and retry. This instance cannot close automatically.' }
        try { [void]$signal.Set() } finally { $signal.Dispose() }
        if (!$running[0].WaitForExit(15000)) { throw 'Steam Relay is still closing. Retry after it exits.' }
    }
    try {
        [IO.File]::Replace($stage, $exe, $backup)
    } catch {
        if ($running.Count -and (Test-Path -LiteralPath $exe)) {
            Start-Process -FilePath $exe -ArgumentList '--tray' -WindowStyle Hidden
        }
        throw
    }
    try {
        $started = Start-Process -FilePath $exe -ArgumentList '--tray' -WindowStyle Hidden -PassThru
        if ($started.WaitForExit(5000)) { throw 'Steam Relay exited during startup.' }
    } catch {
        [IO.File]::Replace($backup, $exe, $stage)
        Start-Process -FilePath $exe -ArgumentList '--tray' -WindowStyle Hidden
        throw
    }
    Write-Output "Updated $exe and started in the tray."
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage }
    Pop-Location
}
