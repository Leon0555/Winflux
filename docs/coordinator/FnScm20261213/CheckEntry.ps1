param([Parameter(Mandatory)][string]$Directory,[string]$Result)
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath $Directory).Path
$dll=Join-Path $root 'AppRoute.Service.dll'
$assembly=[Reflection.Assembly]::LoadFrom($dll)
$bridge=$assembly.GetType('AppRoute.Service.AttributedBridge',$true)
$tuple=$bridge.GetNestedType('Tuple4','NonPublic')
$decoder=$tuple.GetMethod('FromSocket',[Reflection.BindingFlags]'Static,NonPublic')
$packetDecoder=$tuple.GetMethod('FromPacket',[Reflection.BindingFlags]'Static,NonPublic')
$bytes=[IO.File]::ReadAllBytes($dll)
$ascii=[Text.Encoding]::ASCII.GetString($bytes)
$unicode=[Text.Encoding]::Unicode.GetString($bytes)+[Text.Encoding]::Unicode.GetString($bytes,1,$bytes.Length-1)
foreach($marker in 'FnControl','FnUiTest','ScmProbe','FnRuntime','FnAppA','WF-LAB-VM','scm-trace.log','192.0.2.88','192.0.2.32','203.0.113.154','198.51.100.243'){
    if($ascii.Contains($marker) -or $unicode.Contains($marker)){throw "Fixture in service: $marker"}
}
if($assembly.GetReferencedAssemblies().Name -contains 'PresentationFramework'){throw 'Desktop dependency in service'}
function Read-Tuple([string]$LocalIP,[string]$RemoteIP,[uint16]$SourcePort,[uint16]$DestPort){
    [byte[]]$addr=New-Object byte[] 80
    [byte[]]$frame=New-Object byte[] 40
    [byte[]]$ip=([ipaddress]$LocalIP).GetAddressBytes()
    [byte[]]$peer=([ipaddress]$RemoteIP).GetAddressBytes()
    $ip.CopyTo($frame,12)
    $peer.CopyTo($frame,16)
    [Array]::Reverse($ip)
    [Array]::Reverse($peer)
    $ip.CopyTo($addr,36)
    $peer.CopyTo($addr,52)
    [BitConverter]::GetBytes($SourcePort).CopyTo($addr,68)
    [BitConverter]::GetBytes($DestPort).CopyTo($addr,70)
    $frame[20]=$addr[69]
    $frame[21]=$addr[68]
    $frame[22]=$addr[71]
    $frame[23]=$addr[70]
    $socket=$decoder.Invoke($null,@(,$addr))
    $packet=$packetDecoder.Invoke($null,@($frame,20))
    if(!$socket.Equals($packet) -or $packet.Peer().ToString() -ne "$RemoteIP`:$DestPort"){throw 'Tuple decoding mismatch'}
    return $packet
}
$keys=@(
    Read-Tuple 192.0.2.1 198.51.100.1 55123 8080
    Read-Tuple 192.0.2.2 198.51.100.1 55123 8080
    Read-Tuple 192.0.2.1 198.51.100.2 55123 8080
    Read-Tuple 192.0.2.1 198.51.100.1 55124 8080
    Read-Tuple 192.0.2.1 198.51.100.1 55123 65535
)
for($i=0;$i -lt $keys.Count;$i++){for($j=0;$j -lt $i;$j++){if($keys[$i].Equals($keys[$j])){throw 'TCP tuple collision'}}}
'PASS service separation and 5 TCP tuples (offline, no driver)'

if(!$Result){return}
$report=Get-Content -LiteralPath $Result -Raw | ConvertFrom-Json
$lines=$report.traffic
if((Get-FileHash $dll).Hash -cne $report.hash.dll -or $report.proof -cnotcontains "AppRoute.Service.dll $($report.hash.dll)"){throw 'Wrong service build'}
foreach($required in 'OBSERVER ready','Result=0 State=Ready Observer=0','WPF PASS','STOP closed=2',
    'PIPE proxyRecords=10 confirmed=10','RECENT availability=Available count=10 through=10',
    'STATE value=Stopped saved=7 active= phase=None reason=daily_stopped'){
    if($lines -cnotcontains $required){throw "Missing $required"}
}
function Read-One([string]$Pattern){
    $found=@($lines -cmatch $Pattern)
    if($found.Count -ne 1){throw "Expected one match for $Pattern"}
    $null=$found[0] -cmatch $Pattern
    return $Matches[1]
}
$revision=Read-One '^MIXED (revision=7 digest=[0-9A-F]{64})$'
if($report.restart -cnotcontains "SCM_RESTART retained=3 $revision"){throw 'Restart mismatch'}
foreach($app in 'FnAppA','FnAppB'){$null=Read-One "^KEEP app=$app ack (\d+)$"}
$lan='192.0.2.88:7890'
$a='203.0.113.154:443'
$b='198.51.100.243:443'
$ports=@{}
foreach($peer in $a,$b,$lan){
    $ports[$peer]=(Read-One "^EGRESS_SYN peer=$([regex]::Escape($peer)) ports=([\d,]+)$").Split(',')
}
if($ports[$a].Count -ne 6 -or $ports[$b].Count -ne 2 -or $ports[$lan].Count -ne 5){throw 'Unexpected egress counts'}
foreach($peer in $a,$b){
    foreach($route in 'Direct','SOCKS','HTTP'){
        $port=Read-One "^CURL pid=\d+ local=(\d+) peer=$([regex]::Escape($peer)) status=200 proxy=$route$"
        if(($ports[$peer] -contains $port) -ne ($route -eq 'Direct')){throw "Wrong curl route $peer $route"}
    }
}
if($ports[$a] -notcontains (Read-One '^DIRECT pid=\d+ ack (\d+)$')){throw 'Missing unmatched direct'}
if($ports[$a] -contains (Read-One '^BLOCKED pid=\d+ local=(\d+)$') -or
    $ports[$lan] -contains (Read-One "^BLOCKED_LAN pid=\d+ local=(\d+) peer=$([regex]::Escape($lan))$") -or
    $ports[$lan] -contains (Read-One "^LAN_APP pid=\d+ local=(\d+) peer=$([regex]::Escape($lan)) status=200$")){throw 'Unexpected direct SYN'}
'PASS service hash, six curl routes, unmatched direct, blocks, old sessions, records, stop and restart'
