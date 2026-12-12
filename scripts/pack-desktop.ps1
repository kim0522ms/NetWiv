param(
    [ValidateSet('windows', 'linux', 'macos', 'all')]
    [string]$Platform = $(if ($IsWindows) { 'windows' } elseif ($IsMacOS) { 'macos' } else { 'linux' }),
    [string]$OutputDirectory = 'artifacts/desktop-feed',
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-[0-9A-Za-z.-]+)?$')]
    [string]$Version,
    [string]$AppleLibraryPath,
    [string]$SodiumLibraryPath,
    [string]$SodiumNativeAssetsDirectory
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
if (-not $Version) {
    $Version = ([xml](Get-Content -LiteralPath (Join-Path $repository 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
}
if ($SodiumLibraryPath -and $SodiumNativeAssetsDirectory) { throw 'Choose a single-RID sodium library or the complete native assets directory.' }
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$projects = [System.Collections.Generic.List[string]]::new()
$projects.AddRange([string[]]@(
    'NetWiv.Desktop', 'NetWiv.Desktop.Assets', 'NetWiv.Desktop.Services',
    'NetWiv.Desktop.Generators', 'NetWiv.Desktop.Extensions',
    'NetWiv.Desktop.Integration', 'NetWiv.Desktop.Bindings', 'NetWiv.Desktop.Blazor'
))
if ($Platform -in @('windows', 'all')) { $projects.Add('NetWiv.Desktop.Windows') }
if ($Platform -in @('linux', 'all')) { $projects.Add('NetWiv.Desktop.Linux') }
if ($Platform -in @('macos', 'all')) {
    if (-not $AppleLibraryPath) {
        $AppleLibraryPath = Join-Path $repository 'native/netwiv-apple/runtimes/osx-arm64/native/libnetwiv-apple.dylib'
    }
    if (-not (Test-Path -LiteralPath $AppleLibraryPath -PathType Leaf)) {
        throw 'Build the Apple shim first, or supply -AppleLibraryPath. No source-only macOS package is produced.'
    }
    $AppleLibraryPath = (Resolve-Path -LiteralPath $AppleLibraryPath).Path
    $projects.Add('NetWiv.Desktop.MacOS')
}
if ($SodiumLibraryPath) {
    if ($Platform -eq 'all') { throw '-SodiumLibraryPath packages one RID; select its platform. See the vault README for all-RID native packing.' }
    if (-not (Test-Path -LiteralPath $SodiumLibraryPath -PathType Leaf)) { throw 'The pinned libsodium library does not exist.' }
    $SodiumLibraryPath = (Resolve-Path -LiteralPath $SodiumLibraryPath).Path
    $projects.Add('NetWiv.Security.Vault')
}
if ($SodiumNativeAssetsDirectory) {
    $SodiumNativeAssetsDirectory = (Resolve-Path -LiteralPath $SodiumNativeAssetsDirectory).Path
    foreach ($native in @('win-x64/native/libsodium.dll', 'linux-x64/native/libsodium.so', 'osx-arm64/native/libsodium.dylib')) {
        if (-not (Test-Path -LiteralPath (Join-Path $SodiumNativeAssetsDirectory "runtimes/$native") -PathType Leaf)) {
            throw "The complete pinned sodium asset set is missing $native."
        }
    }
    $projects.Add('NetWiv.Security.Vault')
}
$projects.Add('NetWiv.Toolchain')
$projects.Add('NetWiv.Desktop.Sdk')

foreach ($project in $projects) {
    $arguments = @('pack', (Join-Path $repository "src/$project/$project.csproj"), '-c', 'Release', '--disable-build-servers', "-p:Version=$Version", '-o', $output)
    if ($project -eq 'NetWiv.Desktop.MacOS') { $arguments += "-p:NetWivAppleLibraryPath=$AppleLibraryPath" }
    if ($project -eq 'NetWiv.Security.Vault') {
        if ($SodiumNativeAssetsDirectory) { $arguments += "-p:NetWivSodiumNativeAssetsDirectory=$SodiumNativeAssetsDirectory" }
        else {
            $rid = switch ($Platform) { 'windows' { 'win-x64' } 'linux' { 'linux-x64' } 'macos' { 'osx-arm64' } }
            $arguments += @("-p:NetWivSodiumLibraryPath=$SodiumLibraryPath", "-p:NetWivSodiumRuntimeIdentifier=$rid")
        }
    }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "Packing $project failed." }
}
Write-Host 'Packed the selected independent desktop components. Nothing was published.'
