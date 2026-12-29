# Tests the exact deployable installer. Only an unused, disposable hosted VM
# may run it. Never create Windows users or touch existing services.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:CI -ne 'true' -or $env:EVERDEFAULT_RUNNER -ne 'github-hosted') {
    throw 'This test requires a GitHub-hosted Windows runner.'
}
$repo = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repo 'artifacts\win-x64'
$setup = Join-Path $repo 'artifacts\setup\EverDefault-Next-ServiceSetup.exe'
$serviceName = 'EverDefaultNext'
$target = Join-Path $env:ProgramFiles 'EverDefault Next Service'
$expected = '"' + (Join-Path $target 'EverDefault.Next.exe') + '" --service'
$uninstall = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{89C99036-A534-4A1F-B6F0-5C300A1B837E}_is1'
$key = 'HKLM:\SYSTEM\CurrentControlSet\Services\EverDefaultNext'
$compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($compiler) { $iscc = $compiler.Source }
else {
    $iscc = Get-ChildItem -Path 'C:\Program Files (x86)\Inno Setup *\ISCC.exe','C:\Program Files\Inno Setup *\ISCC.exe' -File -ErrorAction SilentlyContinue |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $iscc) { throw 'Inno Setup unavailable.' }
foreach ($path in $setup, $target, $uninstall, $key) {
    if (Test-Path -LiteralPath $path) { throw 'Requires an unused installation and service name.' }
}
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) { throw 'Service already exists.' }
if (-not (Test-Path -LiteralPath (Join-Path $source 'docs\service.md'))) { throw 'Missing instructions.' }
& $iscc /Qp (Join-Path $PSScriptRoot 'EverDefaultNextService.iss')
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $setup -PathType Leaf)) {
    throw 'Service installer build failed.'
}
function Invoke-NextServiceSetup([string]$File) {
    $process = Start-Process -FilePath $File -ArgumentList '/VERYSILENT /SP- /SUPPRESSMSGBOXES /NORESTART' -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "Setup failed, exit $($process.ExitCode)." }
}
function Assert-NextServiceIdentity {
    $svc = Get-CimInstance Win32_Service -Filter "Name='EverDefaultNext'"
    if ($svc.PathName -ne $expected -or $svc.StartName -ne 'NT AUTHORITY\LocalService' -or
        $svc.StartMode -ne 'Manual' -or $svc.ServiceType -ne 'Own Process') {
        throw 'Unexpected service registration.'
    }
}
Invoke-NextServiceSetup $setup
Assert-NextServiceIdentity
$folder = Get-Item -LiteralPath $target
$location = Get-ItemPropertyValue -LiteralPath $uninstall -Name InstallLocation
$remove = Get-Item -LiteralPath (Join-Path $target 'unins000.exe')
if ($folder.FullName -ne $target -or [IO.Path]::TrimEndingDirectorySeparator($location) -ne $target -or
    ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $remove.DirectoryName -ne $target -or
    ($remove.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected service installation path.' }
if ((Get-Service -Name $serviceName).Status -ne 'Stopped') { throw 'Installer unexpectedly started service.' }
foreach ($file in Get-ChildItem -LiteralPath $source -File -Recurse) {
    $dest = Join-Path $target ([IO.Path]::GetRelativePath($source, $file.FullName))
    if ((Get-FileHash -LiteralPath $dest).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
        throw 'Installed service payload differs from the published package.'
    }
}
# Exercise the actual SCM lifetime twice, with an isolated LocalService profile.
foreach ($iteration in 1,2) {
    Assert-NextServiceIdentity
    Start-Service -Name $serviceName
    Start-Sleep -Seconds 2
    $running = Get-CimInstance Win32_Service -Filter "Name='EverDefaultNext'"
    if ($running.State -ne 'Running' -or $running.ProcessId -le 0) { throw 'Service failed startup.' }
    Assert-NextServiceIdentity
    Stop-Service -Name $serviceName
    $stopped = Get-CimInstance Win32_Service -Filter "Name='EverDefaultNext'"
    if ($stopped.State -ne 'Stopped' -or $stopped.ExitCode -ne 0) { throw 'Unclean service stop.' }
    Write-Host "SCM start and stop $iteration passed with the isolated LocalService identity."
}
Assert-NextServiceIdentity
Invoke-NextServiceSetup $remove.FullName
for ($attempt = 0; $attempt -lt 60; $attempt++) {
    if (-not (Test-Path -LiteralPath $uninstall) -and -not (Test-Path -LiteralPath $target) -and
        -not (Test-Path -LiteralPath $key)) { break }
    Start-Sleep -Milliseconds 250
}
foreach ($path in $target, $uninstall, $key) {
    if (Test-Path -LiteralPath $path) { throw 'Service installer left installed files or registration.' }
}
Write-Host 'Verified service installation, payload, manual start, restart and removal.'
