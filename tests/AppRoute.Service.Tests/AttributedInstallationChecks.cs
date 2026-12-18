using AppRoute.Service;

internal static class AttributedInstallationChecks
{
    internal static void Run()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool refused=false;try{action();}catch(Exception error)when(error is InvalidDataException or ArgumentException){refused=true;}Check(refused,name);}
        const string owner="S-1-5-21-101-202-303-1001";
        var legacy=new BrokerInstallConfiguration("Winflux.Experimental.Install.v1",owner,new('A',64),new('B',64),"driver/AppRoute.sys");
        var attributed=legacy with{Schema="Winflux.Attributed.Install.v1",DriverImageRelativePath="WinDivert64.sys"};
        BrokerInstallation.ValidateConfiguration(legacy);BrokerInstallation.ValidateConfiguration(attributed,true);
        Check(true,"explicit attributed schema/path and default legacy schema/path retain independent pairings");
        Reject(()=>BrokerInstallation.ValidateConfiguration(attributed),"default loader refuses attributed schema/path without explicit compiled selection");
        Reject(()=>BrokerInstallation.ValidateConfiguration(legacy,true),"attributed factory branch never falls back to legacy schema/path");
        foreach(var invalid in new[]{attributed with{Schema=legacy.Schema},attributed with{Schema="other"},attributed with{DriverImageRelativePath=legacy.DriverImageRelativePath},attributed with{DriverImageRelativePath=@"driver\WinDivert64.sys"},attributed with{DriverImageRelativePath="./WinDivert64.sys"},attributed with{DriverImageRelativePath=@"C:\Other\WinDivert64.sys"},attributed with{DriverImageRelativePath="windivert64.sys"},attributed with{OwnerSid="S-1-5-18"},attributed with{ManifestSha256="bad"},attributed with{InstallMarkerSha256="bad"}})
            Reject(()=>BrokerInstallation.ValidateConfiguration(invalid,true),"wrong schema/path, nonindividual SID or damaged installation hash refused");
        Dictionary<string,string> Pair()=>new(StringComparer.Ordinal){["WinDivert.dll"]="C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2",["WinDivert64.sys"]="8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2"};
        BrokerInstallation.ValidateAttributedPayloads(Pair());Check(true,"manifest contains both root original payloads with exact fixed digests");
        foreach(string name in new[]{"WinDivert.dll","WinDivert64.sys"})
        {
            var missing=Pair();missing.Remove(name);Reject(()=>BrokerInstallation.ValidateAttributedPayloads(missing),"missing required root payload refused");
            var altered=Pair();altered[name]=new string('0',64);Reject(()=>BrokerInstallation.ValidateAttributedPayloads(altered),"modified payload cannot be accepted by a self-consistent new manifest hash");
            var nested=Pair();nested["sub/"+name]=nested[name];nested.Remove(name);Reject(()=>BrokerInstallation.ValidateAttributedPayloads(nested),"subdirectory payload does not satisfy root pairing");
            var cased=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);foreach(var pair in Pair())cased[pair.Key==name?name.ToLowerInvariant():pair.Key]=pair.Value;
            Reject(()=>BrokerInstallation.ValidateAttributedPayloads(cased),"case-insensitive input dictionary cannot silently widen exact manifest names");
        }
        var lower=Pair();foreach(var key in lower.Keys.ToArray())lower[key]=lower[key].ToLowerInvariant();BrokerInstallation.ValidateAttributedPayloads(lower);Check(true,"hex text casing does not change exact digest identity");
        int factories=0;
        Reject(()=>ExperimentalBrokerScm.Run("unused",false,(_,_,_)=>{factories++;throw new Exception("must not invoke");}),"non-daily factory refused before SCM dispatcher, installation or factory invocation");
        Check(factories==0,"disallowed factory has no side effects");
        Console.WriteLine($"ALL {passed} ATTRIBUTED INSTALLATION CHECKS PASSED; pure pairing policy and pre-SCM guard only; no SYSTEM/path/ACL/SCM/device/network execution.");
    }
}
