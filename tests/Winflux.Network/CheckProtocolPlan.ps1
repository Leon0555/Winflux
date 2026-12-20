param([Parameter(Mandatory)][string]$ServiceDll)
$ErrorActionPreference='Stop'
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ServiceDll).Path)
$type=$assembly.GetType('AppRoute.Service.ProtocolBlockPlan',$true)
$flags=[Reflection.BindingFlags]'Instance,NonPublic'
$ctor=$type.GetConstructors($flags)[0]
$seen=0
foreach($action in 'Direct','Block','Proxy'){
    $app=[AppRoute.Service.DriverApplicationId]::FromNativeBlob([Text.Encoding]::Unicode.GetBytes("\device\disk\one.exe" + [char]0))
    $rule=[AppRoute.Service.ExperimentalDriverRule]::new($action,$app)
    $other=if($action -eq 'Direct'){'Block'}else{'Direct'}
    $shadow=[AppRoute.Service.ExperimentalDriverRule]::new($other,$app)
    [byte[]]$owner=[byte[]]::new(28)
    ([Security.Principal.SecurityIdentifier]'S-1-5-21-11-12-13-1001').GetBinaryForm($owner,0)
    $policy=[AppRoute.Service.ExperimentalDriverPolicy]::new($owner,[AppRoute.Service.ExperimentalDriverRule[]]@($rule,$shadow),$null)
    $plan=$ctor.Invoke(@($policy))
    $owner[0]=0
    $sid=$type.GetProperty('OwnerSid',$flags).GetValue($plan)
    if([Security.Principal.SecurityIdentifier]::new($sid,0).Value -ne 'S-1-5-21-11-12-13-1001'){throw 'Owner binding'}
    $clauses=$type.GetProperty('Clauses',$flags).GetValue($plan)
    $restricted=$action -ne 'Direct'
    if($clauses.Count -ne (2 * [int]$restricted)){throw "Incorrect clause count for $action"}
    foreach($family in 'InterNetwork','InterNetworkV6'){
        $matchesForFamily=@($clauses|Where-Object {$_.Family -eq $family -and $_.NtPath -ceq $app.NtPath})
        if($matchesForFamily.Count -ne [int]$restricted){throw 'Incorrect image or family'}
        foreach($protocol in 6,17,1,58){
            $block=$matchesForFamily.Count -gt 0 -and ($protocol -ne 6 -or !$matchesForFamily[0].NonTcpOnly)
            $expected=$restricted -and ($protocol -ne 6 -or $family -eq 'InterNetworkV6')
            if($block -ne $expected){throw "$action $family $protocol"}
            $seen++
        }
    }
}
"PASS $seen supplemental protocol cases, SID copy and first match. Offline plan only."
