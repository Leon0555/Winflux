using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;

namespace Winflux.Setup
{
    internal static partial class Install
    {
        const string CurrentVersion = PackagePins.Version;
        const string WpfManifest = "F9D51C4F87F71FD0BB696EC35A2C353404526C03A07F85E61FD88601B626FA9F";
        const string WpfPackage = "9180D411B3AC6E28F1ED340F4E01B353D03AE70D6C64DCC31D5BF96E55586A6A";
        const string WpfFallback = "93AE7D49511CDBD55091E82B0D83DCF64A74B64EA2A62915869811A056BFC7DD";
        const string AstryxManifest = "C77353D7E3B5A4D7D278ECCF6D096C3FBDEF3AF78CE53AB37A6DFB03E488D144";
        const string AstryxPackage = "D5184B2B7BF9A14F70F0EDBA94C1557D19DCCD0469B8BCD01E81F7102861F5AB";
        const string AstryxR2Package = "1CEC618EA5222C0C7B56DB244D35CF163CD4E4C7A8A4C67BEDA958529BD5C86F";
        const string Dec18R1Manifest = "4D5FE83A4E7B26809B12B292DA8F7F98C31CE467A5FB807FECBD9EE9E41EFDB0";
        const string Dec18R1Package = "C01A3E6321B0066D31F7EE3DD995B2D8066BBDF2305829AE6CA080BE79E2D196";
        const string Dec18R2Manifest = "DFCD9ACDA3DBF07BF3F9F047887FB10E2DD2BB0EC201193C55C355AF3FD9F864";
        const string Dec18R2Package = "D56DB2F773358E18D3CBA8B4B0C92D9E5CDFABD395D28A9D3FDC9E54A84E17B5";
        const string Dec18R3Manifest = "A632B80969FA7629BCF97D854C9FC4845D7D504A0E8671A149D2C93E78972493";
        const string Dec18R3Package = "C4F47E898635023B68BE5EE1594FA535F69375242AA414EF38E1EB70FD37B13D";
        const string Dec18R4Manifest = "DE8EAA5464D71AA795C14E9EA365E2E0C1424684D1F8CE5679557DBEE06D81D1";
        const string Dec18R4Package = "A72B7946A42D8F39822C4427ED7055AD28A5364CB3B3680AA2310523188EF70F";
        // The two RC1 distributions share a build number but have distinct payloads.
        const string Rc1Manifest = "57C3FE3E7D28AECCDA9ADFB3640F780FC28912616BA431B38ED897675BBEC0A5";
        const string Rc1Package = "DB2095EEF30BE3BDBFBF92F95A84F2A15924BE329E3927AB496E25E47E556065";
        const string Rc1LocalManifest = "0FA1BFDADF45FA156F0AB7AA579EC7D4651DCA59E8128E6799C63479CDF616D0";
        const string Rc1LocalPackage = "658B2E656DAD6A20BC1A93DB5EA53C2FCE37AFE5A3D0CFAA790122F91D14EA06";
        const string Rc2PreviewManifest = "1DBB43411926341EC6D2B12633BD5269503901CC4410C5A3B48C621B0F84FF52";
        const string Rc2PreviewPackage = "6B209E32553A6D73BC12FEDFDE9D18999186F0CF458B8F13E58706ECA087D370";

        const string Rc2Manifest = "5EDDB9F12765A257D3C6B5911B4501D5A74367E9AFD4EF4158985B4ABA63AFA9";
        const string Rc2Package = "713341787D01EFF98EA8A9A2C0F24F9473A3E1B95172BAFD8AEA98F6261BDC8E";
        const string Rc3Manifest = "03AAEF22D2FAA116E835664E2895C3879B61788EF32D603A2BE7672823963CBF";
        const string Rc3Package = "E9639C56CFF7E32083C016AEEB4C05B59659137445CF5E6AC8166293F1B2186E";
        const string Rc4Manifest = "4E16E9949BDBEDD8B77B584674EE73D1070CB19FA068BAA60A062F158508F56E";
        const string Rc4Package = "A5D2AC1906736E97331A882F575D3F291FF7FB79728F85A99FCBBFD7CDF5A007";
        const string Rc5FirstManifest = "CB4D5D3101F3F0677BAB0F4FFFB2C6EE378DAD0D3929B2FCA348E8540972F89E";
        const string Rc5FirstPackage = "D071111F89E3BB0CDD1A7B5C67DF621FF0D30414204CB7BB307E89F21215E1BE";

        const string Rc5FixManifest = "D1C19669BA4D6FF10EAAAD02F77C2A6E444F5BE78DC610C2442FF022469CC786";
        const string Rc5FixPackage = "59761FE260D3CEE40C515D090997F02CBD3E3741D2C2387D614B99227DF11DAA";

        const string Rc6Manifest = "1B898FF8094DC5C19C073A7DB946CB55E725594A38180987EE9EA136EACD2B54";
        const string Rc6Package = "E8CE25CB9AFFC4F393D4CD08C9955D7B30F82FF5009018F9378FBAD0D6607ABE";

        // Bind each supported predecessor to both its complete payload and its cached installer.
        // A saved configuration receipt alone is not authority to overwrite an installation.
        static bool CanUpgrade(string manifest, string cache)
        {
            return (manifest == WpfManifest && (cache == WpfPackage || cache == WpfFallback)) ||
                (manifest == AstryxManifest && (cache == AstryxPackage || cache == AstryxR2Package)) ||
                (manifest == Dec18R1Manifest && cache == Dec18R1Package) ||
                (manifest == Dec18R2Manifest && cache == Dec18R2Package) ||
                (manifest == Dec18R3Manifest && cache == Dec18R3Package) ||
                (manifest == Dec18R4Manifest && cache == Dec18R4Package) ||
                (manifest == Rc1Manifest && cache == Rc1Package) ||
                (manifest == Rc1LocalManifest && cache == Rc1LocalPackage) ||
                (manifest == Rc2PreviewManifest && cache == Rc2PreviewPackage) ||
                (manifest == Rc2Manifest && cache == Rc2Package) ||
                (manifest == Rc3Manifest && cache == Rc3Package) ||
                (manifest == Rc4Manifest && cache == Rc4Package) ||
                (manifest == Rc5FirstManifest && cache == Rc5FirstPackage) ||
                (manifest == Rc5FixManifest && cache == Rc5FixPackage) ||
                (manifest == Rc6Manifest && cache == Rc6Package);
        }
        static void CheckUpgradePolicy()
        {
            Require(CanUpgrade(Rc6Manifest, Rc6Package) && !CanUpgrade(Rc6Manifest, Rc5FixPackage) &&
                !CanUpgrade(Rc5FixManifest, Rc6Package) && !CanUpgrade(Rc6Manifest, new string('0', 64)) &&
                CanUpgrade(Rc5FixManifest, Rc5FixPackage) && !CanUpgrade(Rc5FirstManifest, Rc5FixPackage) &&
                CanUpgrade(WpfManifest, WpfPackage) && CanUpgrade(AstryxManifest, AstryxPackage) &&
                CanUpgrade(AstryxManifest, AstryxR2Package) && CanUpgrade(WpfManifest, WpfFallback) &&
                CanUpgrade(Dec18R1Manifest, Dec18R1Package) &&
                CanUpgrade(Dec18R2Manifest, Dec18R2Package) &&
                CanUpgrade(Dec18R3Manifest, Dec18R3Package) &&
                CanUpgrade(Dec18R4Manifest, Dec18R4Package) &&
                CanUpgrade(Rc1Manifest, Rc1Package) && CanUpgrade(Rc1LocalManifest, Rc1LocalPackage) &&
                CanUpgrade(Rc2PreviewManifest, Rc2PreviewPackage) && CanUpgrade(Rc2Manifest, Rc2Package) &&
                CanUpgrade(Rc3Manifest, Rc3Package) && !CanUpgrade(Rc3Manifest, Rc2Package) &&
                CanUpgrade(Rc4Manifest, Rc4Package) && !CanUpgrade(Rc4Manifest, Rc3Package) &&
                CanUpgrade(Rc5FirstManifest, Rc5FirstPackage) && !CanUpgrade(Rc5FirstManifest, Rc4Package) &&
                !CanUpgrade(Rc4Manifest, Rc5FirstPackage) && !CanUpgrade(Rc5FirstManifest, new string('0', 64)) &&
                !CanUpgrade(Rc3Manifest, Rc4Package) && !CanUpgrade(Rc4Manifest, new string('0', 64)) &&
                !CanUpgrade(Rc2Manifest, Rc3Package) && !CanUpgrade(Rc3Manifest, new string('0', 64)) &&
                !CanUpgrade(Rc2PreviewManifest, Rc2Package) && !CanUpgrade(Rc2Manifest, Rc2PreviewPackage) &&
                !CanUpgrade(Rc2Manifest, new string('0', 64)) &&
                !CanUpgrade(Rc2PreviewManifest, Rc1Package) && !CanUpgrade(Rc1LocalManifest, Rc2PreviewPackage) &&
                !CanUpgrade(Rc1Manifest, Rc1LocalPackage) && !CanUpgrade(Rc1LocalManifest, Rc1Package) &&
                !CanUpgrade(Rc1Manifest, Dec18R4Package) && !CanUpgrade(Dec18R4Manifest, Rc1Package) &&
                !CanUpgrade(Dec18R4Manifest, Dec18R3Package) && !CanUpgrade(Dec18R3Manifest, Dec18R4Package) &&
                !CanUpgrade(Dec18R4Manifest, new string('0', 64)) &&
                !CanUpgrade(Dec18R3Manifest, Dec18R2Package) && !CanUpgrade(Dec18R2Manifest, Dec18R3Package) &&
                !CanUpgrade(Dec18R3Manifest, new string('0', 64)) &&
                !CanUpgrade(Dec18R1Manifest, Dec18R2Package) && !CanUpgrade(Dec18R2Manifest, Dec18R1Package) &&
                !CanUpgrade(Dec18R2Manifest, new string('0', 64)) &&
                !CanUpgrade(AstryxManifest, Dec18R1Package) && !CanUpgrade(Dec18R1Manifest, AstryxR2Package) &&
                !CanUpgrade(Dec18R1Manifest, new string('0', 64)) &&
                !CanUpgrade(WpfManifest, AstryxPackage) && !CanUpgrade(WpfManifest, AstryxR2Package) &&
                !CanUpgrade(AstryxManifest, WpfPackage) && !CanUpgrade(AstryxManifest, new string('0', 64)));
            var state = new Dictionary<string, object> { { "state", "Stopped" }, { "applyPhase", "None" } };
            Require(Inactive(state));
            state["applyOperationId"] = "pending";
            Require(!Inactive(state));
            state["applyOperationId"] = null;
            state["state"] = "Running";
            Require(!Inactive(state));
        }
        internal static bool DesktopOpen()
        {
            var processes = Process.GetProcessesByName("AppRoute.Desktop");
            foreach (var process in processes)
                process.Dispose();
            return processes.Length != 0;
        }
        // A launcher hint only. The worker still validates the entire installation and its owner.
        internal static bool MayBeCurrent()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(Apps))
                    return key != null && (string)key.GetValue("Manifest") == PackagePins.Manifest &&
                        (string)key.GetValue("CacheHash") == Digest(Setup);
            }
            catch
            {
                return false;
            }
        }
        static FileStream LockRegistration()
        {
            Inventory(Gate, new[] { "registration.lock" }, true);
            var guard = File.Open(Path.Combine(Gate, "registration.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (guard.Length == 0)
                return guard;
            guard.Dispose();
            throw new InvalidDataException();
        }
        static void CheckServices()
        {
            using (var keys = Registry.LocalMachine.OpenSubKey(Services.TrimEnd('\\')))
                Require(!keys.GetSubKeyNames().Any(n => Conflict(n) && n != Service && n != "WinDivert"));
            Require(BrokerPresent());
            DriverPresent(); // Absent or owned by this installation. Never unload or re-register it.
        }

        // The registered uninstaller stays at its original, protected location.
        sealed class Change
        {
            internal readonly string Path, Before, After, Backup, Staged;
            internal Change(string path, string before, string after, string dir)
            {
                Path = path;
                Before = before;
                After = after;
                string name = System.IO.Path.GetFileName(path);
                Backup = System.IO.Path.Combine(dir, "old-" + name);
                Staged = System.IO.Path.Combine(dir, "new-" + name);
            }
            internal void Stage(Stream input)
            {
                if (Before != null)
                    using (var old = File.OpenRead(Path))
                        Write(Backup, old, Public, Before);
                if (After != null)
                    Write(Staged, input, Public, After);
            }
            internal void Clean()
            {
                File.Delete(Staged);
                File.Delete(Backup);
                File.Delete(Staged + ".displaced");
                File.Delete(Backup + ".displaced");
            }
            internal void Apply(bool reverse)
            {
                string source = reverse ? Backup : Staged;
                string expected = reverse ? After : Before, desired = reverse ? Before : After;
                string current = null;
                if (File.Exists(Path))
                {
                    Protected(Path, false, false);
                    current = Digest(Path);
                }
                else
                    Require(!Directory.Exists(Path));
                if (current == desired)
                    return; // A failed switch may have changed just a prefix.
                Require(current == expected || (reverse && current == null));
                if (desired == null)
                {
                    File.Delete(Path);
                    return;
                }
                Protected(source, false, false);
                Require(Digest(source) == desired);
                if (current == null)
                    File.Move(source, Path);
                else
                {
                    // A mapped image can leave a ~RF temporary copy beside the destination.
                    // Keep that file in our private work area on both install and rollback.
                    string displaced = source + ".displaced";
                    Require(!File.Exists(displaced) && !Directory.Exists(displaced));
                    File.Replace(source, Path, displaced);
                }
            }
        }

        sealed class UpgradeSession
        {
            readonly string owner;
            readonly Dictionary<string, string> next;
            readonly bool oldSplit = Split;
            readonly NewLayout layout = new NewLayout();
            readonly DirectoryLease priorLease = new DirectoryLease();
            readonly bool reuseClient = Split && !Same(Previous, DefaultRoot) && Same(Previous, Target);
            readonly List<Change> clientChanges = new List<Change>();
            string clientWork;
            Change replacement;
            bool moved, redirected;
            string oldTree;
            readonly string work = Path.Combine(PF, "WinfluxUpgrade-" + Guid.NewGuid().ToString("N"));
            Dictionary<string, string> prior;
            string cache, oldHash, newHash, oldVersion, dbHash, saved;
            bool created, wasRunning, stopping, editing, registered, started;
            internal UpgradeSession(string sid, Dictionary<string, string> files)
            {
                owner = sid;
                next = files;
            }

            bool Identify()
            {
                string manifest;
                using (var key = Registry.LocalMachine.OpenSubKey(Apps))
                {
                    Require(key != null && (string)key.GetValue("InstallLocation") == Previous &&
                        (string)key.GetValue("DisplayName") == "Winflux" && (string)key.GetValue("DisplayIcon") == Desktop);
                    manifest = (string)key.GetValue("Manifest");
                    oldHash = (string)key.GetValue("CacheHash");
                    oldVersion = (string)key.GetValue("DisplayVersion");
                }
                newHash = Digest(Setup);
                bool same = manifest == PackagePins.Manifest && oldHash == newHash;
                Require(same || CanUpgrade(manifest, oldHash));
                cache = Registered(owner, manifest);
                Require(cache != null && Digest(cache) == oldHash);
                Protected(Root, true, false);
                string path = Path.Combine(Root, "SHA256SUMS");
                Protected(path, false, false);
                using (var stream = File.OpenRead(path))
                    prior = Package.ReadManifest(stream, manifest);
                prior.Add("SHA256SUMS", manifest);
                Require(prior["WinDivert64.sys"] == next["WinDivert64.sys"] && prior["WinDivert.dll"] == next["WinDivert.dll"]);
                if (oldSplit && !Same(Previous, DefaultRoot))
                {
                    priorLease.HoldParents(Previous);
                    priorLease.Hold(Previous);
                }
                ValidateTree(owner, prior);
                return same && Same(Target, Previous);
            }


            // Retain the old service tree and rollback copies until the new broker is verified.
            void Prepare()
            {
                TrustedParents(work);
                FreshDirectory(work, Private);
                created = true;
                replacement = new Change(cache, oldHash, newHash, work);
                using (var input = File.OpenRead(Setup)) replacement.Stage(input);
                if (!reuseClient) return;

                // File.Replace requires the same volume. Keep the registered directory
                // pinned and its inventory intact while staging in a private sibling.
                string folder = Path.Combine(Path.GetDirectoryName(Previous), "WinfluxClient-" + Guid.NewGuid().ToString("N"));
                FreshDirectory(folder, Private);
                priorLease.Hold(folder);
                Protected(folder, true, true);
                clientWork = folder;
                foreach (string name in prior.Keys.Union(next.Keys).Where(ForClient))
                {
                    string before, after;
                    prior.TryGetValue(name, out before);
                    next.TryGetValue(name, out after);
                    if (before == after) continue;
                    var change = new Change(Path.Combine(Previous, name), before, after, clientWork);
                    clientChanges.Add(change);
                    using (var input = after == null ? null : Package.Open(name))
                        change.Stage(input);
                }
            }

            void SwitchLayout()
            {
                StopDriver();
                string home = oldSplit ? DefaultRoot : Previous;
                oldTree = home + ".previous-" + Guid.NewGuid().ToString("N");
                TrustedParents(home);
                Directory.Move(home, oldTree);
                moved = true;
                string previousDb = Path.Combine(oldSplit ? Path.Combine(oldTree,"Service") : oldTree, "runtime", "experiment.db");
                Require(Digest(previousDb) == dbHash);
                Split = Switching = true;
                layout.Create(owner, next, previousDb, dbHash, reuseClient);
                foreach (var change in clientChanges) change.Apply(false);
                replacement.Apply(false);
                RegisterVersion(false);
                if (!oldSplit)
                {
                    SetServiceCommand();
                    redirected = true;
                }
            }

            static void SetServiceCommand()
            {
                var manager = OpenSCManager(null, null, 1);
                if (manager == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
                try
                {
                    var svc = OpenService(manager, Service, 2);
                    if (svc == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
                    try
                    {
                        ExpectBroker(false);
                        if (!ChangeServiceConfig(svc, uint.MaxValue, uint.MaxValue, uint.MaxValue,
                                Command, null, IntPtr.Zero, null, null, null, null))
                            throw new System.ComponentModel.Win32Exception();
                    }
                    finally { CloseServiceHandle(svc); }
                }
                finally { CloseServiceHandle(manager); }
            }

            [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
            static extern bool ChangeServiceConfig(IntPtr service, uint type, uint start, uint error, string binary,
                string group, IntPtr tag, string dependencies, string account, string password, string name);
            void RegisterVersion(bool reverse)
            {
                using (var key = Registry.LocalMachine.OpenSubKey(Apps, true))
                {
                    Require(key != null && (string)key.GetValue("OwnerSid") == owner &&
                        CacheName((string)key.GetValue("CacheId")) == cache &&
                        (string)key.GetValue("UninstallString") == "\"" + cache + "\" --uninstall");
                    Require((string)key.GetValue("Manifest") == prior["SHA256SUMS"] ||
                        (reverse && (string)key.GetValue("Manifest") == PackagePins.Manifest));
                    Require((string)key.GetValue("CacheHash") == oldHash ||
                        (reverse && (string)key.GetValue("CacheHash") == newHash));
                    registered = true;
                    key.SetValue("InstallLocation", Client);
                    key.SetValue("DisplayIcon", Desktop);
                    if (Split) key.SetValue("ServiceRoot", Root);
                    else key.DeleteValue("ServiceRoot", false);
                    key.SetValue("Manifest", reverse ? prior["SHA256SUMS"] : PackagePins.Manifest);
                    key.SetValue("CacheHash", reverse ? oldHash : newHash);
                    if (reverse && oldVersion == null)
                        key.DeleteValue("DisplayVersion", false);
                    else
                        key.SetValue("DisplayVersion", reverse ? oldVersion : CurrentVersion);
                    key.Flush();
                }
            }
            void Verify(bool reverse)
            {
                var files = reverse ? prior : next;
                ValidateTree(owner, files);
                CheckServices();
                Require(Registered(owner, files["SHA256SUMS"]) == cache && Digest(cache) == (reverse ? oldHash : newHash));
                using (var key = Registry.LocalMachine.OpenSubKey(Apps))
                    Require((string)key.GetValue("DisplayVersion") == (reverse ? oldVersion : CurrentVersion));
                Require(CheckStopped(owner) == saved);
                if (dbHash != null)
                    Require(Digest(Db) == dbHash);
            }

            static void ExpectBroker(bool running)
            {
                using (var svc = new ServiceController(Service))
                    Require(svc.Status == (running ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped));
            }
            void StartBroker()
            {
                // The broker takes registration.lock itself on startup. Never wait for it under that lock.
                Require(BrokerPresent());
                using (var svc = new ServiceController(Service))
                {
                    if (svc.Status == ServiceControllerStatus.Stopped)
                        svc.Start();
                    svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(40));
                    Require(svc.Status == ServiceControllerStatus.Running);
                }
            }
            void StopBroker(ServiceController svc)
            {
                if (svc.Status == ServiceControllerStatus.Running)
                {
                    Require(svc.DependentServices.Length == 0 && !DesktopOpen() && CheckStopped(owner) == saved);
                    svc.Stop();
                }
                svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(25));
                Require(svc.Status == ServiceControllerStatus.Stopped && CheckStopped(owner) == saved);
            }

            void Restore()
            {
                using (var guard = LockRegistration())
                {
                    Require(!DesktopOpen());
                    if (started)
                    {
                        Require(BrokerPresent());
                        using (var svc = new ServiceController(Service))
                        {
                            if (svc.Status == ServiceControllerStatus.Running) StopBroker(svc);
                            else svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(25));
                        }
                    }
                    if (editing)
                    {
                        ExpectBroker(false);
                        if (moved)
                        {
                            for (int i = clientChanges.Count - 1; i >= 0; i--)
                                clientChanges[i].Apply(true);
                            try { layout.Undo(true); }
                            finally
                            {
                                Switching = false;
                                Split = oldSplit;
                            }
                            Directory.Move(oldTree, oldSplit ? DefaultRoot : Previous);
                            moved = false;
                            if (redirected) SetServiceCommand();
                            replacement.Apply(true);
                            if (registered) RegisterVersion(true);
                        }
                    }
                    Verify(true);
                }
                if (stopping) StartBroker();
                Verify(true);
                ExpectBroker(wasRunning);
            }

            void Clean()
            {
                if (!created) return;
                if (moved)
                {
                    string broker = oldSplit ? Path.Combine(oldTree, "Service") : oldTree;
                    string drivers = oldSplit ? Path.Combine(oldTree, "Driver") : oldTree;
                    string client = oldSplit && !Same(Previous, DefaultRoot) ? Previous : oldTree;
                    var paths = PayloadPaths(prior, client, broker, drivers, oldSplit)
                        .Where(path => !reuseClient || !Same(Path.GetDirectoryName(path), client)).ToArray();
                    foreach (var path in paths)
                    {
                        Protected(path, false, false);
                        Require(Digest(path) == prior[Path.GetFileName(path)]);
                    }
                    string db = Path.Combine(broker, "runtime", "experiment.db");
                    Require(Digest(db) == dbHash && Digest(Db) == dbHash);
                    foreach (var path in paths) File.Delete(path);
                    File.Delete(Path.Combine(broker, ".winflux-install-owner.json"));
                    File.Delete(Path.Combine(broker, "owner-config.json"));
                    File.Delete(db);
                    Directory.Delete(Path.GetDirectoryName(db), false);
                    if (oldSplit)
                    {
                        Directory.Delete(broker, false);
                        Directory.Delete(drivers, false);
                        if (!reuseClient && !Same(client, oldTree))
                        {
                            priorLease.Release();
                            Directory.Delete(client, false);
                        }
                    }
                    Directory.Delete(oldTree, false);
                }
                Protected(work, true, true);
                if (clientWork != null)
                {
                    Protected(clientWork, true, true);
                    foreach (var change in clientChanges) change.Clean();
                    priorLease.Release();
                    Directory.Delete(clientWork, false);
                }
                if (replacement != null) replacement.Clean();
                Directory.Delete(work, false);
            }
            internal int Run()
            {
                int code = 46;
                bool keep = false;
                try
                {
                    using (var guard = LockRegistration())
                    {
                        CheckServices();
                        if (Identify())
                            return 43;
                        if (DesktopOpen())
                            return 40;
                        code = 47;
                        saved = CheckStopped(owner);
                        code = 21;
                        int runtime = PrepareRuntime();
                        if (runtime != 0)
                            return runtime;
                        code = 45;
                        // Detect a reader of the registered uninstaller before stopping a
                        // healthy service. This opens the existing file without changing it.
                        using (File.Open(cache, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                        }
                        SetupHandoffProbe.Progress(30);
                        Prepare();
                        SetupHandoffProbe.Progress(46);
                        // Recheck after staging. Keep the executable closed to new launches while
                        // confirming the original broker is inactive and stopping the Windows service.
                        if (DesktopOpen())
                            return 40;
                        using (File.Open(Desktop, FileMode.Open, FileAccess.Read, FileShare.None))
                        using (var svc = new ServiceController(Service))
                        {
                            CheckServices();
                            Require(svc.Status == ServiceControllerStatus.Running || svc.Status == ServiceControllerStatus.Stopped);
                            code = 47;
                            Require(CheckStopped(owner) == saved);
                            wasRunning = svc.Status == ServiceControllerStatus.Running;
                            if (wasRunning)
                            {
                                stopping = true;
                                StopBroker(svc);
                            }
                        }
                        code = 45;
                        Require(!DesktopOpen() && Registered(owner, prior["SHA256SUMS"]) == cache);
                        ValidateTree(owner, prior);
                        Require(CheckStopped(owner) == saved);
                        dbHash = Digest(Db);
                        editing = true;
                        SetupHandoffProbe.Progress(58);
                        SwitchLayout();
                        SetupHandoffProbe.Progress(72);
                        Verify(false);
                    }
                    if (stopping || !wasRunning)
                    {
                        started = true;
                        StartBroker();
                    }
                    Verify(false);
                    ExpectBroker(true);
                    SetupHandoffProbe.Progress(91);
                }
                catch
                {
                    if (!editing && !stopping)
                        return code;
                    try
                    {
                        Restore();
                        return 41;
                    }
                    catch
                    {
                        keep = true;
                        return 42;
                    }
                }
                finally
                {
                    if (!keep && created)
                        try
                        {
                            Clean();
                            created = false;
                        }
                        catch { }
                    layout.Dispose();
                    priorLease.Dispose();
                }
                return created ? 44 : 39;
            }
        }
        static int Upgrade(string owner, Dictionary<string, string> files)
        {
            return new UpgradeSession(owner, files).Run();
        }
    }
}
