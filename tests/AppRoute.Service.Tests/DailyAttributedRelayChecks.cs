using System.Net;
using System.Net.Sockets;
using System.Text;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class DailyAttributedRelayChecks
{
    internal static async Task RunAsync()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool refused=false;try{action();}catch(InvalidDataException){refused=true;}Check(refused,name);}
        Guid run=Guid.NewGuid(),instance=Guid.NewGuid();var maps=new RoutePublications(run,instance);var io=new ForbiddenIo();int tracked=0;
        var upstream=new DailyUpstream{Id=Guid.NewGuid(),Name="A",Kind=ExperimentalProxyKind.HttpConnect,Ipv4="192.0.2.10",Port=8080};
        var configuration=new DailyConfiguration{SchemaVersion=3,Upstreams=[upstream],Rules=[new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\a.exe",Enabled=true,Action=ExperimentalAction.Proxy,UpstreamId=upstream.Id},new(){Id=Guid.NewGuid(),Executable=@"C:\Apps\direct.exe",Enabled=true,Action=ExperimentalAction.Direct,UpstreamId=null}],Acknowledge=new(){UnmatchedDirect=true,LoopbackExempt=true,MatchedNonTcpBlocked=true,ProxyIpv6Blocked=true,PrivateBypassNotImplemented=true}};
        var app=DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\fixture.exe"+'\0'));
        var owner=new System.Security.Principal.SecurityIdentifier("S-1-5-21-101-202-303-1001");byte[] sid=new byte[owner.BinaryLength];owner.GetBinaryForm(sid,0);
        var first=maps.Prepare(configuration,sid,new(77,88,12345,0),1,1,_=>app);maps.Published(first);
        var relay=new RoutingTcpRelay(maps,run,instance,io,_=>tracked++);
        var original=new IPEndPoint(IPAddress.Parse("1.1.1.1"),443);var context=new DailyRedirectContext(first.Token,1,0,new(1,77,original));
        var frozen=relay.ResolveAttributed(context);
        Check(frozen.Route.Upstream.Id==upstream.Id&&frozen.Context.Destination.Destination.Equals(original),"public IPv4 TCP443 target and original frozen upstream are accepted without connecting");
        original.Port=80;Check(frozen.Context.Destination.Destination.Port==443,"single attribution snapshot copies mutable endpoint before asynchronous use");
        var second=maps.Prepare(configuration with{Upstreams=[upstream with{Kind=ExperimentalProxyKind.Socks5,Port=1080}]},sid,new(77,88,12345,0),2,2,_=>app);maps.Published(second);
        Check(relay.ResolveAttributed(context).Route.Upstream.Port==8080&&relay.ResolveAttributed(context with{Token=second.Token,Revision=2,Destination=context.Destination with{Revision=2}}).Route.Upstream is{Port:1080,Kind:ExperimentalProxyKind.Socks5},"old and new publication attribution retain distinct original connector choices");
        foreach(var invalid in new[]{context with{Token=Guid.NewGuid()},context with{Revision=2},context with{Ordinal=99},context with{Ordinal=1},context with{Destination=context.Destination with{AttributionProcessId=0}},context with{Revision=0,Destination=context.Destination with{Revision=0}}})
            Reject(()=>relay.ResolveAttributed(invalid),"unknown publication, mixed revision, invalid/non-Proxy ordinal or missing attribution is rejected");
        foreach(string address in new[]{"0.1.2.3","127.0.0.1","224.0.0.1","255.255.255.255","::1","::ffff:1.1.1.1"})
            Reject(()=>relay.ResolveAttributed(context with{Destination=context.Destination with{Destination=new(IPAddress.Parse(address),443)}}),"invalid, exempt or non-IPv4 original target refused");
        Reject(()=>relay.ResolveAttributed(context with{Destination=context.Destination with{Destination=new(IPAddress.Parse("1.1.1.1"),0)}}),"zero original target port refused");
        Reject(()=>new RoutingTcpRelay(maps,Guid.NewGuid(),instance,io).ResolveAttributed(context),"foreign run cannot use a known publication");
        Reject(()=>new RoutingTcpRelay(maps,run,Guid.NewGuid(),io).ResolveAttributed(context),"foreign instance cannot use a known publication");
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        var settings=new ExperimentalRelaySettings{ExplicitlyEnabled=true,Revision=1,Upstream=new(){Id=upstream.Id,Name="A",Kind=ProxyKind.HttpConnect,Host=upstream.Ipv4,Port=upstream.Port},ResolveDailyEndpoint=true};
        var cancelledSocket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);bool cancelled=false;
        try{await new ExperimentalTcpRelay(settings,io,_=>tracked++).RelayAttributedAsync(cancelledSocket,cancel.Token,context.Destination);}catch(OperationCanceledException){cancelled=true;}
        Check(cancelled&&cancelledSocket.SafeHandle.IsClosed,"already-cancelled lifetime disposes ownership before connector or metadata I/O");
        foreach(var socket in new[]{new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp),new Socket(AddressFamily.InterNetworkV6,SocketType.Stream,ProtocolType.Tcp),new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp)})
        {
            bool refused=false;try{await relay.RelayAttributedAsync(socket,context,cancel.Token);}catch(InvalidDataException){refused=true;}
            Check(refused&&socket.SafeHandle.IsClosed,"unconnected/non-IPv4/non-TCP socket is refused and disposed");
        }
        maps.EndRun();Reject(()=>relay.ResolveAttributed(context),"ended run cannot relay retained attribution");
        Check(io.Calls==0&&tracked==0,"validation and cancellation do not fabricate/query/set WFP records or start outbound tracking");
        Console.WriteLine($"ALL {passed} ATTRIBUTED RELAY CHECKS PASSED; pure publication/metadata and unconnected sockets only; no bind/connect/DNS/device/network.");
    }
    private sealed class ForbiddenIo:IRedirectSocketIo
    {
        internal int Calls;
        public int Query(Socket socket,int code,byte[] output){Calls++;throw new Exception("Unexpected WFP query");}
        public int Set(Socket socket,int code,byte[] input){Calls++;throw new Exception("Unexpected WFP records");}
    }
}
