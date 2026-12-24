using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace Winflux.Setup
{
    internal static partial class Install
    {
        const string Apps = AppRoute.Contracts.InstallLocation.Registration;
        const string Services = @"SYSTEM\CurrentControlSet\Services\";
        static readonly string Saved = Path.Combine(PF, "WinfluxSaved");
        static readonly string SavedDb = Path.Combine(Saved, "experiment.db");
        static readonly string Receipt = Path.Combine(Saved, "owner.sha256");
        static readonly string Setup = Assembly.GetExecutingAssembly().Location;
        static string Command { get { return "\"" + Path.Combine(Root, "AppRoute.Service.exe") + "\" --daily-broker-service \"" +
            Path.Combine(Root, "owner-config.json") + "\""; } }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr OpenService(IntPtr manager, string name, uint access);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileEx(string from, string to, int flags);

        static void Require(bool ok)
        {
            if (!ok)
                throw new InvalidDataException("Unverified Winflux installation");
        }
        static string Digest(string path)
        {
            using (var stream = File.OpenRead(path))
                return Package.Hash(stream);
        }
        static bool Admin(string sid)
        {
            return sid == "S-1-5-18" || sid == "S-1-5-32-544";
        }
        static void Protected(string path, bool directory, bool secret)
        {
            var flags = File.GetAttributes(path);
            Require((flags & FileAttributes.ReparsePoint) == 0 && ((flags & FileAttributes.Directory) != 0) == directory);
            FileSystemSecurity acl = directory ? (FileSystemSecurity)Directory.GetAccessControl(path) : File.GetAccessControl(path);
            Require(Admin(acl.GetOwner(typeof(SecurityIdentifier)).Value));
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == AccessControlType.Allow && !Admin(rule.IdentityReference.Value))
                    Require(!secret && (rule.FileSystemRights & ~(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize)) == 0);
        }
        static void Inventory(string dir, IEnumerable<string> names, bool secret)
        {
            Protected(dir, true, secret);
            var expected = new HashSet<string>(names, StringComparer.Ordinal);
            foreach (var path in Directory.GetFileSystemEntries(dir))
            {
                string name = Path.GetFileName(path);
                Require(expected.Remove(name));
                Protected(path, dir == Root && name == "runtime", secret);
            }
            Require(expected.Count == 0);
        }
        // Last verified v3 installer before Direct was extended to every protocol.
        const string PreviousV3Manifest = "2EBA822F6C58E677BF42EDA91922BE36154F7270CE3B0424755D1B0EA8328AF3";
        // Installed v3 build before the first-open failure fix. Same configuration schema.
        const string ProtocolV3Manifest = "37C9A70A31C9B483D4A33951F10DA329CAA22507D4BC0FF99FD61401361A8486";
        static readonly string[] CompatibleManifests ={
#if WINFLUX_ASTRYX
            Rc1Manifest, Rc1LocalManifest, Rc2Manifest, Rc3Manifest, Rc4Manifest, Rc5FirstManifest, Rc5FixManifest, Rc6Manifest,
            Stable100Manifest, Preview110Manifest, Preview110BManifest, Preview110CManifest, Preview110DManifest, Preview110EManifest, Preview110FManifest, Preview110GManifest, Preview110HManifest, Preview110IManifest, Final110Manifest,
            Preview200Manifest, Preview200BManifest, Preview200CManifest, Preview200DManifest,
#endif
            PreviousV3Manifest,ProtocolV3Manifest,PackagePins.Manifest,
#if WINFLUX_ASTRYX_ROLLBACK
            PackagePins.RollbackFrom,
#endif
#if !WINFLUX_LEGACY_RECOVERY
            // 9180D411: first-open recovery, before the desktop feedback change.
            "F9D51C4F87F71FD0BB696EC35A2C353404526C03A07F85E61FD88601B626FA9F",
#endif
        };
        static string Proof(string owner, string hash, string manifest = PackagePins.Manifest)
        {
            return "Winflux.Saved.v1\n" + owner + "\n" + manifest + "\n" + hash;
        }
        static bool AcceptedReceipt(string receipt, string owner, string hash)
        {
            return CompatibleManifests.Any(manifest => receipt == Proof(owner, hash, manifest));
        }
        static string ReadSave(string owner)
        {
            TrustedParents(Saved);
            if (!Directory.Exists(Saved))
            {
                Require(!File.Exists(Saved));
                return null;
            }
            Inventory(Saved, new[] { "experiment.db", "owner.sha256" }, true);
            string hash = Digest(SavedDb);
            Require(AcceptedReceipt(File.ReadAllText(Receipt), owner, hash));
            return hash;
        }
        static void ClearSave(string owner, string hash)
        {
            Require(hash != null && ReadSave(owner) == hash);
            File.Delete(SavedDb);
            File.Delete(Receipt);
            Directory.Delete(Saved, false);
        }
        static string Preserve(string owner)
        {
            string hash = Digest(Db);
            string prior = ReadSave(owner);
            if (prior != null)
            {
                Require(hash == prior);
                return hash;
            }
            string temp = Saved + "-" + Guid.NewGuid().ToString("N");
            FreshDirectory(temp, Private);
            string copy = Path.Combine(temp, "experiment.db"), proof = Path.Combine(temp, "owner.sha256");
            try
            {
                using (var src = File.OpenRead(Db))
                    Write(copy, src, Private, hash);
                WriteText(proof, Proof(owner, hash), Private);
                Directory.Move(temp, Saved);
            }
            catch
            {
                File.Delete(copy);
                File.Delete(proof);
                Directory.Delete(temp, false);
                throw;
            }
            Require(ReadSave(owner) == hash);
            return hash;
        }

        static string CacheName(string id)
        {
            Guid guid;
            Require(Guid.TryParseExact(id, "N", out guid));
            // Keep executables out of the Program Files root. The running uninstaller
            // can outlive Root and must never share its delayed deletion with a reinstall.
            return Path.Combine(PF, "WinfluxMaintenance-" + guid.ToString("N"), "Uninstall.exe");
        }
        static string Registered(string owner, string manifest = PackagePins.Manifest)
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Apps))
            {
#if WINFLUX_LEGACY_RECOVERY
                Require(key!=null);
                if((string)key.GetValue("CacheHash")==LegacyInstallerHash)
                    return LegacyRegistration(key,owner);
#else
                if (key == null)
                    return null; // First FN build predates the Windows Apps entry.
#endif
                string file = CacheName(key.GetValue("CacheId") as string);
                Require((string)key.GetValue("InstallLocation") == Client &&
                    (Split ? (string)key.GetValue("ServiceRoot") == Root : key.GetValue("ServiceRoot") == null) &&
                    (string)key.GetValue("OwnerSid") == owner && (string)key.GetValue("Manifest") == manifest &&
                    (string)key.GetValue("UninstallString") == "\"" + file + "\" --uninstall");
                TrustedParents(file);
                Inventory(Path.GetDirectoryName(file), new[] { Path.GetFileName(file) }, false);
                Require(Digest(file) == (string)key.GetValue("CacheHash"));
                return file;
            }
        }
        internal static bool IsRegisteredUninstaller(string owner)
        {
            TrustedParents(Setup);
            return string.Equals(Setup, Registered(owner), StringComparison.OrdinalIgnoreCase);
        }
        static string AddRegistration(string owner, ref int stage)
        {
            string id = Guid.NewGuid().ToString("N"), file = CacheName(id);
            string hash = PackagePins.Maintenance;
            string dir = Path.GetDirectoryName(file);
            TrustedParents(dir);
            FreshDirectory(dir, Public);
            bool copied = false, created = false;
            try
            {
                using (var src = Package.Open(Package.Uninstaller))
                    Write(file, src, Public, hash);
                copied = true;
                stage = 28;
                using (var check = Registry.LocalMachine.OpenSubKey(Apps))
                    Require(check == null);
                using (var key = Registry.LocalMachine.CreateSubKey(Apps))
                {
                    created = true;
                    key.SetValue("CacheId", id);
                    key.SetValue("CacheHash", hash);
                    key.SetValue("OwnerSid", owner);
                    key.SetValue("Manifest", PackagePins.Manifest);
                    key.SetValue("DisplayName", "Winflux");
#if WINFLUX_ASTRYX
                    key.SetValue("DisplayVersion",CurrentVersion);
#endif
                    key.SetValue("DisplayIcon", Desktop);
                    key.SetValue("InstallLocation", Client);
                    key.SetValue("ServiceRoot", Root);
                    key.SetValue("UninstallString", "\"" + file + "\" --uninstall");
                    key.SetValue("NoModify", 1);
                    key.SetValue("NoRepair", 1);
                }
                Require(Registered(owner) == file);
                return file;
            }
            catch
            {
                try
                {
                    if (created)
                        Registry.LocalMachine.DeleteSubKey(Apps);
                    if (copied)
                        File.Delete(file);
                    Directory.Delete(dir, false);
                }
                catch
                {
                    stage = 24;
                    throw;
                }
                throw;
            }
        }
        static bool RemoveRegistration(string owner, string file)
        {
            if (file == null)
                return false;
            Require(Registered(owner) == file);
#if WINFLUX_LEGACY_RECOVERY
            // A verified legacy file has no private parent directory. Never remove its parent.
            if(Path.GetDirectoryName(file)==PF)
            {
                Require(Digest(file)==LegacyInstallerHash && !string.Equals(file,Setup,StringComparison.OrdinalIgnoreCase));
                File.Delete(file);
                Registry.LocalMachine.DeleteSubKey(Apps);
                return false;
            }
#endif
            // A running cached uninstaller is locked. Its per-install GUID is never reused.
            bool pending = string.Equals(file, Setup, StringComparison.OrdinalIgnoreCase);
            string dir = Path.GetDirectoryName(file);
            if (pending)
                Require(MoveFileEx(file, null, 4) && MoveFileEx(dir, null, 4));
            else
            {
                File.Delete(file);
                Directory.Delete(dir, false);
            }
            Registry.LocalMachine.DeleteSubKey(Apps);
            return pending;
        }
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool CreateRestrictedToken(IntPtr token, uint flags, uint disabled, IntPtr sids,
            uint deleted, IntPtr privileges, uint restricted, IntPtr restrictions,
            out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle result);
        internal static void RemoveLink()
        {
            WithUserAccess(RemoveUserLink);
        }
        internal static bool IsAdministrator()
        {
            using (var current = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator);
        }
        // Never edit a user-writable Start menu with administrator rights.
        static void WithUserAccess(Action updateLink)
        {
            if (!IsAdministrator())
            {
                updateLink();
                return;
            }
            using (var current = WindowsIdentity.GetCurrent())
            {
                const uint DisableMaxPrivilege = 1, LuaToken = 4;
                Microsoft.Win32.SafeHandles.SafeAccessTokenHandle handle;
                if (!CreateRestrictedToken(current.Token, DisableMaxPrivilege | LuaToken, 0, IntPtr.Zero,
                    0, IntPtr.Zero, 0, IntPtr.Zero, out handle))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                using (handle)
                using (var context = WindowsIdentity.Impersonate(handle.DangerousGetHandle()))
                using (var user = WindowsIdentity.GetCurrent())
                {
                    Require(user.User == current.User && !new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator));
                    updateLink();
                }
            }
        }
        static void RemoveUserLink()
        {
            foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.DesktopDirectory })
            {
                string parent = Environment.GetFolderPath(folder);
                if (!Path.IsPathRooted(parent)) continue;
                string path = Path.Combine(parent, "Winflux.lnk");
                if (File.Exists(path) && IsProductLink(path)) File.Delete(path);
            }
        }
        static bool IsProductLink(string path)
        {
            bool current;
            return IsProductLink(path, out current);
        }

        static bool IsProductLink(string path, out bool current)
        {
            current = false;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return false;
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            dynamic link = shell.CreateShortcut(path);
            try
            {
                if (!string.IsNullOrEmpty(link.Arguments)) return false;
                string target = (string)link.TargetPath;
                current = Same(target, Desktop);
                return current || (Existing && (Same(target, Path.Combine(Previous, LegacyLauncher)) ||
                    Same(target, Path.Combine(Previous, Launcher))));
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
                Marshal.FinalReleaseComObject(shell);
            }
        }

        // Read the same v3 state as the service, without loading any product code into setup.
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int sqlite3_prepare_v2(IntPtr db, string sql, int length, out IntPtr stmt, IntPtr tail);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int sqlite3_step(IntPtr stmt);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr sqlite3_column_blob(IntPtr stmt, int n);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int sqlite3_column_bytes(IntPtr stmt, int n);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int sqlite3_close(IntPtr db);
        static string Column(IntPtr stmt, int column)
        {
            int size = sqlite3_column_bytes(stmt, column);
            Require(size > 0 && size <= 1048576);
            byte[] bytes = new byte[size];
            Marshal.Copy(sqlite3_column_blob(stmt, column), bytes, 0, size);
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        static bool Inactive(Dictionary<string, object> state)
        {
            string run = (string)state["state"];
            return (run == "Stopped" || run == "Idle") && (string)state["applyPhase"] == "None" &&
                new[] { "activeConfiguration", "activePublicationId", "activeSavedRevision", "nativeRevision", "applyOperationId" }
                    .All(name => !state.ContainsKey(name) || state[name] == null);
        }
        static string CheckStopped(string owner)
        {
            IntPtr db = IntPtr.Zero, cmd = IntPtr.Zero;
            try
            {
                Require(sqlite3_open_v2(Encoding.UTF8.GetBytes(Db + "\0"), out db, 1, IntPtr.Zero) == 0);
                const string sql = "SELECT s.body,o.sid FROM daily_state s,install_owner o,experimental_format f WHERE s.id=1 AND o.id=1 AND f.id=1 AND f.protocol_major=3 AND f.configuration_schema=3";
                Require(sqlite3_prepare_v2(db, sql, -1, out cmd, IntPtr.Zero) == 0 && sqlite3_step(cmd) == 100);
                Require(Column(cmd, 1) == owner);
                var json = new JavaScriptSerializer();
                var state = json.Deserialize<Dictionary<string, object>>(Column(cmd, 0));
                Require(Inactive(state) && sqlite3_step(cmd) == 101);
                object configuration;
                state.TryGetValue("savedConfiguration", out configuration);
                return json.Serialize(new[] { state["savedRevision"], configuration });
            }
            finally
            {
                if (cmd != IntPtr.Zero)
                    sqlite3_finalize(cmd);
                if (db != IntPtr.Zero)
                    sqlite3_close(db);
            }
        }
        static string OwnerConfig(string owner, string manifest)
        {
            return new JavaScriptSerializer().Serialize(new
            {
                schema = "Winflux.Attributed.Install.v1",
                ownerSid = owner,
                manifestSha256 = manifest,
                installMarkerSha256 = Digest(Path.Combine(Root, ".winflux-install-owner.json")),
                driverImageRelativePath = "WinDivert64.sys"
            });
        }
        static UiPayload ValidateTree(string owner, Dictionary<string, string> files)
        {
            TrustedParents(Root);
            TrustedParents(Gate);
            var names = Split ? files.Keys.Where(ForBroker) : files.Keys.AsEnumerable();
            Inventory(Root, names.Concat(new[] { "owner-config.json", ".winflux-install-owner.json", "runtime" }), false);
            if (Split)
            {
                Inventory(Driver, files.Keys.Where(AppRoute.Contracts.InstallLocation.DriverFile), false);
                Protected(DefaultRoot, true, false);
                Protected(Client, true, false);
                var expected = new HashSet<string>(files.Keys.Where(ForClient), StringComparer.Ordinal);
                if (files.ContainsKey(UiPayload.Manifest)) expected.Add(UiPayload.Folder);
                if (Same(Client, DefaultRoot)) expected.UnionWith(new[] { "Service", "Driver" });
                Require(expected.SetEquals(Directory.GetFileSystemEntries(Client).Select(Path.GetFileName)));
            }
            Inventory(Runtime, new[] { "experiment.db" }, true);
            Inventory(Gate, new[] { "registration.lock" }, true);
            foreach (string file in PayloadPaths(files))
            {
                Protected(file, false, false);
                Require(Digest(file) == files[Path.GetFileName(file)]);
            }
            string marker = Path.Combine(Root, ".winflux-install-owner.json");
            var json = new JavaScriptSerializer();
            Require(File.ReadAllText(marker) == json.Serialize(new
            {
                Schema = "Winflux.AlphaOwnership.v1",
                OwnerSid = owner,
                InstallRoot = Root
            }));
            Require(File.ReadAllText(Path.Combine(Root, "owner-config.json")) == OwnerConfig(owner, files["SHA256SUMS"]));
            return CheckUi(Client, files);
        }
        static bool OwnedDriver(int type, string image, string digest)
        {
            return type == 1 && image == @"\??\" + Path.Combine(Driver, "WinDivert64.sys") && digest == PackagePins.Driver;
        }
        static bool DriverPresent()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Services + "WinDivert"))
            {
                if (key == null)
                    return false;
                Require(OwnedDriver((int)key.GetValue("Type"),
                    (string)key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames),
                    Digest(Path.Combine(Driver, "WinDivert64.sys"))));
                return true;
            }
        }
        static bool CanRetireDriver(ServiceControllerStatus state, int dependents, int start)
        {
            return state == ServiceControllerStatus.Stopped && dependents == 0 && start == 3;
        }
        static void StopDriver()
        {
            if (!DriverPresent())
                return;
            using (var driver = new ServiceController("WinDivert"))
            {
                Require(driver.DependentServices.Length == 0);
                if (driver.Status == ServiceControllerStatus.Running && DriverPresent())
                    driver.Stop();
                // WinDivert 2.2.2 marks its service for deletion only after a successful start.
                else if (driver.Status == ServiceControllerStatus.Stopped)
                    Unregister(driver);
            }
            for (int i = 0; i < 40 && DriverPresent(); i++)
                Thread.Sleep(125);
            Require(!DriverPresent());
        }
        static bool BrokerPresent()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Services + Service))
            {
                if (key == null)
                    return false;
                Require((int)key.GetValue("Type") == 16 && (int)key.GetValue("Start") == 2 &&
                    (string)key.GetValue("ObjectName") == "LocalSystem" &&
                    (string)key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) == Command);
                return true;
            }
        }
        static bool HasServiceKey()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Services + Service))
                return key != null;
        }
        static void Unregister(ServiceController stoppedDriver = null)
        {
            var manager = OpenSCManager(null, null, 1);
            Require(manager != IntPtr.Zero);
            try
            {
                var handle = OpenService(manager, stoppedDriver == null ? Service : "WinDivert", 0x10000);
                Require(handle != IntPtr.Zero);
                try
                {
                    if (stoppedDriver == null)
                        Require(BrokerPresent());
                    else
                    {
                        stoppedDriver.Refresh();
                        Require(stoppedDriver.ServiceName == "WinDivert" && DriverPresent());
                        using (var key = Registry.LocalMachine.OpenSubKey(Services + "WinDivert"))
                            Require(key != null && CanRetireDriver(stoppedDriver.Status, stoppedDriver.DependentServices.Length, (int)key.GetValue("Start")));
                    }
                    Require(DeleteService(handle));
                }
                finally
                {
                    CloseServiceHandle(handle);
                }
            }
            finally
            {
                CloseServiceHandle(manager);
            }
        }
        internal static int Remove(string owner)
        {
            int code = 30;
            bool restart = false, retired = false;
            using (var lease = new DirectoryLease())
            try
            {
                var files = Package.Read();
                Require(Split);
                lease.HoldParents(Client);
                lease.Hold(Client);
                ValidateTree(owner, files);
                string cache = Registered(owner);
#if WINFLUX_MAINTENANCE
                Require(Same(Setup, cache));
#endif
                bool installed = BrokerPresent();
                // Resume only across the service deletion boundary, with the complete original tree and its verified copy.
                if (!installed)
                    Require(!DriverPresent() && ReadSave(owner) == Digest(Db));
                if (DesktopOpen())
                    return 31;
                string registration = Path.Combine(Gate, "registration.lock");
                using (var guard = File.Open(registration, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Require(guard.Length == 0);
                    code = 32;
                    CheckStopped(owner);
                    code = 33;
#if WINFLUX_LEGACY_RECOVERY
                    if(Path.GetDirectoryName(cache)==PF) RequireLegacyDriverStopped();
#endif
                    DriverPresent();
                    code = 34;
                    if (installed)
                        using (var svc = new ServiceController(Service))
                        {
                            Require(svc.DependentServices.Length == 0);
                            if (svc.Status == ServiceControllerStatus.Running)
                            {
                                svc.Stop();
                                restart = true;
                                svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(25));
                            }
                            Require(svc.Status == ServiceControllerStatus.Stopped);
                        }
                    code = 33;
                    StopDriver();
                    code = 34;
                    CheckStopped(owner);
                    var ui = ValidateTree(owner, files);
                    Require(!DesktopOpen());
                    string uiRoot = Path.Combine(Client, UiPayload.Folder);
                    foreach (string path in PayloadPaths(files).Concat(ui.Names.Select(name => UiPayload.Location(uiRoot, name))))
                        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                        }
                    string preserved = Preserve(owner);
                    Require(preserved == Digest(Db));
                    if (installed)
                        Unregister();
                    retired = true;
                    code = 35;
                    // SCM can temporarily change Start while the key is pending deletion.
                    for (int i = 0; i < 80 && HasServiceKey(); i++)
                        Thread.Sleep(125);
                    Require(!HasServiceKey() && !DriverPresent());
                    Require(ReadSave(owner) == Digest(Db));
                    File.Delete(Db);
                    Directory.Delete(Runtime, false);
                    ui.DeleteTree(Client);
                    foreach (string file in PayloadPaths(files)) File.Delete(file);
                    File.Delete(Path.Combine(Root, ".winflux-install-owner.json"));
                    File.Delete(Path.Combine(Root, "owner-config.json"));
                    Directory.Delete(Root, false);
                    Directory.Delete(Driver, false);
                    lease.Release();
                    if (!Same(Client, DefaultRoot)) Directory.Delete(Client, false);
                    Directory.Delete(DefaultRoot, false);
                }
                File.Delete(registration);
                Directory.Delete(Gate, false);
                return RemoveRegistration(owner, cache) ? 36 : 0;
            }
            catch
            {
                if (restart && !retired)
                    try
                    {
                        Require(BrokerPresent());
                        using (var service = new ServiceController(Service))
                        {
                            service.Start();
                            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(25));
                        }
                    }
                    catch
                    {
                        return 34;
                    }
                return code;
            }
        }
    }
}
