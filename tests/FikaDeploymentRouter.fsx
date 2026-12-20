#load "EmergencyExtract.fsx"
open System
open System.IO
open System.Reflection
open System.Runtime.CompilerServices
open EmergencyExtract

let backend = load (game + "/SPT/user/mods/fika-server/FikaServer.dll")
let create name = RuntimeHelpers.GetUninitializedObject(backend.GetType("FikaServer."+name,true))
let service = create "Services.MatchService"
let provider = { new IServiceProvider with
                    member _.GetService(t) = if t = service.GetType() then service else null }
let room = create "Models.Fika.FikaMatch"
let memberData = create "Models.Fika.FikaPlayer"
let set (obj:obj) name value = obj.GetType().GetProperty(name).SetValue(obj,value)
let put (obj:obj) name key value =
    let field = obj.GetType().GetField("<"+name+">k__BackingField",inst)
    let dict = Activator.CreateInstance(field.FieldType) :?> System.Collections.IDictionary
    dict.Add(key,value)
    field.SetValue(obj,dict)
let playerId = "123456781234567812345672"
put service "Matches" (mongo host) room
put room "Players" (mongo playerId) memberData
set room "ServerGuid" raid
set room "Status" (Enum.Parse(room.GetType().GetProperty("Status").PropertyType,"IN_GAME"))
let route = server.GetType("ModernTarkov.Server.DeploymentRouter",true)
let instance = Activator.CreateInstance(route,[|json;save;provider|])
let negotiate session enabled = route.GetMethod("Login",stat).Invoke(null,[|session;box enabled;box false|]) |> ignore
let send user publish fresh stamp ver expected =
    let body = System.Text.Json.JsonSerializer.Serialize({|Version=ver; Host=host; Raid=raid; Player=playerId; Connection=stamp; Publish=publish; Fresh=fresh|})
    let result = route.GetMethod("HandleStatic").Invoke(instance,[|box "/moderntarkov/fika/deployment/v1";box body;user;box ""|]) :?> System.Threading.Tasks.ValueTask<obj>
    let actual = result.AsTask().Result :?> string
    if actual <> expected then failwithf "Expected %s, received %s" expected actual
setFeature "FikaDeployment"
let publish () = send owner true true 100L version "0"
let read expected = send guest false false 100L version expected
negotiate guest true
publish ()
read "0"
negotiate owner true
send guest true true 100L version "0"
read "0"
publish ()
send guest false false 101L version "0"
send guest false false 100L "40087.2.13" "0"
set memberData "IsDead" true
read "0"
set memberData "IsDead" false
set memberData "IsSpectator" true
read "0"
set memberData "IsSpectator" false
set room "ServerGuid" (Guid.NewGuid())
read "0"
set room "ServerGuid" raid
read "1"
read "0"
send owner true false 100L version "0"
read "2"
publish ()
negotiate owner false
read "0"
negotiate owner true
publish ()
negotiate guest false
read "0"
negotiate guest true
setFeature "None"
read "0"
printfn "Fika deployment route and fallback checks passed"

let fastLogin session = route.GetMethod("Login",stat).Invoke(null,[|session;box true;box true|]) |> ignore
let fastWindow (window:int) who publish stamp ver expected =
    let body = System.Text.Json.JsonSerializer.Serialize({|Version=ver;Host=host;Raid=raid;Player=playerId;Connection=stamp;Publish=publish;Window=window|})
    let response = route.GetMethod("HandleStatic").Invoke(instance,[|box "/moderntarkov/fika/continuity/v1";box body;who;box ""|]) :?> System.Threading.Tasks.ValueTask<obj>
    if response.AsTask().Result <> box expected then failwithf "Fast negotiation expected %s" expected
let fast who publish stamp ver expected = fastWindow 180 who publish stamp ver expected
setFeature "FikaDeployment, FikaContinuity"
fast owner true 120L version "0"
fastLogin owner
fast owner true 120L version "1"
fast guest false 120L version "0"
fastLogin guest
fast guest false 121L version "0"
fast guest false 120L "40087.2.14" "0"
fast guest true 120L version "0"
fast guest false 120L version "180"
fastWindow 181 owner true 120L version "0"
fastWindow 60 guest false 120L version "60"
fastWindow 60 owner true 122L version "1"
fast guest false 122L version "60"
set memberData "IsDead" true
fast guest false 120L version "0"
set memberData "IsDead" false
negotiate owner false
fast guest false 120L version "0"
printfn "Fast reconnect negotiation and fallback passed"
for a in [client;server] do
    let feature = a.GetType("ModernTarkov.Feature",true)
    let supported = Enum.Parse(feature,"FikaDeployment, FikaContinuity")
    let features = a.GetType("ModernTarkov.NetworkFeatures",true)
    for offer,expected in [
        "1;fika-deployment=1;fika-continuity=1",true
        "1;fika-deployment=1",false
        "1;fika-continuity=1",false
        "1;fika-deployment=1;fika-continuity=2",false
        "1;fika-deployment=1;fika-continuity=1;fika-continuity=1",false
        null,false ] do
        let values = [|box offer;supported;Enum.Parse(feature,"None")|]
        let valid = features.GetMethod("TrySelect",stat).Invoke(null,values) :?> bool
        if (valid && values.[2] = supported) <> expected then failwithf "Fast offer %A" offer
printfn "Bilateral feature table, missing dependencies and mixed versions passed"
