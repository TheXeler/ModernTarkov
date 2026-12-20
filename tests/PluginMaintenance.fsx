// Run from the repository root after build.bat -WithProbe using dotnet fsi tests/PluginMaintenance.fsx
#r @"C:/EFT/BepInEx/core/Mono.Cecil.dll"
#r @"C:/EFT/BepInEx/core/BepInEx.dll"
#r @"C:/EFT/EscapeFromTarkov_Data/Managed/Newtonsoft.Json.dll"
open System
open System.IO
open System.Reflection
open System.Security.Cryptography
open Newtonsoft.Json.Linq
let load path = Assembly.LoadFrom(Path.GetFullPath path)
let client = Directory.GetFiles("build","ModernTarkov.*.dll") |> Array.find (fun p -> not(p.Contains("Server")))
let probe = "build/ModernTarkovProbe.dll"
let t = (load client).GetType("ModernTarkov.PluginMaintenance",true)
let flags = BindingFlags.NonPublic ||| BindingFlags.Static ||| BindingFlags.Instance
let invoke name args = t.GetMethod(name,flags).Invoke(null,args)
let current = invoke "ReadVersion" [|client|] :?> Version
let check condition msg = if not condition then failwith msg
let root = Directory.CreateTempSubdirectory("mt-test-").FullName
let plugins = Directory.CreateDirectory(Path.Combine(root,"plugins")).FullName
let file name = Path.Combine(plugins,name)
let old = Version(current.Major,current.Minor,current.Build-1)
let next = Version(current.Major,current.Minor,current.Build+1)
let makeCopy (v:Version) =
    let bytes = File.ReadAllBytes client
    let text = Text.Encoding.Latin1.GetString bytes
    let replacement = string v
    check (replacement.Length = (string current).Length) "fixture needs same-length version"
    Text.Encoding.Latin1.GetBytes(text.Replace(string current,replacement))
let archive path running = invoke "ArchiveOlder" [|plugins;running;path;Path.Combine(root,"backup")|] :?> bool
let digest bytes = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes:byte[]))
let reject action =
    try action(); failwith "unexpected success"
    with :? TargetInvocationException as ex when (ex.InnerException :? IOException) || (ex.InnerException :? InvalidDataException) || (ex.InnerException :? BadImageFormatException) -> ()
try
    let running = file "current.dll"
    File.Copy(client,running)
    File.Copy(probe,file "probe.dll")
    File.WriteAllBytes(file "renamed.dll",makeCopy old)
    check (not (archive (file "renamed.dll") (file "renamed.dll"))) "active DLL"
    check (archive (file "renamed.dll") running) "old DLL"
    check (Directory.GetFiles(Path.Combine(root,"backup")).Length=1) "backup"
    for path in [running;file "probe.dll";client] do check (not (archive path running)) path
    let asset name = $"{{\"name\":\"ModernTarkov.{name}.dll\",\"state\":\"uploaded\"}}"
    let release draft prerelease assets =
        let assets = assets |> List.map asset |> String.concat ","
        sprintf "{\"draft\":%s,\"prerelease\":%s,\"assets\":[%s]}" draft prerelease assets
    let select version releases =
        let page = JArray.Parse("[" + String.concat "," releases + "]")
        let args:obj[] = [|page;version|]
        let selected = invoke "SelectAsset" args
        selected,args[1] :?> Version
    let other = Version(40743,1,99)
    let latest = release "false" "false" [string other;"Server.40087.1.99"]
    let earlier = release "false" "false" [string current;string next]
    let prerelease = release "false" "true" ["40087.1.99";"40743.1.100"]
    let draft = release "true" "false" ["40087.1.98";"40743.1.101"]
    let skipped,unchanged = select current [latest;prerelease;draft]
    check (isNull skipped && unchanged = current) "ignore other build, prereleases, drafts and server DLLs"
    let found,chosen = select unchanged [earlier]
    check (not (isNull found) && chosen = next) "40087 finds its update on a later page"
    let otherFound,otherChosen = select (Version(40743,1,16)) [latest;prerelease;draft;earlier]
    check (not (isNull otherFound) && otherChosen = other) "40743 finds only its own stable update"
    let target = file "next.dll"
    let stage bytes hash = invoke "Stage" [|target;next;bytes;hash|] |> ignore
    for bytes in [File.ReadAllBytes probe; File.ReadAllBytes client; [|0uy|]] do reject (fun () -> stage bytes (digest bytes))
    let bytes = makeCopy next
    reject (fun () -> stage bytes "wrong")
    stage bytes (digest bytes)
    reject (fun () -> stage bytes (digest bytes))
    check (not (archive target running) && Directory.GetFiles(plugins,"*.tmp").Length=0) "staged newer DLL"
    printfn "PASS cleanup, release selection, staging, rejection and rollback"
    load "C:/EFT/BepInEx/core/0Harmony.dll" |> ignore
    load "C:/EFT/EscapeFromTarkov_Data/Managed/UnityEngine.CoreModule.dll" |> ignore
    load "C:/EFT/EscapeFromTarkov_Data/Managed/UnityEngine.dll" |> ignore
    let probeAssembly = load probe
    let reportType = probeAssembly.GetType("ModernTarkovProbe.TrafficReport",true)
    let report = Activator.CreateInstance(reportType,flags,null,[|box root;null|],null)
    reportType.GetMethod("EnableTiming",flags).Invoke(report,[|box root;50|]) |> ignore
    let timing = reportType.GetProperty("Timing",flags).GetValue(report)
    let stamp = probeAssembly.GetType("ModernTarkovProbe.TimingStamp",true)
    let at n = Activator.CreateInstance(stamp,flags,null,[|box (Diagnostics.Stopwatch.GetTimestamp()+n);box 1;null|],null)
    timing.GetType().GetMethod("AddSpan",flags).Invoke(timing,[|"custom";"Smoke";at 0L;at 100L;"ok";null;null|]) |> ignore
    (report :?> IDisposable).Dispose()
    for name in ["timing.log";"summary.log"] do check ((File.ReadAllText(Path.Combine(root,name))).Contains("Smoke")) name
    check (File.Exists(Path.Combine(root,"traffic.log"))) "traffic"
    printfn "PASS probe log and summary"
finally
    Directory.Delete(root,true)
let readCache () =
    use reader = new BinaryReader(File.OpenRead("C:/EFT/BepInEx/cache/chainloader_typeloader.dat"))
    let count = reader.ReadInt32()
    for i in 1..count do
        let path = reader.ReadString()
        reader.ReadInt64() |> ignore
        for j in 1..reader.ReadInt32() do
            let info = BepInEx.PluginInfo()
            (info :> BepInEx.Bootstrap.ICacheable).Load(reader)
            if info.Metadata.GUID="xeler.moderntarkov" then printfn "Cache %d assemblies, %s %O" count path info.Metadata.Version
if File.Exists "C:/EFT/BepInEx/cache/chainloader_typeloader.dat" then readCache()
