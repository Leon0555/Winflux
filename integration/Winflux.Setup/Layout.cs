using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using AppRoute.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Winflux.Setup
{
    internal static partial class Install
    {
        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        // Pin each path component from the volume down for the duration of privileged
        // writes. Disallow delete-sharing, alternate names and reparse points.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder text, int size, int flags);

        sealed class DirectoryLease : IDisposable
        {
            readonly Stack<SafeFileHandle> handles = new Stack<SafeFileHandle>();
            internal void HoldParents(string path)
            {
                var parent = Directory.GetParent(path);
                if (parent == null) return;
                HoldParents(parent.FullName);
                Hold(parent.FullName);
            }
            internal void Hold(string path)
            {
                var handle = CreateFile(path, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                handles.Push(handle);
                if (handle.IsInvalid) throw new Win32Exception();
                var final = new StringBuilder(512);
                uint count = GetFinalPathNameByHandle(handle, final, final.Capacity, 0);
                if (count == 0 || count >= final.Capacity || !Same(final.ToString(), @"\\?\" + path) ||
                    (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new UnauthorizedAccessException();
            }
            internal void Release() { handles.Pop().Dispose(); }
            public void Dispose() { while (handles.Count != 0) Release(); }
        }

        // Contracts is needed by both processes. Never resolve broker dependencies
        // against the client directory, even if both folders are on the same disk.
        static bool ForClient(string name) { return InstallLocation.DesktopOnly(name) || name == "AppRoute.Contracts.dll"; }
        static bool ForBroker(string name) { return !InstallLocation.DesktopOnly(name) && !InstallLocation.DriverFile(name); }
        static IEnumerable<string> PayloadPaths(Dictionary<string,string> files, string client, string broker, string driver, bool split)
        {
            foreach (string name in files.Keys)
            {
                if (!split || ForBroker(name)) yield return Path.Combine(broker, name);
                if (split && ForClient(name)) yield return Path.Combine(client, name);
                if (split && InstallLocation.DriverFile(name)) yield return Path.Combine(driver, name);
            }
        }
        static IEnumerable<string> PayloadPaths(Dictionary<string,string> files)
        {
            return PayloadPaths(files, Client, Root, Driver, Split);
        }

        sealed class NewLayout : IDisposable
        {
            readonly DirectoryLease lease = new DirectoryLease();
            readonly List<string> written = new List<string>();
            readonly Stack<string> folders = new Stack<string>();
            bool home, broker, driver, custom, locked, runtime;
            internal void Create(string owner, Dictionary<string,string> files, string sourceDb, string digest, bool reuseClient = false)
            {
                Require(Split);
                TrustedParents(DefaultRoot);
                if (!reuseClient && !Same(Client, DefaultRoot)) lease.HoldParents(Client);
                FreshDirectory(DefaultRoot, Public);
                home = true;
                FreshDirectory(Root, Public);
                broker = true;
                FreshDirectory(Driver, Public);
                driver = true;
                if (!reuseClient && !Same(Client, DefaultRoot))
                {
                    FreshDirectory(Client, Public);
                    custom = true;
                    lease.Hold(Client);
                    locked = true;
                    Protected(Client, true, false);
                }
                foreach (string path in PayloadPaths(files))
                {
                    if (reuseClient && Same(Path.GetDirectoryName(path), Client)) continue;
                    string name = Path.GetFileName(path);
                    using (var src = Package.Open(name))
                        Write(path, src, Public, files[name]);
                    written.Add(path);
                }
                // For a reused client its previous UI has already been set aside.
                // Create each directory with the same protected ACL as the host.
                var ui = UiPayload.Embedded(files);
                string uiRoot = Path.Combine(Client, UiPayload.Folder);
                foreach (string dir in new[] { "" }.Concat(ui.Directories))
                {
                    string path = UiPayload.Location(uiRoot, dir);
                    FreshDirectory(path, Public);
                    folders.Push(path);
                }
                using (var archive = Package.Open(UiPayload.Archive))
                    ui.Visit(archive, PackagePins.UiArchive, delegate(string name, Action<Stream> unpack, string hash)
                    {
                        string path = UiPayload.Location(uiRoot, name);
                        Write(path, unpack, Public, hash);
                        written.Add(path);
                    });
                string marker = Path.Combine(Root, ".winflux-install-owner.json");
                WriteText(marker, new JavaScriptSerializer().Serialize(new
                {
                    Schema = "Winflux.AlphaOwnership.v1", OwnerSid = owner, InstallRoot = Root
                }), Public);
                written.Add(marker);
                string config = Path.Combine(Root, "owner-config.json");
                WriteText(config, OwnerConfig(owner, PackagePins.Manifest), Public);
                written.Add(config);
                FreshDirectory(Runtime, Data);
                runtime = true;
                if (digest == null)
                    WriteText(Marker, PackagePins.Manifest, Private);
                else
                {
                    using (var src = File.OpenRead(sourceDb))
                        Write(Db, src, Private, digest);
                    CheckStopped(owner);
                }
            }

            internal void Undo(bool retainSource)
            {
                if (runtime)
                {
                    if (retainSource && File.Exists(Db)) File.Delete(Db);
                    if (File.Exists(Marker)) File.Delete(Marker);
                    // Do not discard an unexpected store or any unrecognised files.
                    Directory.Delete(Runtime, false);
                }
                foreach (var path in written) File.Delete(path);
                while (folders.Count != 0) Directory.Delete(folders.Pop(), false);
                if (locked) lease.Release();
                if (custom && locked) Directory.Delete(Client, false);
                if (driver) Directory.Delete(Driver, false);
                if (broker) Directory.Delete(Root, false);
                if (home) Directory.Delete(DefaultRoot, false);
            }
            public void Dispose() { lease.Dispose(); }
        }
    }
}
