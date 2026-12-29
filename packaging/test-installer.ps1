# Run only on a fresh GitHub-hosted Windows runner, after publishing win-x64.
# If RUNNER_ENVIRONMENT is not exposed, pass runner.environment as EVERDEFAULT_RUNNER.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$hostKind = $env:RUNNER_ENVIRONMENT
if (-not $hostKind) { $hostKind = $env:EVERDEFAULT_RUNNER }
if (-not $IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or
    $hostKind -ne 'github-hosted' -or -not [IO.Path]::IsPathFullyQualified($env:RUNNER_TEMP)) {
    throw 'Installer tests require a GitHub-hosted Windows runner and an absolute RUNNER_TEMP.'
}

$compiler = foreach ($parent in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
    foreach ($version in '6', '7') {
        $candidate = Join-Path $parent "Inno Setup $version\ISCC.exe"
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $candidate }
    }
}
$iscc = $compiler | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup was not found in Program Files.' }

$repo = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repo 'artifacts\win-x64'
$setup = Join-Path $repo 'artifacts\setup\EverDefault-Next-Setup.exe'
if (Test-Path -LiteralPath $setup) { throw 'Expected a clean setup output directory.' }
foreach ($name in 'EverDefault.Next.exe', 'Next.Runtime.dll', 'coreclr.dll', 'LICENSE', 'NOTICE.md') {
    if (-not (Test-Path -LiteralPath (Join-Path $source $name) -PathType Leaf)) {
        throw "Missing published file $name"
    }
}

# Never install over, or uninstall, a previously registered copy.
$keyName = '{1D3729B4-C05C-4624-9125-D5D8E0F827D4}_is1'
$uninstall = "Microsoft\Windows\CurrentVersion\Uninstall\$keyName"
$userKey = "HKCU:\Software\$uninstall"
foreach ($key in $userKey, "HKLM:\Software\$uninstall", "HKLM:\Software\WOW6432Node\$uninstall") {
    if (Test-Path -LiteralPath $key) { throw 'An existing EverDefault Next installation was found.' }
}

$hashes = @{}
foreach ($item in Get-ChildItem -LiteralPath $source -Recurse -Force) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected link in payload.' }
    if ($item.PSIsContainer) { continue }
    $name = [IO.Path]::GetRelativePath($source, $item.FullName)
    if ($name -match '^unins[0-9]+\.') { throw 'Reserved uninstaller filename in payload.' }
    $hashes[$name] = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash
}

& $iscc /Qp (Join-Path $PSScriptRoot 'EverDefaultNext.iss')
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $setup -PathType Leaf)) {
    throw 'Installer compilation failed.'
}

$runnerTemp = Get-Item -LiteralPath $env:RUNNER_TEMP -Force
if (-not $runnerTemp.PSIsContainer -or ($runnerTemp.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'RUNNER_TEMP must be a regular directory.'
}
# New-Item without -Force refuses an existing directory. The runner disposes of its
# temporary files and diagnostic logs, so no recursive cleanup is necessary.
$box = New-Item -ItemType Directory -Path (Join-Path $runnerTemp.FullName ('edn-' + [Guid]::NewGuid().ToString('N')))
$target = Join-Path $box.FullName 'Next test'
if ($box.Parent.FullName -ne $runnerTemp.FullName -or (Test-Path -LiteralPath $target)) {
    throw 'A new, isolated installation path is required.'
}

function Invoke-EverDefaultInstaller([string]$File, [string[]]$Options) {
    $process = Start-Process -FilePath $File -WindowStyle Hidden -ArgumentList $Options -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "Installer process exited with code $($process.ExitCode)." }
}

$quiet = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
Invoke-EverDefaultInstaller -File $setup -Options ($quiet + @(
    '/SP-', '/NOICONS', '/MERGETASKS=!desktopicon', '/NOCLOSEAPPLICATIONS', '/NORESTARTAPPLICATIONS',
    ('/DIR="' + $target + '"'), ('/LOG="' + $box.FullName + '\install.log"')
))

# Only invoke the uninstaller inside the newly created test directory, and only
# when the current-user registration also points to that exact directory.
$installed = Get-Item -LiteralPath $target -Force
$registered = Get-ItemPropertyValue -LiteralPath $userKey -Name InstallLocation
if (-not $installed.PSIsContainer -or ($installed.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $installed.FullName -ne $target -or [IO.Path]::TrimEndingDirectorySeparator($registered) -ne $target) {
    throw 'Unexpected install location. Uninstall cancelled.'
}

$uninstaller = Get-Item -LiteralPath (Join-Path $target 'unins000.exe') -Force
if ($uninstaller.PSIsContainer -or ($uninstaller.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $uninstaller.DirectoryName -ne $target) { throw 'Expected a local test uninstaller.' }

try {
    foreach ($name in $hashes.Keys) {
        $file = Join-Path $target $name
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $hashes[$name]) {
            throw "Installed file differs from portable package: $name"
        }
    }
    Write-Host "Verified SHA-256 for all $($hashes.Count) installed portable files."
}
finally {
    Invoke-EverDefaultInstaller -File $uninstaller.FullName -Options ($quiet + @(
        ('/LOG="' + $box.FullName + '\uninstall.log"')
    ))
}

# Inno's temporary uninstaller can finish deleting its original process image
# just after the initial process exits.
for ($attempt = 0; $attempt -lt 40; $attempt++) {
    if (-not (Test-Path -LiteralPath $userKey) -and -not (Test-Path -LiteralPath $target)) { break }
    Start-Sleep -Milliseconds 250
}
if ((Test-Path -LiteralPath $userKey) -or (Test-Path -LiteralPath $target)) {
    throw 'The per-user registration or isolated installation directory remains after uninstall.'
}
Write-Host 'Verified removal of the test installation. The application was never launched.'
