// Reflect over the release DLLs without starting the game or changing profiles.
open System
open System.IO
open System.Reflection
open System.Runtime.CompilerServices
open System.Runtime.Loader
let game = fsi.CommandLineArgs |> Array.tryItem 1 |> Option.defaultValue "C:/EFT"
let version = (System.Xml.Linq.XDocument.Load("ModernTarkov.Shared/Version.props")).Descendants(System.Xml.Linq.XName.Get "Version") |> Seq.head |> fun x -> x.Value
let load path = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(path))
let dirs = ["BepInEx/core"; "BepInEx/plugins/spt"; "EscapeFromTarkov_Data/Managed"; "SPT"]
AssemblyLoadContext.Default.add_Resolving(fun _ name ->
    dirs |> List.map (fun dir -> Path.Combine(game,dir,name.Name+".dll"))
         |> List.tryFind File.Exists |> Option.map load |> Option.defaultValue null)
let stat = BindingFlags.Static ||| BindingFlags.NonPublic
let inst = BindingFlags.Instance ||| BindingFlags.NonPublic
let client = load $"build/ModernTarkov.{version}.dll"
let fika = load (game+"/BepInEx/plugins/Fika/Fika.Core.dll")
let plugin = fika.GetType("Fika.Core.FikaPlugin",true)
let fake = RuntimeHelpers.GetUninitializedObject plugin
let settings = RuntimeHelpers.GetUninitializedObject(fika.GetType("Fika.Core.FikaConfig",true))
plugin.GetField("<Settings>k__BackingField",inst).SetValue(fake,settings)
plugin.GetField("<Instance>k__BackingField",stat).SetValue(null,fake)
let api = client.GetType("ModernTarkov.Compatibility.ExtractionApi",true)
api.GetConstructors(inst).[0].Invoke([|fika|]) |> ignore
printfn "Installed Fika signatures passed"
let server = load $"build/ModernTarkov.Server.{version}.dll"
for a in [client;server] do
    let feature = a.GetType("ModernTarkov.Feature",true)
    let flag = Enum.Parse(feature,"EmergencyExtract")
    let none = Enum.Parse(feature,"None")
    let features = a.GetType("ModernTarkov.NetworkFeatures",true)
    let table = features.GetMethod("Encode",stat).Invoke(null,[|flag|]) :?> string
    if table <> "1;emergency-extract=1" then failwith table
    for offer in [table;"1";"1;emergency-extract=2";table+";emergency-extract=1";null] do
        for local in [flag;none] do
            let values = [|box offer;local;none|]
            features.GetMethod("TrySelect",stat).Invoke(null,values) |> ignore
            if (values.[2] = flag) <> (offer = table && local = flag) then failwith "negotiation"
    let compatible = a.GetType("ModernTarkov.VersionProtocol").GetMethod("IsCompatible",stat)
    for v in [version;"40087.2.13";"40088.1.13";null] do
        if compatible.Invoke(null,[|v|]) <> box (v=version) then failwith "version"
printfn "Client and server negotiation passed"

let core = load (game+"/SPT/SPTarkov.Server.Core.dll")
let typ name = core.GetType("SPTarkov.Server.Core."+name,true)
let make name = RuntimeHelpers.GetUninitializedObject(typ name)
let mongo id = Activator.CreateInstance(typ "Models.Common.MongoId",[|box id|])
let save = make "Servers.SaveServer"
let field = save.GetType().GetField("profiles",inst)
let profiles = Activator.CreateInstance(field.FieldType) :?> System.Collections.IDictionary
field.SetValue(save,profiles)
let add id pmc =
    let sid = mongo id
    let profile = make "Models.Eft.Profile.SptProfile"
    let characters = make "Models.Eft.Profile.Characters"
    let player = make "Models.Eft.Common.PmcData"
    player.GetType().GetProperty("Id").SetValue(player,mongo pmc)
    characters.GetType().GetProperty("PmcData").SetValue(characters,player)
    profile.GetType().GetProperty("CharacterData").SetValue(profile,characters)
    profiles.Add(sid,profile)
    sid
let host = "123456781234567812345678"
let owner = add "123456781234567812345670" host
let guest = add "123456781234567812345671" "123456781234567812345672"
let router = server.GetType("ModernTarkov.Server.ExtractionRouter",true)
let login session enable = router.GetMethod("Login",stat).Invoke(null,[|session;box enable|]) |> ignore
let support = server.GetType("ModernTarkov.Server.ProtocolNegotiation").GetField("available",stat)
let setFeature name = support.SetValue(null,Enum.Parse(support.FieldType,(name:string)))
let json = (typ "Utils.JsonUtil").GetConstructors(inst ||| BindingFlags.Public).[0].Invoke([|box (Array.CreateInstance(typ "Utils.Json.IJsonConverterRegistrator",0))|])
let handler = Activator.CreateInstance(router,[|json;save|])
let raid = Guid.NewGuid()
let check who (id:Guid) publish allowed =
    let body = System.Text.Json.JsonSerializer.Serialize({| Version=version; Host=host; Raid=id; Publish=publish |})
    let args = [|box "/moderntarkov/emergency-extract/v1";box body;who;box ""|]
    let result = router.GetMethod("HandleStatic").Invoke(handler,args) :?> System.Threading.Tasks.ValueTask<obj>
    let seconds = result.AsTask().Result :?> string |> int
    if (seconds > 0 && seconds <= 45) <> allowed then failwithf "Unexpected grant %d for %A %A %b" seconds who id publish
setFeature "EmergencyExtract"
check owner raid true false
login guest true
check guest raid true false
check guest raid false false
login owner true
check owner raid true true
check guest raid false true
check guest (Guid.NewGuid()) false false
check guest Guid.Empty false false
let hosts = router.GetField("Hosts",stat).GetValue(null) :?> System.Collections.IDictionary
let entry = hosts.[host]
entry.GetType().GetField("Item3").SetValue(entry,0L)
hosts.[host] <- entry
check guest raid false false
check owner raid true true
login owner false
check guest raid false false
login owner true
setFeature "None"
check owner raid true false
printfn "SPT route, owner, raid, expiry, relogin and disabled checks passed"

let config = server.GetType("ModernTarkov.Server.ServerConfig",true)
let path = Path.GetTempFileName()
try
    for enabled in [false;true] do
        File.WriteAllText(path, $"[Raid]\nEmergencyExtract = {enabled}\n[Market]\nExtendedMarket = false")
        let options = config.GetMethod("Read",stat).Invoke(null,[|path;Action<string>(fun text -> failwith text)|])
        if config.GetProperty("EmergencyExtract",inst).GetValue(options) <> box enabled ||
           config.GetProperty("ExtendedMarket",inst).GetValue(options) <> box false then failwith "config"
finally
    File.Delete(path)
printfn "Server configuration passed"
