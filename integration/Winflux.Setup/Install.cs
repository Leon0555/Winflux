using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;

namespace Winflux.Setup
{
    internal static partial class Install
    {
        const string Service = "AppRoute.Experimental.Broker";
        const string Private = "O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
        const string Public = Private + "(A;;0x1200a9;;;BU)";
        const string Data = "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
        static readonly string PF = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        internal static readonly string DefaultRoot = Path.Combine(PF, "Winflux");
        internal static string Root = DefaultRoot;
        internal static string Desktop { get { return Path.Combine(Root, "AppRoute.Desktop.exe"); } }
        static readonly string Gate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WinfluxV3Lifecycle");
        static string Runtime { get { return Path.Combine(Root, "runtime"); } }
        static string Marker { get { return Path.Combine(Runtime, "first-install.sha256"); } }
        static string Db { get { return Path.Combine(Runtime, "experiment.db"); } }

        [StructLayout(LayoutKind.Sequential)]
        struct Attributes
        {
            public int Size;
            public IntPtr Descriptor;
            public int Inherit;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateDirectory(string path, ref Attributes attributes);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr OpenSCManager(string machine, string db, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateService(IntPtr manager, string name, string display, uint access, uint type, uint start, uint error,
            string command, string group, IntPtr tag, string dependencies, string account, string password);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool DeleteService(IntPtr service);
        [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr handle);

        static void FreshDirectory(string path, string sddl)
        {
            var descriptor = new RawSecurityDescriptor(sddl);
            byte[] bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                var attributes = new Attributes { Size = Marshal.SizeOf(typeof(Attributes)), Descriptor = pin.AddrOfPinnedObject() };
                if (!CreateDirectory(path, ref attributes))
                    throw new Win32Exception();
            }
            finally
            {
                pin.Free();
            }
        }
        static void TrustedParents(string path)
        {
            if (!Path.IsPathRooted(path) || path.StartsWith(@"\\") || path != Path.GetFullPath(path))
                throw new IOException();
            const FileSystemRights replace = FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            Func<string, bool> trusted = sid => sid == "S-1-5-18" || sid == "S-1-5-32-544" ||
                sid == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
            for (var parent = Directory.GetParent(path); parent != null; parent = parent.Parent)
            {
                if (!parent.Exists || (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException();
                var acl = parent.GetAccessControl();
                if (!trusted(acl.GetOwner(typeof(SecurityIdentifier)).Value))
                    throw new UnauthorizedAccessException();
                foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                    if (rule.AccessControlType == AccessControlType.Allow && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                       !trusted(rule.IdentityReference.Value) && (rule.FileSystemRights & replace) != 0)
                        throw new UnauthorizedAccessException();
            }
        }
        static string Write(string path, Stream input, string acl, string expected)
        {
            var security = new FileSecurity();
            security.SetSecurityDescriptorSddlForm(acl);
            // A partial cache or restored DB must not survive a failed copy. Never delete a
            // pre-existing file when CreateNew itself failed.
            var dest = new FileStream(path, FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 8192, FileOptions.None, security);
            try
            {
                using (dest)
                    input.CopyTo(dest);
                string actual;
                using (var read = File.OpenRead(path))
                    actual = Package.Hash(read);
                if (expected != null && actual != expected)
                    throw new InvalidDataException();
                return actual;
            }
            catch
            {
                File.Delete(path);
                throw;
            }
        }
        static string WriteText(string path, string value, string acl)
        {
            using (var src = new MemoryStream(Encoding.UTF8.GetBytes(value)))
                return Write(path, src, acl, null);
        }
        static bool Stable10(string name)
        {
            Version v;
            return Version.TryParse(name, out v) && v.Major == 10 && v.Minor == 0 && v.Build >= 0 && v.Revision < 0;
        }
        static bool Available(string path, string file)
        {
            return Directory.Exists(path) && Directory.GetDirectories(path).Any(dir => Stable10(Path.GetFileName(dir)) &&
                File.Exists(Path.Combine(dir, file)));
        }
        internal static bool RuntimePresent()
        {
            string dir = Path.Combine(PF, "dotnet");
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64"))
            {
                string registered = key == null ? null : key.GetValue("InstallLocation") as string;
                if (registered != null && !string.Equals(registered.TrimEnd('\\'), dir, StringComparison.OrdinalIgnoreCase))
                    throw new IOException();
            }
            return File.Exists(Path.Combine(dir, "dotnet.exe")) &&
                Available(Path.Combine(dir, @"host\fxr"), "hostfxr.dll") &&
                Available(Path.Combine(dir, @"shared\Microsoft.NETCore.App"), "System.Private.CoreLib.dll") &&
                Available(Path.Combine(dir, @"shared\Microsoft.WindowsDesktop.App"), "PresentationFramework.dll");
        }
#if WINFLUX_ASTRYX
        static bool WebViewPresent()
        {
            const string suffix=@"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
            foreach(var hive in new[]{Registry.LocalMachine,Registry.CurrentUser})
            using(var key=hive.OpenSubKey((hive==Registry.LocalMachine?@"SOFTWARE\WOW6432Node\":@"SOFTWARE\")+suffix))
            {
                Version v;
                if(key!=null && Version.TryParse(key.GetValue("pv") as string,out v) && v.Major>0)return true;
            }
            return false;
        }
#endif
        static int PrepareRuntime()
        {
            return RuntimePresent() ? 0 : 21;
        }
        static bool Conflict(string name)
        {
            return name.StartsWith("WinDivert", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("AppRoute", StringComparison.OrdinalIgnoreCase);
        }
        internal static void CheckPolicy()
        {
            CheckLocations();
#if WINFLUX_ASTRYX
            CheckUpgradePolicy();
#endif
            string id = Guid.NewGuid().ToString("N");
            Require(CacheName(id) == Path.Combine(PF, "WinfluxMaintenance-" + id, "Uninstall.exe") &&
                CacheName(id) != CacheName(Guid.NewGuid().ToString("N")));
            try
            {
                CacheName(@"..\" + id);
                throw new InvalidOperationException();
            }
            catch (InvalidDataException) { }
            foreach (string manifest in CompatibleManifests)
            {
                string receipt = Proof("owner", "hash", manifest);
                Require(AcceptedReceipt(receipt, "owner", "hash") && !AcceptedReceipt(receipt, "other", "hash") &&
                    !AcceptedReceipt(receipt, "owner", "changed"));
            }
            Require(!AcceptedReceipt(Proof("owner", "hash", new string('0', 64)), "owner", "hash"));
            string image = @"\??\" + Path.Combine(Root, "WinDivert64.sys");
            Require(OwnedDriver(1, image, PackagePins.Driver) && !OwnedDriver(1, image, "changed") &&
                !OwnedDriver(1, image + ".other", PackagePins.Driver) && !OwnedDriver(16, image, PackagePins.Driver));
            Require(CanRetireDriver(ServiceControllerStatus.Stopped, 0, 3) &&
                !CanRetireDriver(ServiceControllerStatus.Running, 0, 3) && !CanRetireDriver(ServiceControllerStatus.StopPending, 0, 3) &&
                !CanRetireDriver(ServiceControllerStatus.Stopped, 1, 3) && !CanRetireDriver(ServiceControllerStatus.Stopped, 0, 2));
            if (!Stable10("10.0.16") || Stable10("10.0.16-preview") || Stable10("9.0.22") ||
               Stable10("10.0") || Stable10("10.0.1.1") || Stable10("11.0.0") || !Conflict("WinDivert14") ||
               !Conflict(Service) || Conflict("Spooler"))
                throw new InvalidDataException();
        }

        internal static void MakeLink(bool desktop)
        {
            WithUserAccess(delegate { MakeUserLink(desktop); });
        }
        static string DesktopLink()
        {
            string folder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            Require(Path.IsPathRooted(folder));
            return Path.Combine(folder, "Winflux.lnk");
        }
        internal static bool HasDesktopLink()
        {
            bool found = false;
            try
            {
                WithUserAccess(delegate
                {
                    string link = DesktopLink();
                    found = File.Exists(link) && IsProductLink(link);
                });
            }
            catch { }
            return found;
        }
        internal static void SetDesktopLink(bool enabled)
        {
            if (enabled) MakeLink(true);
            else if (Existing)
                WithUserAccess(delegate
                {
                    string link = DesktopLink();
                    if (File.Exists(link) && IsProductLink(link)) File.Delete(link);
                });
        }
        static void MakeUserLink(bool desktop)
        {
            var folder = desktop ? Environment.SpecialFolder.DesktopDirectory : Environment.SpecialFolder.Programs;
            string programs = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.Create);
            if (!Path.IsPathRooted(programs))
                throw new IOException();
            string target = Path.Combine(programs, "Winflux.lnk");
            if (File.Exists(target))
            {
                Require(IsProductLink(target));
                return;
            }
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            string staged = Path.Combine(programs, "Winflux-" + Guid.NewGuid().ToString("N") + ".lnk");
            dynamic link = shell.CreateShortcut(staged);
            try
            {
                link.TargetPath = Desktop;
                link.WorkingDirectory = Root;
                link.IconLocation = Desktop + ",0";
                link.Save();
                File.Move(staged, target);
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
                Marshal.FinalReleaseComObject(shell);
                File.Delete(staged);
            }
        }
        static IntPtr Register()
        {
            var manager = OpenSCManager(null, null, 3);
            if (manager == IntPtr.Zero)
                throw new Win32Exception();
            try
            {
                var service = CreateService(manager, Service, "Winflux", 0x10000, 16, 2, 1, Command, null, IntPtr.Zero, null, null, null);
                if (service == IntPtr.Zero)
                    throw new Win32Exception();
                return service;
            }
            finally
            {
                CloseServiceHandle(manager);
            }
        }

        internal static int Run(string owner)
        {
            int stage = 15;
            bool root = false, gate = false, data = false;
            IntPtr service = IntPtr.Zero;
            var paths = new List<string>();
            string saved = null, cache = null;
            try
            {
                SetupHandoffProbe.Progress(16);
                var files = Package.Read();
#if WINFLUX_ASTRYX
                stage=29;
                if(!WebViewPresent())return stage;
#endif
                stage = 48;
                VerifyDestination();
                stage = 20;
                TrustedParents(Root);
                TrustedParents(Gate);
#if WINFLUX_ASTRYX
                if(Directory.Exists(Root)) return Upgrade(owner,files);
#endif
                using (var keys = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
                    if (keys.GetSubKeyNames().Any(Conflict))
                        return 20;
                foreach (string path in new[] { Root, Gate })
                    if (Directory.Exists(path) || File.Exists(path))
                        return 20;

                using (var key = Registry.LocalMachine.OpenSubKey(Apps))
                    if (key != null)
                        return 20;
                stage = 37;
                saved = ReadSave(owner);
#if WINFLUX_LEGACY_RECOVERY
                if(saved==null || File.ReadAllText(Receipt)!=Proof(owner,saved)) return 37;
#endif
                stage = 21;
                int runtime = PrepareRuntime();
                if (runtime != 0)
                    return runtime;

                stage = 22;
                SetupHandoffProbe.Progress(30);
                FreshDirectory(Gate, Private);
                gate = true;
                string registration = Path.Combine(Gate, "registration.lock");
                paths.Add(registration);
                WriteText(registration, "", Private);
                FreshDirectory(Root, Public);
                root = true;
                int written = 0;
                foreach (var item in files)
                {
                    string path = Path.Combine(Root, item.Key);
                    paths.Add(path);
                    using (var src = Package.Open(item.Key))
                        Write(path, src, Public, item.Value);
                    SetupHandoffProbe.Progress(30 + 30 * ++written / files.Count);
                }
                string marker = Path.Combine(Root, ".winflux-install-owner.json");
                string config = Path.Combine(Root, "owner-config.json");
                paths.Add(marker);
                paths.Add(config);
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                WriteText(marker, serializer.Serialize(new
                {
                    Schema = "Winflux.AlphaOwnership.v1",
                    OwnerSid = owner,
                    InstallRoot = Root
                }), Public);
                WriteText(config, OwnerConfig(owner, PackagePins.Manifest), Public);
                FreshDirectory(Runtime, Data);
                data = true;
                if (saved == null)
                {
                    paths.Add(Marker);
                    WriteText(Marker, PackagePins.Manifest, Private);
                }
                else
                {
                    stage = 25;
                    using (var src = File.OpenRead(SavedDb))
                        Write(Db, src, Private, saved);
                    CheckStopped(owner);
                }
                stage = 26;
                cache = AddRegistration(owner, ref stage);
                SetupHandoffProbe.Progress(65);
                stage = 23;
                service = Register();
                SetupHandoffProbe.Progress(80);
                using (var controller = new ServiceController(Service))
                {
                    controller.Start();
                    controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(40));
                    if (File.Exists(Marker) || !File.Exists(Db) || controller.StartType != ServiceStartMode.Automatic)
                        throw new InvalidDataException();
                }
                if (saved != null)
                {
                    SetupHandoffProbe.Progress(91);
                    try
                    {
                        ClearSave(owner, saved);
                    }
                    catch
                    {
                        return 38;
                    }
                }
                return 0;
            }
            catch
            {
                // Never remove an installation we did not create, or discard a partially initialized store.
                try
                {
                    if (service != IntPtr.Zero)
                    {
                        using (var controller = new ServiceController(Service))
                        {
                            if (controller.Status == ServiceControllerStatus.Running)
                                controller.Stop();
                            controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(25));
                        }
                        if (!DeleteService(service))
                            return 24;
                    }
                    if (cache != null)
                        RemoveRegistration(owner, cache);
                    if (saved != null && data && File.Exists(Db) && ReadSave(owner) == saved && Digest(Db) == saved)
                        File.Delete(Db);
                    if (data && Directory.EnumerateFileSystemEntries(Runtime).Any(p => p != Marker))
                        return 24;
                    foreach (string path in paths)
                        File.Delete(path);
                    if (data)
                        Directory.Delete(Runtime, false);
                    if (root)
                        Directory.Delete(Root, false);
                    if (gate)
                        Directory.Delete(Gate, false);
                    return stage;
                }
                catch
                {
                    return 24;
                }
            }
            finally
            {
                if (service != IntPtr.Zero)
                    CloseServiceHandle(service);
            }
        }
    }
}
