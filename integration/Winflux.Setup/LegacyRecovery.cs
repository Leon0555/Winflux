// Built only by BuildLegacyRecovery.ps1. No path supplied by a user or by the
// uninstall command is ever used as a deletion target.
#if WINFLUX_LEGACY_RECOVERY
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.ServiceProcess;

namespace Winflux.Setup
{
    internal static partial class Install
    {
        const string LegacyInstallerHash="B3A3DAC105F85D0273BA9C74EBD87976F4E2E6240C356667762496385A6A5690";
        static string LegacyFile(string id)
        {
            Guid guid;
            Require(Guid.TryParseExact(id,"N",out guid) && id==guid.ToString("N"));
            return Path.Combine(PF,"WinfluxMaintenance-"+id+".exe");
        }
        static bool LegacyBinding(string owner,string sid,string manifest,string hash,string command,string file)
        {
            return owner==sid && !String.IsNullOrEmpty(sid) && manifest==ProtocolV3Manifest &&
                manifest==PackagePins.Manifest && hash==LegacyInstallerHash && command=="\""+file+"\" --uninstall";
        }
        static string LegacyRegistration(RegistryKey key,string owner)
        {
            string file=LegacyFile(key.GetValue("CacheId") as string);
            Require(LegacyBinding(owner,key.GetValue("OwnerSid") as string,key.GetValue("Manifest") as string,
                key.GetValue("CacheHash") as string,key.GetValue("UninstallString") as string,file));
            Require((string)key.GetValue("InstallLocation")==Root && (string)key.GetValue("DisplayIcon")==Desktop);
            TrustedParents(file);
            Protected(file,false,false);
            Require(Digest(file)==LegacyInstallerHash);
            return file;
        }
        static void RequireLegacyDriverStopped()
        {
            if(DriverPresent())
            using(var driver=new ServiceController("WinDivert"))
            using(var key=Registry.LocalMachine.OpenSubKey(Services+"WinDivert"))
                Require(key!=null && CanRetireDriver(driver.Status,driver.DependentServices.Length,(int)key.GetValue("Start")));
        }
        // Explicit read-only entry. No setup handoff, stop, write, repair or cleanup.
        internal static int CheckLegacy()
        {
            int stage=41;
            try
            {
                using(var who=WindowsIdentity.GetCurrent())
                {
                    string owner=who.User.Value;
                    var files=Package.Read();
                    stage=42;
                    Require(Path.GetDirectoryName(Registered(owner))==PF);
                    stage=43;
                    ValidateTree(owner,files);
                    stage=44;
                    Require(BrokerPresent() && ReadSave(owner)==null);
                    using(var svc=new ServiceController(Service)) Require(svc.DependentServices.Length==0);
                    stage=45;
                    CheckStopped(owner);
                    stage=46;
                    RequireLegacyDriverStopped();
                    return Process.GetProcessesByName("AppRoute.Desktop").Length==0 ? 0 : 31;
                }
            }
            catch { return stage; }
        }
        internal static void CheckLegacyPolicy()
        {
            string id=Guid.NewGuid().ToString("N"),file=LegacyFile(id);
            string cmd="\""+file+"\" --uninstall";
            Require(Path.GetDirectoryName(file)==PF && file!=CacheName(id));
            Require(LegacyBinding("a","a",PackagePins.Manifest,LegacyInstallerHash,cmd,file));
            Require(!LegacyBinding("a","b",PackagePins.Manifest,LegacyInstallerHash,cmd,file));
            Require(!LegacyBinding("a","a","other",LegacyInstallerHash,cmd,file));
            Require(!LegacyBinding("a","a",PackagePins.Manifest,"other",cmd,file));
            Require(!LegacyBinding("a","a",PackagePins.Manifest,LegacyInstallerHash,cmd+" extra",file));
            foreach(string bad in new[]{null,"",id+".exe",@"..\"+id})
            {
                try { LegacyFile(bad); throw new InvalidOperationException(); }
                catch(InvalidDataException) {}
            }
        }
    }
}
#endif
