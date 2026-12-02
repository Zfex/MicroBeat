param(
    [switch]$SelfContained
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
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-p:SkipCopyToRoot=true"
)
if ($SelfContained) {
    $publishArgs += "-p:EnableCompressionInSingleFile=true"
}

& dotnet @publishArgs

$pubExe = Join-Path $PSScriptRoot "bin\Release\net8.0-windows10.0.19041.0\win-x64\publish\MicroBeat.exe"
Copy-Item -Path $pubExe -Destination $destExe -Force

$sizeMb = [Math]::Round((Get-Item $destExe).Length / 1MB, 2)
Write-Host "Done: $destExe ($sizeMb MB)" -ForegroundColor Green
