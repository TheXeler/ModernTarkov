#:property PublishAot=false
using System.Reflection;
using System.Runtime.Loader;
using System.Xml.Linq;
using System.Linq.Expressions;
using System.Net;
var game = args.Length == 0 ? @"C:\EFT" : args[0];
AssemblyLoadContext.Default.Resolving += (ctx,n) => {
    foreach(var dir in new[]{@"BepInEx\core",@"EscapeFromTarkov_Data\Managed",@"BepInEx\plugins\Fika",@"BepInEx\plugins\spt"}) {
        var p=Path.Combine(game,dir,n.Name+".dll");
        if(File.Exists(p)) return ctx.LoadFromAssemblyPath(p);
    }
    return null;
};
var version=XDocument.Load("ModernTarkov.Shared/Version.props").Descendants("Version").First().Value;
var modern=Assembly.LoadFrom(Path.GetFullPath($"build/ModernTarkov.{version}.dll"));
var patch=modern.GetType("ModernTarkov.Compatibility.FikaReconnect",true)!;
var api=modern.GetType("ModernTarkov.Compatibility.FikaReconnectApi",true)!;
const BindingFlags flags=BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
var fika=Assembly.Load("Fika.Core");
var binding=Activator.CreateInstance(api,flags,null,[fika],null)!;
Console.WriteLine("Bound Fika and EFT hooks");
object? Call(string name,params object?[] args)=>patch.GetMethod(name,flags)!.Invoke(null,args);
var room=patch.GetNestedType("Room",flags)!;
var first=Activator.CreateInstance(room)!;
var other=Activator.CreateInstance(room)!;
var guid=Guid.NewGuid();
foreach(var obj in new[]{first,other}) {
    room.GetField("Host")!.SetValue(obj,"host");
    room.GetField("Raid")!.SetValue(obj,guid);
    room.GetField("Location")!.SetValue(obj,"bigmap");
}
bool Matches()=> (bool)Call("SameRoom",first,other)!;
if(!Matches())throw new Exception("matching room");
foreach(var field in new[]{"Host","Raid","Location","Side","Time"}) {
    var f=room.GetField(field)!;
    object different=f.FieldType.IsEnum?Enum.ToObject(f.FieldType,1):field=="Raid"?Guid.NewGuid():"new";
    f.SetValue(other,different);
    if(Matches())throw new Exception(field);
    f.SetValue(other,f.GetValue(first));
}
if((bool)Call("SameRoom",first,null)!)throw new Exception("no room");
if(Equals(Call("CacheKey","a","1"),Call("CacheKey","b","1")) || Equals(Call("CacheKey","a","1"),Call("CacheKey","a","2")))throw new Exception("record isolation");
var min=new Version("2.2.6");
foreach(var max in new Version?[]{min,null,new("2.2.8")})
foreach(var v in new[]{"2.2.5","2.2.6","2.2.7","2.2.8","2.2.9"}.Select(Version.Parse))
    if ((bool)Call("Supported",v,min,max)! != (v>=min && (max==null || v<=max)))throw new Exception(v.ToString());
Console.WriteLine("Room, profile, backend and version checks passed");
var lobby=fika.GetType("Fika.Core.UI.Models.LobbyEntry",true)!;
object Entry(string host,string profile,bool dead,string state="IN_GAME") {
    object entry=Activator.CreateInstance(lobby)!;
    lobby.GetField("ServerId")!.SetValue(entry,host);
    lobby.GetField("Location")!.SetValue(entry,"bigmap");
    lobby.GetField("Players")!.SetValue(entry,new Dictionary<string,bool>{{profile,dead}});
    var status=lobby.GetField("Status")!;
    status.SetValue(entry,Enum.Parse(status.FieldType,state));
    return entry;
}
var select=api.GetMethod("SelectRoom",flags)!;
bool Visible(object? saved,params object[] entries) =>
    select.Invoke(binding,["me",saved,entries,new Func<string,Guid>(_=>guid)]) != null;
var alive=Entry("host","me",false);
if(!Visible(null,alive) || !Visible(first,alive))throw new Exception("living member");
var waiting=Entry("host","me",false,"COMPLETE");
if(Visible(null,waiting) || !Visible(first,waiting))throw new Exception("unconfirmed waiting room");
foreach(var (entry,started) in new[]{(waiting,false),(alive,true)}){
    var candidate=select.Invoke(binding,["me",first,new[]{entry},new Func<string,Guid>(_=>guid)]);
    if(candidate==null || (bool)room.GetField("Started")!.GetValue(candidate)! != started ||
        !(bool)Call("SameRoom",first,candidate)!)throw new Exception("room phase");
}
foreach(var e in new[]{Entry("host","me",true),Entry("me","me",false),Entry("host","other",false),
                        Entry("host","me",true,"COMPLETE"), Entry("host","me",false,"LOADING")})
    if(Visible(null,e))throw new Exception("unavailable lobby");
if(Visible(null,alive,Entry("other","me",false)))throw new Exception("ambiguous membership");
room.GetField("Raid")!.SetValue(first,Guid.NewGuid());
if(Visible(first,alive))throw new Exception("new raid by the same host");
var filter=Activator.CreateInstance(Assembly.Load("Assembly-CSharp").GetType("EFT.RaidSettings",true)!)!;
var json=Assembly.Load("Newtonsoft.Json").GetType("Newtonsoft.Json.JsonConvert",true)!;
var body=(string)json.GetMethod("SerializeObject",[typeof(object)])!.Invoke(null,[filter])!;
if(body.Length<3)throw new Exception("lobby query");
Console.WriteLine("Membership, death, closed lobby, ambiguous room, changed GUID and query serialization passed");
var guard=modern.GetType("ModernTarkov.Compatibility.FikaStartupDisconnect",true)!;
var bufferType=fika.GetType("Fika.Core.Main.Players.FikaPlayer",true)!.GetField("Snapshotter",flags)!.FieldType;
var snapshotType=bufferType.GenericTypeArguments.Single();
var buffer=Activator.CreateInstance(bufferType)!;
void Snapshot(double remote,double local) {
    var sample=Activator.CreateInstance(snapshotType)!;
    snapshotType.GetField("<RemoteTime>k__BackingField",flags)!.SetValue(sample,remote);
    snapshotType.GetField("<LocalTime>k__BackingField",flags)!.SetValue(sample,local);
    bufferType.GetMethod("AddSnapshot",flags)!.Invoke(buffer,[sample]);
}
long Samples() => (long)bufferType.GetField("_totalAdded",flags)!.GetValue(buffer)!;
Snapshot(900,1000);
Snapshot(90,1200);
if(Samples()!=1)throw new Exception("expected restarted client's snapshot to be rejected");
bufferType.GetMethod("Clear",flags)!.Invoke(buffer,null);
Snapshot(90,1200);
Snapshot(90.05,1200.05);
Snapshot(90,1200.06);
if(Samples()!=2)throw new Exception("snapshot clock reset or duplicate rejection");
Console.WriteLine("Fika snapshot clock rollback reproduced, reset and duplicate rejection passed");
guard.GetField("playerType",flags)!.SetValue(null,fika.GetType("Fika.Core.Main.Players.FikaPlayer",true));
foreach(var name in new[]{"PartyApi","DeploymentApi","FastApi"})
    Activator.CreateInstance(guard.GetNestedType(name,flags)!,flags,null,[fika],null);
var canCreate=guard.GetMethod("CanCreate",flags)!;
for(int mask=0;mask<32;mask++){
    var conditions=Enumerable.Range(0,5).Select(i=>(object)((mask & (1<<i))!=0)).ToArray();
    if((bool)canCreate.Invoke(null,conditions)! != (mask==0)) throw new Exception("duplicate spawn");
}
Console.WriteLine("Lobby and first deployment signatures, all 32 character states passed");
var lists=Activator.CreateInstance(guard.GetNestedType("Lists",flags)!,true)!;
var apply=lists.GetType().GetMethod("Accept",flags)!;
object peer=new();
void ListCase(bool ordered,int[] ids,bool accepted,bool replace) {
    object[] input=[peer,ordered,ids,new string[ids.Length],false];
    if((bool)apply.Invoke(lists,input)! != accepted || (bool)input[4]!=replace)
        throw new Exception("Loading list ordering");
}
ListCase(false,[4],true,false);
ListCase(true,[1,4,5],true,true);
ListCase(true,[1,5],true,true);
ListCase(false,[1,4,5],false,false);
ListCase(true,[1,4,5],true,true);
peer=new();
ListCase(false,[4],true,false);
Console.WriteLine("Ordered snapshots, stale additions and new connection passed");
var recovery=guard.GetNestedType("Recovery",flags)!;
var timer=Activator.CreateInstance(recovery,true)!;
bool Test(string name,double time)=>(bool)recovery.GetMethod(name,flags)!.Invoke(timer,[time])!;
recovery.GetMethod("Begin",flags)!.Invoke(timer,[100d]);
for(int i=0;i<24;i++) {
    var now=i<12 ? 100d+5*i : 160d+10*(i-12);
    var last=now+(i<12 ? 4.99 : 9.99);
    if(!Test("Due",now)||Test("Due",last)||Test("Expired",last) ||
        (int)recovery.GetField("Attempts",flags)!.GetValue(timer)! != i+1)
        throw new Exception("wrong retry interval "+i);
}
if(Test("Due",280)||!Test("Expired",280))throw new Exception("recovery deadline");
recovery.GetMethod("Begin",flags)!.Invoke(timer,[200d]);
if(!Test("Due",200)||Test("Expired",200))throw new Exception("second outage");
bool Resume(double now,bool settled,float silence,ulong sent,ulong actual) =>
    (bool)recovery.GetMethod("CanResume",flags)!.Invoke(timer,[now,settled,silence,sent,actual])!;
if (Resume(201,true,0,100,100)) throw new Exception("no host acknowledgement");
recovery.GetField("Matched",flags)!.SetValue(timer,true);
if (!Resume(201,true,0,100,100) || Resume(201,false,0,100,100) || Resume(205,true,0,100,100) ||
    Resume(201,true,1500,100,100) || Resume(201,true,0,100,101) || Resume(201,true,0,0,0))
    throw new Exception("resume checks");
var frame=(byte[])guard.GetMethod("Encode",flags)!.Invoke(null,[Enum.Parse(guard.GetNestedType("Message",flags)!,"Check"),42,3,123UL])!;
if(frame.Length!=24 || frame[0]!=0xF4 || frame[4]!=3 || BitConverter.ToInt32(frame,8)!=42 ||
    BitConverter.ToInt32(frame,12)!=3 || BitConverter.ToUInt64(frame,16)!=123UL) throw new Exception("recovery control");
Console.WriteLine("Fast recovery bindings, 12 x 5s + 12 x 10s, 180s expiry, reset and frame passed");

// Local Fika transport only. No SPT session, game or external host is used.
Type Net(string name)=>fika.GetType("Fika.Core.Networking.LiteNetLib."+name,true)!;
var manager=Net("NetManager");
var lite=manager.BaseType!;
var listener=Net("EventBasedNetListener");
guard.GetField("fast",flags)!.SetValue(null,Activator.CreateInstance(guard.GetNestedType("FastApi",flags)!,flags,null,[fika],null));
void Listen(object events,string name,Action<object[]> callback){
    var ev=listener.GetEvent(name)!;
    var type=ev.EventHandlerType!;
    var p=type.GetMethod("Invoke")!.GetParameters().Select(x=>Expression.Parameter(x.ParameterType)).ToArray();
    var body=Expression.Invoke(Expression.Constant(callback),Expression.NewArrayInit(typeof(object),
        p.Select(x=>Expression.Convert(x,typeof(object)))));
    ev.AddEventHandler(events,Expression.Lambda(type,body,p).Compile());
}
var received=new List<int>();
object Open(bool host){
    var events=Activator.CreateInstance(listener)!;
    var socket=Activator.CreateInstance(manager,events,null)!;
    lite.GetField("IPv6Enabled")!.SetValue(socket,false);
    lite.GetField("UseNativeSockets")!.SetValue(socket,false);
    lite.GetField("AutoRecycle")!.SetValue(socket,true);
    lite.GetField("DisconnectTimeout")!.SetValue(socket,host ? 195000 : 186000);
    if(host)Listen(events,"ConnectionRequestEvent",p=>Net("ConnectionRequest").GetMethod("Accept",flags|BindingFlags.DeclaredOnly)!.Invoke(p[0],null));
    Listen(events,"NetworkReceiveEvent",p=>{
        if((byte)p[2]!=0 || p[3].ToString()!="ReliableOrdered")throw new Exception("recovery delivery");
        if((bool)guard.GetMethod(host?"HostControl":"ClientControl",flags)!.Invoke(null,p)!)
            throw new Exception("recovery frame leaked into Fika dispatcher");
        var bytes=(byte[])Net("Utils.NetDataReader").GetMethod("GetRemainingBytes")!.Invoke(p[1],[false])!;
        if(bytes.Length!=24 || bytes[0]!=0xf4)throw new Exception("bad recovery frame");
        if(host)Send(p[0],bytes);
        else received.Add(BitConverter.ToInt32(bytes,8));
    });
    if(!(bool)lite.GetMethod("StartInManualMode",[typeof(IPAddress),typeof(IPAddress),typeof(int)])!
        .Invoke(socket,[IPAddress.Loopback,IPAddress.IPv6Loopback,0])!)throw new Exception("bind");
    return socket;
}
void Send(object target,byte[] data){
    var mode=Net("DeliveryMethod");
    Net("LiteNetPeer").GetMethod("Send",[typeof(byte[]),mode])!.Invoke(target,[data,Enum.Parse(mode,"ReliableOrdered")]);
}
var server=Open(true);
var guest=Open(false);
try {
    int port=(int)lite.GetProperty("LocalPort")!.GetValue(server)!;
    var clientPeer=manager.GetMethod("Connect",flags|BindingFlags.DeclaredOnly,null,[typeof(IPEndPoint),typeof(string)],null)!
        .Invoke(guest,[new IPEndPoint(IPAddress.Loopback,port),"test"])!;
    void Pump(int count,bool read=true){
        for(int i=0;i<count;i++) {
            foreach(var socket in new[]{guest,server}){
                if(read)lite.GetMethod("PollEvents")!.Invoke(socket,null);
                lite.GetMethod("ManualUpdate")!.Invoke(socket,[10f]);
            }
            Thread.Sleep(2);
        }
    }
    Pump(40);
    // Drop the first transmissions at the test socket before the listener
    // can acknowledge them. LiteNetLib must retransmit over the same peer.
    var udp=(System.Net.Sockets.Socket)lite.GetField("_udpSocketv4",flags)!.GetValue(server)!;
    var scratch=new byte[65536];
    int losses=0;
    for(int i=0;i<3;i++){
        var data=(byte[])frame.Clone();
        BitConverter.TryWriteBytes(data.AsSpan(8),i);
        Send(clientPeer,data);
        Pump(10,false);
        while(udp.Available>0) {
            udp.Receive(scratch);
            losses++;
        }
    }
    if(losses==0 || received.Count!=0)throw new Exception("loss injection");
    Pump(300);
    if(!received.SequenceEqual(new[]{0,1,2}))throw new Exception("ordered recovery "+string.Join(",",received));
    Console.WriteLine($"Fika LiteNetLib loopback: dropped {losses} datagrams, all three frames delivered once in order");
} finally {
    foreach(var socket in new[]{guest,server})lite.GetMethod("Stop",Type.EmptyTypes)!.Invoke(socket,null);
}
