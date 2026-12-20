# Windows PowerShell, after build.bat. No game process or profile needed.
param([string]$Game = 'C:\EFT')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$version = ([xml](Get-Content (Join-Path $root 'ModernTarkov.Shared/Version.props') -Raw)).Project.PropertyGroup.Version
foreach ($library in 'UnityEngine','UnityEngine.CoreModule','Assembly-CSharp','netstandard','Comfort','Comfort.Unity') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $Game "EscapeFromTarkov_Data/Managed/$library.dll"))
}
foreach ($library in 'BepInEx','0Harmony') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $Game "BepInEx/core/$library.dll"))
}
$a = [Reflection.Assembly]::LoadFrom((Join-Path $root "build/ModernTarkov.$version.dll"))
$type = $a.GetType('ModernTarkov.Compatibility.EmergencyExtract',$true)
$static = [Reflection.BindingFlags]'NonPublic,Static'
[BepInEx.Paths].GetMethod('set_BepInExConfigPath',$static).Invoke($null,@([string](Join-Path $env:TEMP 'ModernTarkovOfflineTest.cfg')))
$type.GetMethod('Install',$static).Invoke($null,@($null,$null))
if (!$type.GetMethod('AllowCamera',$static).Invoke($null,@())) { throw 'Camera blocked without Fika' }
$min = [Version]'2.2.6'
foreach ($upper in @($min,$null,[Version]'2.2.8')) {
    foreach ($v in @('2.2.5','2.2.6','2.2.7','2.2.8','2.2.9')) {
        $ok = $type.GetMethod('Supported',$static).Invoke($null,@([Version]$v,$min,$upper))
        if ($ok -ne ($v -ne '2.2.5' -and ($null -eq $upper -or [Version]$v -le $upper))) { throw $v }
    }
}
'Missing Fika, camera and version checks passed'
Push-Location $root
try {
    dotnet fsi tests/EmergencyExtract.fsx $Game
    if ($LASTEXITCODE -ne 0) { throw "Extraction checks failed" }
} finally { Pop-Location }
