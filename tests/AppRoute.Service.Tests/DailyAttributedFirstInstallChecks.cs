using AppRoute.Service;
using AppRoute.Contracts;
using System.Security.Cryptography;
using System.Text;

internal static class DailyAttributedFirstInstallChecks
{
    internal static void Run()
    {
        int passed=0;
        void Check(bool value,string name){if(!value)throw new Exception("FAILED "+name);passed++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name){bool refused=false;try{action();}catch(Exception e)when(e is InvalidDataException or IOException or UnauthorizedAccessException){refused=true;}Check(refused,name);}
        const string owner="S-1-5-21-101-202-303-1001";
        string hash=new('A',64),root=Path.Combine(Path.GetTempPath(),"WinfluxFirstInstall-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        void Verify(string path,bool directory){if(directory?!Directory.Exists(path):!File.Exists(path))throw new IOException("Absent fixture object.");}
        DailyStore Open()=>DailyAttributedFirstInstall.OpenProtected(root,owner,hash,Verify);
        string marker=Path.Combine(root,DailyAttributedFirstInstall.MarkerName),database=Path.Combine(root,"experiment.db");
        void Mark(string value)=>File.WriteAllBytes(marker,Encoding.ASCII.GetBytes(value));
        try
        {
            Reject(()=>Open(),"missing database without marker is not reconstructed");
            Check(!File.Exists(database),"refusal leaves absent database absent");
            foreach(string bad in new[]{new string('B',64),new string('a',64),hash+"\n",hash[..63]})
            {
                Mark(bad);Reject(()=>Open(),"incorrect digest/case/length/newline refused");
                Check(File.Exists(marker)&&!File.Exists(database),"bad marker preserved without database creation");
            }
            Mark(hash);string extra=Path.Combine(root,"unknown");Directory.CreateDirectory(extra);
            Reject(()=>Open(),"unknown subdirectory prevents first initialization");Directory.Delete(extra);
            File.WriteAllText(extra,"retained");Reject(()=>Open(),"unknown file prevents first initialization");File.Delete(extra);
            Reject(()=>DailyAttributedFirstInstall.OpenProtected(root,owner,hash,(path,dir)=>{Verify(path,dir);if(path==marker)throw new UnauthorizedAccessException();}),"marker protection failure prevents initialization");
            var store=Open();var state=store.Read();
            Check(state.State==ExperimentalRunState.Stopped&&state.SavedRevision==0&&state.SavedConfiguration is null,"real SQLite fresh store independently reads stopped empty configuration");
            Check(!File.Exists(marker)&&File.Exists(database),"successful closed readback consumes first-install marker");
            byte[] original=SHA256.HashData(File.ReadAllBytes(database));
            Open();Check(SHA256.HashData(File.ReadAllBytes(database)).SequenceEqual(original),"ordinary restart reads existing store without byte changes");
            Mark(hash);Reject(()=>Open(),"marker plus existing valid database is refused");
            Check(SHA256.HashData(File.ReadAllBytes(database)).SequenceEqual(original)&&File.Exists(marker),"mixed authorization cannot overwrite existing data or consume marker");
            File.Delete(marker);
            Reject(()=>DailyAttributedFirstInstall.OpenProtected(root,"S-1-5-21-999-202-303-1001",hash,Verify),"existing store owner mismatch refused");
            File.Delete(database);Reject(()=>Open(),"database lost after marker consumption cannot be rebuilt");
            Mark(hash);
            Reject(()=>DailyAttributedFirstInstall.OpenProtected(root,owner,hash,(path,dir)=>{Verify(path,dir);if(path==database)throw new UnauthorizedAccessException();}),"postcreation protection failure returns no store");
            Check(File.Exists(database)&&File.Exists(marker),"partial creation retains database and marker for explicit recovery");
            Reject(()=>Open(),"partial state is never silently retried or overwritten");

            const string image="fixed installed service command";
            void Config(uint start,bool attributed,uint expected=3,uint type=16,string account="LocalSystem",string? actualImage=null)=>BrokerWindowsServices.ValidateConfiguration(type,start,actualImage??image,account,type,image,"LocalSystem",expected,attributed);
            Config(2,true);Config(3,true);Check(true,"attributed SYSTEM broker accepts Automatic 2 and Manual 3");
            Reject(()=>Config(2,false),"default D74 rejects Automatic");
            Config(3,false);Config(4,false,4);Check(true,"default exact Manual and Disabled observations preserved");
            foreach(uint invalid in new uint[]{0,1,4,5})Reject(()=>Config(invalid,true),"attributed startup rejects boot/system/disabled/unknown type");
            Reject(()=>Config(2,true,type:1),"automatic cannot authorize driver objects");
            Reject(()=>Config(2,true,account:"other"),"automatic retains exact SYSTEM identity");
            Reject(()=>Config(2,true,actualImage:"different"),"automatic retains exact installed command");
            Reject(()=>Config(2,true,expected:4),"automatic cannot weaken Disabled maintenance proof");
            Reject(()=>Config(2,false,expected:2),"default API cannot request Automatic as an exact legacy mode");
            Console.WriteLine($"ALL {passed} ATTRIBUTED FIRST INSTALL CHECKS PASSED; real temporary SQLite, injected filesystem protection; pure SCM policy, no SCM/device/network execution.");
        }
        finally{Directory.Delete(root,true);}
    }
}
