using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Winflux.Setup
{
    // SHA256SUMS binds this client-only index. SYSTEM never has to read the
    // configurable client path. ZIP member names are not used as destinations.
    internal sealed class UiPayload
    {
        internal const string Manifest = "AppRoute.Desktop.UI.sha256", Archive = "UI.zip";
        internal const string Folder = "UI";
        internal const string Executable = "Winflux.UI.exe";
        static readonly string[] Required = {
            Executable, "LICENSE", "LICENSES.chromium.html", "version",
            "THIRD-PARTY.md", "SEREIN-LICENSE.md", "SEREIN-TRADEMARKS.md", "SEREIN-THIRD-PARTY.md",
            "chrome_100_percent.pak", "chrome_200_percent.pak", "d3dcompiler_47.dll", "dxcompiler.dll",
            "electron_wer.dll", "ffmpeg.dll", "icudtl.dat", "resources.pak", "snapshot_blob.bin",
            "v8_context_snapshot.bin", "vk_swiftshader_icd.json", "vk_swiftshader.dll", "vulkan-1.dll",
            "locales/en-US.pak", "locales/zh-CN.pak", "resources/app/Winflux.ico",
            "resources/app/package.json", "resources/app/electron/main.cjs",
            "resources/app/electron/preload.cjs", "resources/app/electron/protocol.cjs",
            "resources/app/electron/window.cjs", "resources/app/electron/shadow.cjs",
            "resources/app/electron/geometry.cjs", "resources/app/electron/migrate.cjs",
            "resources/app/dist/index.html", "resources/app/dist/marks/tide.svg"
        };
        readonly Dictionary<string, string> files = new Dictionary<string, string>(StringComparer.Ordinal);
        internal readonly string[] Directories;
        internal IEnumerable<string> Names { get { return files.Keys; } }

        static bool Allowed(string name)
        {
            if (name.Length > 90 || Regex.IsMatch(name, @"(?:\A|/)(?:CON|NUL|PRN|AUX|COM[0-9]|LPT[0-9])(?:\.|/|\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
            return Required.Contains(name) ||
                Regex.IsMatch(name, @"\Alocales/[a-z]{2,3}(?:-(?:[A-Z]{2}|[0-9]{3}))?\.pak\z") ||
                Regex.IsMatch(name, @"\Aresources/app/dist/assets/[a-zA-Z0-9_-]+\.(?:css|js)\z");
        }

        internal UiPayload(Stream stream, string pin)
        {
            if (stream.Length > 65536) throw new InvalidDataException();
            Package.Verify(stream, pin);
            stream.Position = 0;
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directories = new SortedSet<string>(StringComparer.Ordinal);
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), false))
            {
                string row;
                while ((row = reader.ReadLine()) != null)
                {
                    if (!Regex.IsMatch(row, @"\A[A-F0-9]{64}  ") || files.Count >= 512)
                        throw new InvalidDataException();
                    string name = row.Substring(66);
                    if (!Allowed(name) || !unique.Add(name)) throw new InvalidDataException();
                    files.Add(name, row.Substring(0, 64));
                    for (int i = name.IndexOf('/'); i >= 0; i = name.IndexOf('/', i + 1))
                        directories.Add(name.Substring(0, i));
                }
            }
            if (!Required.All(files.ContainsKey) ||
                !Names.Any(n => n.EndsWith(".js", StringComparison.Ordinal)) ||
                !Names.Any(n => n.EndsWith(".css", StringComparison.Ordinal)))
                throw new InvalidDataException();
            Directories = directories.ToArray();
        }

        internal static UiPayload Embedded(Dictionary<string, string> package)
        {
            using (var stream = Package.Open(Manifest))
                return new UiPayload(stream, package[Manifest]);
        }

        internal void Visit(Stream stream, string pin, Action<string, Action<Stream>, string> write)
        {
            Package.Verify(stream, pin);
            stream.Position = 0;
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                if (archive.Entries.Count != files.Count) throw new InvalidDataException();
                long remaining = 768L * 1024 * 1024;
                var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
                foreach (var entry in archive.Entries)
                {
                    if (!files.ContainsKey(entry.FullName) || entries.ContainsKey(entry.FullName) ||
                        entry.Length <= 0 || entry.Length > remaining || entry.ExternalAttributes != 0)
                        throw new InvalidDataException();
                    remaining -= entry.Length;
                    entries.Add(entry.FullName, entry);
                }
                var codec = new UiCompression();
                foreach (var file in files)
                {
                    var entry = entries[file.Key];
                    using (var input = entry.Open())
                        write(file.Key, target => codec.Unpack(input, entry.Length, target), file.Value);
                }
            }
        }

        internal static string Location(string root, string name)
        {
            return Path.Combine(root, name.Replace('/', '\\'));
        }

        internal void VerifyTree(string client, Action<string, bool> checkAccess)
        {
            string root = Path.Combine(client, Folder);
            var expected = new HashSet<string>(Names.Concat(Directories), StringComparer.Ordinal);
            foreach (string dir in new[] { "" }.Concat(Directories))
            {
                string folder = Location(root, dir);
                checkAccess(folder, true);
                foreach (string path in Directory.GetFileSystemEntries(folder))
                    if (!expected.Remove(path.Substring(root.Length + 1).Replace('\\', '/')))
                        throw new InvalidDataException();
            }
            if (expected.Count != 0) throw new InvalidDataException();
            foreach (var file in files)
            {
                string path = Location(root, file.Key);
                checkAccess(path, false);
                using (var input = File.OpenRead(path)) Package.Verify(input, file.Value);
            }
        }

        // Both parent directories stay pinned by the installer. Rename only
        // the verified UI folder. Never merge it with a pre-existing tree.
        internal static void MoveTree(string fromClient, string toClient)
        {
            Directory.Move(Path.Combine(fromClient, Folder), Path.Combine(toClient, Folder));
        }

        // Remove only the verified inventory. Never recurse into unexpected
        // directories, even if a file appears after the final verification.
        internal void DeleteTree(string client)
        {
            string root = Path.Combine(client, Folder);
            foreach (string name in Names) File.Delete(Location(root, name));
            foreach (string dir in Directories.Reverse()) Directory.Delete(Location(root, dir), false);
            Directory.Delete(root, false);
        }
    }

    internal static partial class Install
    {
        static UiPayload CheckUi(string client, Dictionary<string, string> package)
        {
            string hash;
            if (!package.TryGetValue(UiPayload.Manifest, out hash)) return null; // Pre-Electron installation.
            string manifest = Path.Combine(client, UiPayload.Manifest);
            Protected(manifest, false, false);
            UiPayload ui;
            using (var input = File.OpenRead(manifest))
                ui = new UiPayload(input, hash);
            ui.VerifyTree(client, (path, dir) => Protected(path, dir, false));
            return ui;
        }
    }
}
