[CmdletBinding()]
param(
    [ValidateSet('4.0.13', '4.1.6', '4.1.7')]
    [string]$Target = '4.0.13',
    [switch]$ServerOnly,
    [switch]$WithProbe,
    [switch]$ProbeOnly,
    [switch]$NoDeploy
)

$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$game = 'C:\EFT'
$output = Join-Path $PSScriptRoot 'build'
$props = [xml](Get-Content -LiteralPath 'ModernTarkov.Shared\Version.props' -Raw)
$version = $props.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Invalid release version in Version.props: $version"
}

$components = [ordered]@{
    'ModernTarkov'        = "$game\BepInEx\plugins\ModernTarkov"
    'ModernTarkov.Server' = "$game\SPT\user\mods\ModernTarkov"
}

$buildOptions = @()
if ($ServerOnly) {
    $components.Remove('ModernTarkov')
}
if ($Target -in @('4.1.6', '4.1.7')) {
    $game = Join-Path $PSScriptRoot "SPTEnvironment\$Target"
    $runtime = Join-Path $game 'SPT_Runtime'
    $corePath = Join-Path $runtime 'SPTarkov.Server.Core.dll'
    if (!(Test-Path -LiteralPath $corePath -PathType Leaf)) {
        throw "Missing SPT $Target runtime in $runtime"
    }
    if (!$ServerOnly -and !(Test-Path -LiteralPath "$game\EscapeFromTarkov_Data\Managed\Assembly-CSharp.dll")) {
        throw "Missing EFT $($props.Project.PropertyGroup.Spt41GameBuild) client assemblies. Use -ServerOnly for SPT $Target."
    }
    $core = Get-Item -LiteralPath $corePath
    if ($core.VersionInfo.ProductVersion.Split('-')[0] -ne $Target) {
        throw "Unexpected SPT version in $runtime"
    }
    $version = $version -replace '^\d+', $props.Project.PropertyGroup.Spt41GameBuild
    $buildOptions = @("-p:SptDirectory=$runtime", '-p:Spt41=true')
    $output = Join-Path $output $Target
    $components['ModernTarkov.Server'] = "$runtime\user\mods\ModernTarkov"
    if (!$ServerOnly) { $components['ModernTarkov'] = "$game\BepInEx\plugins\ModernTarkov" }
}
if ((Get-Command git -ErrorAction SilentlyContinue) -and
    (git rev-parse --show-object-format 2>$null) -eq 'sha256') {
    # The SDK's GitHub Source Link target currently requires a SHA-1 revision ID.
    $buildOptions += '-p:EnableSourceControlManagerQueries=false'
}
if ($ProbeOnly -or $WithProbe) {
    if ($ServerOnly -or $Target -ne '4.0.13') { throw 'Probe requires the SPT 4.0.13 client.' }
    if ($ProbeOnly) { $components.Clear() }
    $components['ModernTarkovProbe'] = "$game\BepInEx\plugins\ModernTarkov"
}
Write-Host "Target SPT $Target in $game"

function Copy-ReleaseDll($source, $directory, $name, $hash) {
    [IO.Directory]::CreateDirectory($directory) | Out-Null
    $file = if ($name -eq 'ModernTarkovProbe') { "$name.dll" } else { "$name.$version.dll" }
    $target = Join-Path $directory $file
    # Replacing the directory entry leaves a running game's mapped assembly intact.
    if ([IO.File]::Exists($target)) {
        $stage = "$target.$([guid]::NewGuid()).tmp"
        try {
            Copy-Item -LiteralPath $source -Destination $stage
            if ((Get-FileHash -LiteralPath $stage -Algorithm SHA256).Hash -ne $hash) {
                throw "SHA-256 mismatch: $stage"
            }
            [IO.File]::Replace($stage, $target, (Join-Path $temp ([guid]::NewGuid().ToString())))
        }
        finally {
            if ([IO.File]::Exists($stage)) { Remove-Item -LiteralPath $stage -Force }
        }
    }
    else {
        Copy-Item -LiteralPath $source -Destination $target
    }
    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash) {
        throw "SHA-256 mismatch: $target"
    }
    Write-Host "Verified $target"

    $pattern = '^' + [regex]::Escape($name) + '(\.\d+\.\d+\.\d+)?\.dll$'
    Get-ChildItem -LiteralPath $directory -File |
        Where-Object { $_.Name -match $pattern -and $_.Name -ne $file } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName }
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
[IO.Directory]::CreateDirectory($temp) | Out-Null
try {
    foreach ($name in $components.Keys) {
        $project = "$name\$name.csproj"
        $options = @("-p:Version=$version") + $buildOptions
        if ($name -eq 'ModernTarkovProbe') {
            $project = 'Probe\ModernTarkovProbe.csproj'
            $options = $buildOptions
        }
        Write-Host "Building $project (Release)"
        dotnet build $project -c Release --artifacts-path "$temp\artifacts" -o "$temp\$name" "-p:GameDirectory=$game" @options
        if ($LASTEXITCODE -ne 0) { throw "Build failed: $name" }
    }
    if ($NoDeploy) {
        Write-Host 'Compilation verified. Deployment skipped.'
        return
    }
    foreach ($name in $components.Keys) {
        $source = "$temp\$name\$name.dll"
        $hash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
        Copy-ReleaseDll $source $output $name $hash
        Copy-ReleaseDll $source $components[$name] $name $hash
    }
    Write-Host "Installed $($components.Keys -join ', ') successfully."
}
finally {
    Remove-Item -LiteralPath $temp -Recurse -Force
}
