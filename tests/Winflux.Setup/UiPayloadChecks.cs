using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using AppRoute.Contracts;

namespace Winflux.Setup
{
    // No executable payload or product resources are linked into this test binary.
    internal static class PackagePins
    {
        internal const int Count = 19;
        internal const string Version = "2026.12.24.14", Release = "2.0.0", Layout = "";
        internal const string Desktop = "", UiArchive = "", Maintenance = "";
        internal const string Manifest = "1000000000000000000000000000000000000000000000000000000000000001";
        internal const string Broker = "2000000000000000000000000000000000000000000000000000000000000002";
        internal const string Driver = "3000000000000000000000000000000000000000000000000000000000000003";
    }

    internal static class UiPayloadChecks
    {
        static readonly string[] Names = {
            "Winflux.UI.exe", "LICENSE", "LICENSES.chromium.html", "version", "THIRD-PARTY.md",
            "SEREIN-LICENSE.md", "SEREIN-TRADEMARKS.md", "SEREIN-THIRD-PARTY.md",
            "chrome_100_percent.pak", "chrome_200_percent.pak", "d3dcompiler_47.dll", "dxcompiler.dll",
            "electron_wer.dll", "ffmpeg.dll", "icudtl.dat", "resources.pak", "snapshot_blob.bin",
            "v8_context_snapshot.bin", "vk_swiftshader_icd.json", "vk_swiftshader.dll", "vulkan-1.dll",
            "locales/en-US.pak", "locales/zh-CN.pak", "locales/es-419.pak", "resources/app/Winflux.ico",
            "resources/app/package.json", "resources/app/electron/main.cjs", "resources/app/electron/preload.cjs",
            "resources/app/electron/window.cjs", "resources/app/electron/geometry.cjs", "resources/app/electron/shadow.cjs",
            "resources/app/electron/migrate.cjs", "resources/app/electron/protocol.cjs",
            "resources/app/dist/index.html", "resources/app/dist/marks/tide.svg",
            "resources/app/dist/assets/index-a.js", "resources/app/dist/assets/index-b.css"
        };
        static int rejected;
        static void Reject(Action check)
        {
            try { check(); }
            catch (InvalidDataException) { rejected++; return; }
            throw new Exception("Expected invalid UI payload rejection.");
        }

        static byte[] Bytes(string content) { return Encoding.UTF8.GetBytes(content); }
        static string Hash(byte[] blob) { using (var data = new MemoryStream(blob)) return Package.Hash(data); }
        static UiPayload Read(IEnumerable<string> names, string pin = null)
        {
            byte[] body = Bytes(string.Join("\n", names.Select(n => Hash(Bytes(n)) + "  " + n)));
            using (var input = new MemoryStream(body)) return new UiPayload(input, pin ?? Hash(body));
        }
        static byte[] Archive(IEnumerable<string> names, int flags = 0, bool corrupt = false)
        {
            var codec = new UiCompression();
            using (var buffer = new MemoryStream())
            {
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                    foreach (string name in names)
                    {
                        var item = zip.CreateEntry(name);
                        item.ExternalAttributes = flags;
                        byte[] body = Bytes(corrupt ? "changed" : name);
                        using (var output = item.Open())
                        using (var input = new MemoryStream(body)) codec.Pack(input, output);
                    }
                return buffer.ToArray();
            }
        }
        static void Verify(UiPayload ui, Stream input, string digest)
        {
            int count = 0;
            ui.Visit(input, digest, (name, content, hash) =>
            {
                Package.Verify(content, hash);
                count++;
            });
            if (count != ui.Names.Count()) throw new Exception("Incomplete inventory");
        }
        static void Verify(UiPayload ui, byte[] blob, string digest = null)
        {
            using (var data = new MemoryStream(blob)) Verify(ui, data, digest ?? Hash(blob));
        }
        static void CheckTree(UiPayload ui)
        {
            var parent = AppDomain.CurrentDomain.BaseDirectory;
            string client = Path.Combine(parent, "模拟 客户端 " + Guid.NewGuid().ToString("N"));
            string root = Path.Combine(client, "UI");
            if (Directory.Exists(client) || File.Exists(client)) throw new IOException();
            Directory.CreateDirectory(root);
            foreach (string item in ui.Directories) Directory.CreateDirectory(UiPayload.Location(root, item));
            using (var data = new MemoryStream(Archive(Names)))
                ui.Visit(data, Hash(data.ToArray()), (name, input, hash) =>
                {
                    using (var output = File.Open(UiPayload.Location(root, name), FileMode.CreateNew))
                        input(output);
                });
            // Plain user fixture. Protected ACL ownership is checked only by the elevated installer.
            Action<string, bool> checkType = (path, directory) =>
            {
                var attr = File.GetAttributes(path);
                if ((attr & FileAttributes.ReparsePoint) != 0 || ((attr & FileAttributes.Directory) != 0) != directory)
                    throw new InvalidDataException();
            };
            ui.VerifyTree(client, checkType);
            string extra = Path.Combine(root, "resources", "app", "extra");
            Directory.CreateDirectory(extra);
            Reject(() => ui.VerifyTree(client, checkType));
            Directory.Delete(extra, false);
            string target = Path.Combine(root, Names[0]);
            File.WriteAllBytes(target, Bytes("changed"));
            Reject(() => ui.VerifyTree(client, checkType));
            File.Delete(target);
            Reject(() => ui.VerifyTree(client, checkType));
            File.WriteAllBytes(target, Bytes(Names[0]));
            ui.VerifyTree(client, checkType);
            var backup = client + "-previous";
            Directory.CreateDirectory(backup);
            UiPayload.MoveTree(client, backup);
            ui.VerifyTree(backup, checkType);
            Directory.CreateDirectory(root);
            try
            {
                UiPayload.MoveTree(backup, client);
                throw new Exception("Should not merge UI trees");
            }
            catch (IOException) { }
            Directory.Delete(root, false);
            UiPayload.MoveTree(backup, client);
            ui.VerifyTree(client, checkType);
            Directory.Delete(backup, false);
            ui.DeleteTree(client);
            Directory.Delete(client, false);
        }
        static void CheckBlocks()
        {
            var encoder = new UiCompression();
            var decoder = new UiCompression();
            byte[] body = new byte[UiCompression.Block + 7];
            body[0] = 7;
            body[UiCompression.Block] = 11;
            byte[] packed;
            using (var output = new MemoryStream())
            using (var input = new MemoryStream(body))
            {
                encoder.Pack(input, output);
                packed = output.ToArray();
            }
            Package.Verify(target => decoder.Unpack(new MemoryStream(packed), packed.Length, target), Hash(body));
            Reject(() => decoder.Unpack(new MemoryStream(packed), packed.Length - 1, Stream.Null));
            Reject(() => decoder.Unpack(new MemoryStream(packed, 0, packed.Length - 1), packed.Length, Stream.Null));
            Reject(() => decoder.Unpack(new MemoryStream(packed), packed.Length + 1, Stream.Null));
            Reject(() => decoder.Unpack(new MemoryStream(new byte[5]), 5, Stream.Null));
            packed[4] ^= 0xFF;
            Reject(() => decoder.Unpack(new MemoryStream(packed), packed.Length, Stream.Null));
            Buffer.BlockCopy(BitConverter.GetBytes(int.MaxValue), 0, packed, 0, 4);
            Reject(() => decoder.Unpack(new MemoryStream(packed), packed.Length, Stream.Null));
        }

        static void CheckLaunchers()
        {
            const string home = @"D:\Program Files\Winflux";
            var inventory = new Dictionary<string, string>();
            Reject(() => Install.LauncherPath(home, inventory));
            inventory.Add("AppRoute.Desktop.exe", "old");
            if (Install.LauncherPath(home, inventory) != home + @"\AppRoute.Desktop.exe") throw new Exception("Legacy launcher");
            inventory.Add("Winflux.exe", "current");
            Reject(() => Install.LauncherPath(home, inventory));
            inventory.Remove("AppRoute.Desktop.exe");
            if (Install.LauncherPath(home, inventory) != home + @"\Winflux.exe" ||
                !InstallLocation.DesktopOnly("Winflux.exe") || !InstallLocation.DesktopOnly("AppRoute.Desktop.exe") ||
                InstallLocation.DesktopOnly("Winflux.Other.exe")) throw new Exception("Launcher inventory");
        }

        static void Main(string[] args)
        {
            SetupHandoffProbe.CheckPackageBinding();
            Install.CheckPolicy();
            CheckLaunchers();
            CheckBlocks();
            if (!InstallLocation.DesktopOnly(UiPayload.Manifest) || InstallLocation.DriverFile(UiPayload.Manifest))
                throw new Exception("UI index must be client-only.");
            var ui = Read(Names);
            Verify(ui, Archive(Names.Reverse()));
            CheckTree(ui);
            Reject(() => Read(Names, new string('0', 64)));
            Reject(() => Read(Names.Skip(1)));
            Reject(() => Read(Names.Concat(new[] { "resources/app/electron/MAIN.cjs" })));
            foreach (string name in new[] {
                "../Winflux.UI.exe", @"C:\file", "/file", @"\\server\share", @"locales\fr.pak",
                "resources/app/electron/../../outside.cjs", "resources/app/dist/assets/CON.js",
                "resources/app/electron/foo.cjs:ads", "resources/app/electron/x.cjs.",
                "resources/app/electron/Lpt1.cjs", "resources/app/electron/other.cjs", "resources/app/node_modules/test.js",
                "resources/default_app.asar", "unexpected.dll", "locales/x.pak ", "UI.zip",
                "resources/app/dist/assets/" + new string('a', 75) + ".js"
            }) Reject(() => Read(Names.Concat(new[] { name })));
            Reject(() => Verify(ui, Archive(Names), new string('0', 64)));
            Reject(() => Verify(ui, Archive(Names, corrupt: true)));
            Reject(() => Verify(ui, Archive(Names, flags: (int)FileAttributes.ReparsePoint)));
            Reject(() => Verify(ui, Archive(Names.Skip(1))));
            Reject(() => Verify(ui, Archive(Names.Concat(new[] { "extra" }))));
            Reject(() => Verify(ui, Archive(Names.Skip(1).Concat(new[] { Names[1] }))));
            Reject(() => Verify(ui, Archive(Names.Skip(1).Concat(new[] { "../Winflux.UI.exe" }))));
            Console.WriteLine("PASS setup identity, upgrade and receipt policies, UI archive and disk round trips and {0} rejection cases", rejected);
            if (args.Length == 0) return;
            if (args.Length != 4) throw new ArgumentException();
            using (var index = File.OpenRead(args[0])) ui = new UiPayload(index, args[1]);
            using (var zip = File.OpenRead(args[2])) Verify(ui, zip, args[3]);
            Console.WriteLine("PASS installed UI archive with {0} entries", ui.Names.Count());
        }
    }
}
