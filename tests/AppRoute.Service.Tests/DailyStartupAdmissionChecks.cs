using System.Security.AccessControl;
using System.Security.Principal;
using AppRoute.Service;

internal static class DailyStartupAdmissionChecks
{
    internal static void Run()
    {
        int passed=0;void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Refuse(Action action,string name){bool refused=false;try{action();}catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException){refused=true;}Check(refused,name);}
        string scratch=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch")),root=Path.Combine(scratch,"startup-admission-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            string path=Path.Combine(root,"registration.lock"),state=Path.Combine(root,"maintenance.json");File.WriteAllBytes(path,[]);int verified=0;
            void Verify(string p,bool directory){if(!p.StartsWith(root,StringComparison.OrdinalIgnoreCase))throw new Exception("Unexpected path");verified++;}
            using(var admission=DailyStartupAdmission.Open(root,Verify))
            {
                Refuse(()=>{using var contender=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);},"same registration.lock rejects contender while broker admission is held");
                using var runtime=admission.AcquireRuntime(()=>
                {
                    Refuse(()=>{using var contender=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);},"registration exclusion remains held during runtime lease acquisition");return new RuntimeLease();
                });
                using var after=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                Check(!runtime.Disposed&&verified==4,"registration lock releases only after runtime lease exists and paths were revalidated");
            }
            using(var admission=DailyStartupAdmission.Open(root,Verify))
            {bool same=false;var original=new IOException("runtime sharing refused");try{admission.AcquireRuntime<RuntimeLease>(()=>throw original);}catch(IOException e){same=ReferenceEquals(e,original);}using var reopened=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);Check(same,"runtime acquisition failure preserves original exception and releases registration lock");}
            using(var admission=DailyStartupAdmission.Open(root,Verify))Refuse(()=>admission.AcquireRuntime<RuntimeLease>(()=>null!),"null runtime lease cannot complete admission");
            foreach(string bytes in new[]{"","{broken","{\"Schema\":\"Winflux.Daily.V3MaintenanceAdmission.v1\",\"State\":\"Maintenance\"}",new string('x',5000)})
            {File.WriteAllText(state,bytes);Refuse(()=>{using var admission=DailyStartupAdmission.Open(root,Verify);},"valid, damaged, incomplete or oversized maintenance state blocks startup without token bypass");File.Delete(state);}
            Directory.CreateDirectory(state);Refuse(()=>{using var admission=DailyStartupAdmission.Open(root,Verify);},"maintenance path occupied by directory is unknown and blocks startup");Directory.Delete(state);
            string extra=Path.Combine(root,"unknown");File.WriteAllText(extra,"");Refuse(()=>{using var admission=DailyStartupAdmission.Open(root,Verify);},"unknown lifecycle directory entry fails closed");File.Delete(extra);
            Refuse(()=>{using var admission=DailyStartupAdmission.Open(root,(_,_)=>throw new UnauthorizedAccessException());},"unverified lifecycle ACL/path cannot start broker");
            File.WriteAllText(path,"unexpected");Refuse(()=>{using var admission=DailyStartupAdmission.Open(root,Verify);},"nonempty registration lock content is refused without repair");
            File.Delete(path);Refuse(()=>{using var admission=DailyStartupAdmission.Open(root,Verify);},"missing preprovisioned registration lock refuses without initialization");Check(!File.Exists(path),"broker never creates or repairs missing gate files");
            FileSecurity Acl(string owner="S-1-5-32-544",bool protect=true,bool system=true,bool extraAce=false)
            {
                var acl=new FileSecurity();acl.SetOwner(new SecurityIdentifier(owner));acl.SetAccessRuleProtection(protect,false);
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-32-544"),FileSystemRights.FullControl,AccessControlType.Allow));
                if(system)acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-18"),FileSystemRights.FullControl,AccessControlType.Allow));
                if(extraAce)acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-1-0"),FileSystemRights.Read,AccessControlType.Allow));return acl;
            }
            DailyStartupAdmission.ValidateAcl(Acl());DailyStartupAdmission.ValidateAcl(Acl("S-1-5-18"));Check(true,"release exact SYSTEM/Administrators protected DACL and either trusted owner are accepted");
            Refuse(()=>DailyStartupAdmission.ValidateAcl(Acl(protect:false)),"unprotected DACL refused");Refuse(()=>DailyStartupAdmission.ValidateAcl(Acl(system:false)),"missing SYSTEM ACE refused");Refuse(()=>DailyStartupAdmission.ValidateAcl(Acl(extraAce:true)),"extra read-only principal is refused under exact release DACL protocol");Refuse(()=>DailyStartupAdmission.ValidateAcl(Acl("S-1-1-0")),"untrusted gate owner refused");
        }
        finally{if(!Path.GetFullPath(root).StartsWith(scratch+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();Directory.Delete(root,true);}
        Console.WriteLine($"ALL {passed} STARTUP ADMISSION CHECKS PASSED; project-local sharing, in-memory ACL and substitute runtime lease; no fixed gate/SCM/device execution.");
    }
    private sealed class RuntimeLease:IDisposable{internal bool Disposed;public void Dispose()=>Disposed=true;}
}
