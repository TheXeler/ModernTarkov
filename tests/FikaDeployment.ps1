# Windows PowerShell. Run after build.bat, without starting Unity or changing profiles.
param([string]$Game = 'C:\EFT')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$version = ([xml](Get-Content (Join-Path $root 'ModernTarkov.Shared/Version.props') -Raw)).Project.PropertyGroup.Version
foreach ($library in 'UnityEngine','UnityEngine.CoreModule','Assembly-CSharp','netstandard') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $Game "EscapeFromTarkov_Data/Managed/$library.dll"))
}
foreach ($library in 'BepInEx','0Harmony') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $Game "BepInEx/core/$library.dll"))
}
$a = [Reflection.Assembly]::LoadFrom((Join-Path $root "build/ModernTarkov.$version.dll"))
$type=$a.GetType("ModernTarkov.Compatibility.FikaStartupDisconnect",$true)
$r=[Activator]::CreateInstance($type.GetNestedType("Roster","NonPublic"),$true)
$old=New-Object object
$new=New-Object object
$flags=[Reflection.BindingFlags]'NonPublic,Instance'
$connect=$r.GetType().GetMethod('Connect',$flags)
$seat=$connect.Invoke($r,@('A',$old))
$seatType=$seat.GetType()
$active=$seatType.GetField('Active',$flags)
$deployed=$seatType.GetField('Deployed',$flags)
$activate=$seatType.GetMethod('Activate',$flags)
$drop=$seatType.GetMethod('Drop',$flags)
$ready=$seatType.GetMethod('MarkReady',$flags)
if(!$ready.Invoke($seat,@($old)) -or $ready.Invoke($seat,@($old))){throw 'duplicate ready'}
if($active.GetValue($seat) -or $deployed.GetValue($seat)){throw 'early'}
$drop.Invoke($seat,@($old))
if($activate.Invoke($seat,@($old,'A'))){throw 'disconnected snapshot'}
$seat2=$connect.Invoke($r,@('A',$new))
if($ready.Invoke($seat,@($old)) -or !$ready.Invoke($seat,@($new))){throw 'ready owner'}
$drop.Invoke($seat,@($old))
if($ready.Invoke($seat,@($new))){throw 'stale disconnect reset ready'}
if($active.GetValue($seat) -or $activate.Invoke($seat,@($old,'A')) -or $activate.Invoke($seat,@($new,'B'))){throw 'wrong owner or id'}
if(!$activate.Invoke($seat,@($new,'A')) -or !$deployed.GetValue($seat)){throw 'deployment'}
$blocks=$seatType.GetMethod('BlocksExit',$flags)
if(!$blocks.Invoke($seat,@($new,$true,$true)) -or
    $blocks.Invoke($seat,@($old,$true,$true)) -or
    $blocks.Invoke($seat,@($new,$false,$true)) -or
    $blocks.Invoke($seat,@($new,$true,$false))){throw 'F8 active, stale, dead or extracted'}
$drop.Invoke($seat,@($new))
if($blocks.Invoke($seat,@($new,$true,$true))){throw 'F8 disconnected'}
if(!$deployed.GetValue($seat) -or $active.GetValue($seat)){throw 'lost deployment'}
$null=$connect.Invoke($r,@('A',$old))
if($active.GetValue($seat) -or $blocks.Invoke($seat,@($old,$true,$true))){throw 'early reconnect'}
if(!$activate.Invoke($seat,@($old,'A'))){throw 'reconnect'}
$drop.Invoke($seat,@($new))
if(!$active.GetValue($seat)){throw 'stale disconnect'}
$target=$type.GetMethod("Target",[Reflection.BindingFlags]'NonPublic,Static')
if($target.Invoke($null,@([float]4,2,$false)) -ne 2 -or $target.Invoke($null,@([float]4,6,$false)) -ne 4 -or $target.Invoke($null,@([float]4,4,$true)) -ne 0){throw 'wait target'}
$cool=$type.GetMethod('DisconnectTime',[Reflection.BindingFlags]'NonPublic,Static')
$now=[DateTime]::Now
if($cool.Invoke($null,@($now.AddDays(1))) -ne [DateTime]::MinValue -or $cool.Invoke($null,@($now)) -ne $now){throw 'cooldown'}
'Roster checks passed'
$m=$type.GetMethod("Supported",[Reflection.BindingFlags]"NonPublic,Static")
$min=[Version]'2.2.6'
foreach($upper in @($min,$null,[Version]'2.2.8')){
 foreach($v in @('2.2.5','2.2.6','2.2.7','2.2.8','2.2.9')){
  $ok=$m.Invoke($null,@([Version]$v,$min,$upper))
  if($ok -ne ($v -ne '2.2.5' -and ($null -eq $upper -or [Version]$v -le $upper))){throw $v}
 }
}
'Version checks passed'
[BepInEx.Paths].GetMethod("set_BepInExConfigPath",[Reflection.BindingFlags]'NonPublic,Static').Invoke($null,@([string](Join-Path $env:TEMP 'ModernTarkovOfflineTest.cfg')))
$type.GetMethod("Install",[Reflection.BindingFlags]"NonPublic,Static").Invoke($null,@($null,30))
'Missing plugin skipped'
