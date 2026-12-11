param(
    [switch]$SelfContained,
    [switch]$Installer
)

$ErrorActionPreference = "Stop"

$running = Get-Process -Name "MicroBeat" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "MicroBeat is currently running. Close it from the tray icon if publish fails to overwrite the exe." -ForegroundColor Yellow
}

$scArg = if ($SelfContained) { "true" } else { "false" }
$outName = if ($SelfContained) { "MicroBeat-standalone.exe" } else { "MicroBeat.exe" }
$destExe = Join-Path $PSScriptRoot $outName

Write-Host "Publishing MicroBeat to $destExe (SelfContained=$scArg)..." -ForegroundColor Cyan

$publishArgs = @(
    "publish", "$PSScriptRoot\TaskbarPlayer.csproj",
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", $scArg,
    "-p:PublishSingleFile=true",
    "-p:PublishReadyToRun=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-p:SkipCopyToRoot=true"
)
if ($SelfContained) {
    $publishArgs += "-p:EnableCompressionInSingleFile=true"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$pubExe = Join-Path $PSScriptRoot "bin\Release\net8.0-windows10.0.19041.0\win-x64\publish\MicroBeat.exe"
$exeForInstaller = $pubExe
try {
    Copy-Item -Path $pubExe -Destination $destExe -Force
    $sizeMb = [Math]::Round((Get-Item $destExe).Length / 1MB, 2)
    Write-Host "Done: $destExe ($sizeMb MB)" -ForegroundColor Green
    $exeForInstaller = $destExe
} catch {
    if ($Installer) {
        Write-Host "Could not overwrite $destExe (currently running). Compiling installer from publish output..." -ForegroundColor Yellow
    } else {
        throw
    }
}

if ($Installer) {
    $isccCandidates = @(
        (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    ) | Where-Object { $_ -and (Test-Path $_) }

    $iscc = $isccCandidates | Select-Object -First 1
    if (-not $iscc) {
        throw "Inno Setup 6 (ISCC.exe) not found. Install it via: winget install --id JRSoftware.InnoSetup --scope user"
    }

    [xml]$proj = Get-Content (Join-Path $PSScriptRoot "TaskbarPlayer.csproj")
    $version = ($proj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if (-not $version) { $version = "1.0.0" }

    $setupName = if ($SelfContained) { "MicroBeat-Setup-standalone" } else { "MicroBeat-Setup" }
    $issPath = Join-Path $PSScriptRoot "installer\MicroBeat.iss"

    Write-Host "Compiling installer $setupName.exe (v$version) with Inno Setup..." -ForegroundColor Cyan
    & $iscc "/DMyAppVersion=$version" "/DMyExePath=$exeForInstaller" "/DMyOutputName=$setupName" $issPath
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

    $setupExe = Join-Path $PSScriptRoot "$setupName.exe"
    $setupMb = [Math]::Round((Get-Item $setupExe).Length / 1MB, 2)
    Write-Host "Done: $setupExe ($setupMb MB)" -ForegroundColor Green
}
