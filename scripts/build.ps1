param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$Run,
    [switch]$CheckOnly
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$output = Join-Path $root 'dist'
$outputPrefix = $output + [IO.Path]::DirectorySeparatorChar
$activeBuild = Get-Process -Name WinForge -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and $_.Path.StartsWith($outputPrefix, [StringComparison]::OrdinalIgnoreCase)
}
if ($activeBuild) { throw "dist kullanimda. Derleme baslatilmadi: $output" }

try {
    $directory = [IO.Directory]::CreateDirectory($output)
    if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'dist baglanti veya yonlendirme olamaz.'
    }
    $probePath = Join-Path $output ('.write-probe-' + [Guid]::NewGuid().ToString('N'))
    $probe = [IO.FileStream]::new($probePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write,
        [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
    $probe.Dispose()

    $binaries = @(Get-ChildItem -LiteralPath $output -File | Where-Object { $_.Extension -in '.exe', '.dll', '.pdb' })
    foreach ($folder in 'modules', 'native', 'dictation') {
        $path = Join-Path $output $folder
        if (Test-Path -LiteralPath $path -PathType Container) {
            $binaries += @(Get-ChildItem -LiteralPath $path -File -Recurse | Where-Object { $_.Extension -in '.exe', '.dll', '.pdb' })
        }
    }
    foreach ($binary in $binaries) {
        $stream = [IO.File]::Open($binary.FullName, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $stream.Dispose()
    }
}
catch {
    throw "dist derleme icin kullanilamiyor. Derleme baslatilmadi: $($_.Exception.Message)"
}
if ($CheckOnly) { return }

& (Join-Path $PSScriptRoot 'prepare-models.ps1')

Write-Host "WinForge derleniyor ($Configuration)..." -ForegroundColor Cyan
$artifacts = Join-Path $root "work\build"
$buildArguments = @('-c', $Configuration, '-p:Platform=x64', '--artifacts-path', $artifacts)
dotnet build (Join-Path $root "src\WinForge.App\WinForge.App.csproj") @buildArguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Hazır: $output\WinForge.exe" -ForegroundColor Green

if ($Run) {
    Start-Process -FilePath (Join-Path $output "WinForge.exe") -WorkingDirectory $output
}
