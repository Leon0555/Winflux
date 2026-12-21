using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed record BrokerInstallConfiguration(string Schema, string OwnerSid, string ManifestSha256, string InstallMarkerSha256, string DriverImageRelativePath);
internal sealed class BrokerInstallation
{
    internal const string ServiceName = "AppRoute.Experimental.Broker";
    internal const string ServiceMode = "--experimental-broker-service", WorkerMode = "--experimental-managed-worker";
    internal const string AttributedSchema = "Winflux.Attributed.Install.v1";
    internal const string AttributedDllSha256 = "C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2";
    internal const string AttributedDriverSha256 = "8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2";
    internal static string ExpectedRoot => InstallLocation.Expected();
    internal string Root
    {
        get;
    }
    internal string Image => Path.Combine(Root, "AppRoute.Service.exe");
    internal string DriverImage
    {
        get;
    }
    internal string OwnerSid
    {
        get;
    }
    internal string ManifestSha256
    {
        get;
    }
    internal string InstallMarkerSha256
    {
        get;
    }
    internal string WorkerMutex => @"Global\AppRoute.Experimental.Worker." + OwnerSid;
    internal string DataDirectory => Path.Combine(Root, "runtime");
    private BrokerInstallation(string root, BrokerInstallConfiguration config)
    {
        Root = root;
        OwnerSid = config.OwnerSid;
        DriverImage = Below(config.Schema == AttributedSchema ? InstallLocation.DriverRoot : root, config.DriverImageRelativePath);
        ManifestSha256 = config.ManifestSha256.ToUpperInvariant();
        InstallMarkerSha256 = config.InstallMarkerSha256.ToUpperInvariant();
    }

    internal static BrokerInstallation LoadCurrent(
        string? suppliedConfig = null,
        bool readOnlyExistingRuntime = false,
        QuiescenceTrace? trace = null,
        bool attributed = false)
    {
        QuiescenceTrace.Call(trace, QuiescencePhase.SystemIdentity, () => DriverDeviceAuthorization.AssertCurrent(true));
        string root = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
        if (!Environment.Is64BitProcess || !string.Equals(root, ExpectedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The x64 service must match its registered install location.");
        AssertProtected(root, true);
        AssertTrustedAncestors(root);
        string configPath = Path.Combine(root, "owner-config.json");
        AssertProtected(configPath, false);
        if (suppliedConfig is not null && !string.Equals(suppliedConfig, configPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only the fixed protected install configuration is accepted.");
        var config = ExperimentalProtocol.Parse<BrokerInstallConfiguration>(ReadBounded(configPath));
        ValidateConfiguration(config, attributed);
        string marker = Path.Combine(root, ".winflux-install-owner.json");
        AssertProtected(marker, false);
        if (FileHash(marker) != config.InstallMarkerSha256.ToUpperInvariant())
            throw new InvalidDataException("Installation marker hash mismatch.");
        // The protected marker remains a Release-owned document. Check identity binding without
        // accepting marker fields as paths/commands or importing a production Profile.
        using (var doc = JsonDocument.Parse(ReadBounded(marker)))
        {
            var m = doc.RootElement;
            if (m.GetProperty("Schema").GetString() != "Winflux.AlphaOwnership.v1" || m.GetProperty("OwnerSid").GetString() != config.OwnerSid ||
                !string.Equals(m.GetProperty("InstallRoot").GetString(), root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Installation marker identity mismatch.");
        }
        string manifestPath = Path.Combine(root, "SHA256SUMS");
        AssertProtected(manifestPath, false);
        if (FileHash(manifestPath) != config.ManifestSha256.ToUpperInvariant())
            throw new InvalidDataException("Manifest hash mismatch.");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manifestHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in new UTF8Encoding(false, true).GetString(ReadBounded(manifestPath)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string row = line.TrimEnd('\r');
            if (row.Length < 67 || row[64..66] != "  " || !Hash(row[..64]))
                throw new InvalidDataException("Invalid manifest row.");
            string name = row[66..];
            // Desktop-only entries are checked by Setup. Never access the configurable
            // client directory from this SYSTEM process.
            if (attributed && InstallLocation.DesktopOnly(name)) continue;
            string baseDir = attributed && InstallLocation.DriverFile(name) ? InstallLocation.DriverRoot : root;
            string path = Below(baseDir, name);
            if (!files.Add(path) || files.Count > 512)
                throw new InvalidDataException("Duplicate/oversized manifest.");
            manifestHashes.Add(row[66..], row[..64]);
            AssertProtected(path, false);
            for (string? folder = Path.GetDirectoryName(path); folder is not null && folder.StartsWith(root, StringComparison.OrdinalIgnoreCase); folder = Path.GetDirectoryName(folder))
                AssertProtected(folder, true);
            if (FileHash(path) != row[..64].ToUpperInvariant())
                throw new InvalidDataException("Protected payload hash mismatch.");
        }
        if (attributed)
            ValidateAttributedPayloads(manifestHashes);
        var result = new BrokerInstallation(root, config);
        foreach (string required in new[]
        {
            result.Image,
            Path.Combine(root, "AppRoute.Service.dll"),
            Path.Combine(root, "AppRoute.Contracts.dll"),
            Path.Combine(root, "AppRoute.Service.deps.json"),
            Path.Combine(root, "AppRoute.Service.runtimeconfig.json"),
            result.DriverImage
        })
            if (!files.Contains(required))
                throw new InvalidDataException("Required fixed payload absent from manifest.");
        if (!string.Equals(Environment.ProcessPath, result.Image, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Broker/worker must use the fixed installed apphost.");
        // No unmanifested DLL/runtime components may be injected through the application directory.
        var folders = new Queue<string>();
        folders.Enqueue(root);
        if (attributed) folders.Enqueue(InstallLocation.DriverRoot);
        int folderCount = 0;
        while (folders.TryDequeue(out var folder))
        {
            if (++folderCount > 128)
                throw new InvalidDataException("Installation directory bound exceeded.");
            AssertProtected(folder, true);
            foreach (string path in Directory.EnumerateFiles(folder))
                if (!files.Contains(path) && !(folder == root && Path.GetFileName(path) is "owner-config.json" or "SHA256SUMS" or ".winflux-install-owner.json"))
                    throw new InvalidDataException("Unmanifested installed file.");
            foreach (string child in Directory.EnumerateDirectories(folder))
                if (!string.Equals(child, result.DataDirectory, StringComparison.OrdinalIgnoreCase))
                    folders.Enqueue(child);
        }
        if (!Directory.Exists(result.DataDirectory))
        {
            if (readOnlyExistingRuntime)
                throw new DirectoryNotFoundException("Existing protected runtime directory required for observation.");
            var folder = Directory.CreateDirectory(result.DataDirectory);
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            foreach (string sid in new[] { "S-1-5-18", "S-1-5-32-544" })
                acl.AddAccessRule(new(
                    new SecurityIdentifier(sid),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            folder.SetAccessControl(acl);
        }
        AssertProtected(result.DataDirectory, true);
        foreach (string path in Directory.EnumerateFiles(result.DataDirectory))
            AssertProtected(path, false, false);
        return result;
    }
    // Pure configuration seam; LoadCurrent retains all actual SYSTEM/path/ACL/hash checks.
    internal static void ValidateConfiguration(BrokerInstallConfiguration config, bool attributed = false)
    {
        if (config.Schema != (attributed ? AttributedSchema : "Winflux.Experimental.Install.v1") ||
            new SecurityIdentifier(config.OwnerSid).Value != config.OwnerSid || !Hash(config.ManifestSha256) ||
            !Hash(config.InstallMarkerSha256))
            throw new InvalidDataException("Invalid protected installation configuration.");
        if (!(config.OwnerSid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || config.OwnerSid.StartsWith("S-1-12-1-", StringComparison.Ordinal)))
            throw new InvalidDataException("Installation-owner must be an individual Windows user SID.");
        if (config.DriverImageRelativePath != (attributed ? "WinDivert64.sys" : "driver/AppRoute.sys"))
            throw new InvalidDataException("Fixed driver payload path required.");
    }
    internal static void ValidateAttributedPayloads(IReadOnlyDictionary<string, string> manifest)
    {
        foreach (var pair in new[] { ("WinDivert.dll", AttributedDllSha256), ("WinDivert64.sys", AttributedDriverSha256) })
            if (!manifest.Keys.Contains(pair.Item1, StringComparer.Ordinal) ||
                !manifest.TryGetValue(pair.Item1, out var hash) ||
                !string.Equals(hash, pair.Item2, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Exact attributed payload pairing required.");
    }
    internal static void ValidateLocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length is < 3 or > 1024 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.Contains('/') || path[2..].Contains(':') || path.Any(char.IsControl) || path.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0 ||
            !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase) || path.Split('\\').Skip(1).Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ')))
            throw new InvalidDataException("Canonical local path required.");
    }
    private static string Below(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Split(['\\', '/']).Any(p => p is "" or "." or ".."))
            throw new InvalidDataException("Invalid manifest path.");
        string path = Path.GetFullPath(Path.Combine(root, relative));
        ValidateLocalPath(path);
        if (!path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Path escaped installation.");
        return path;
    }
    private static bool Hash(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    private static string FileHash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
    internal static byte[] ReadBounded(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > ExperimentalProtocol.MaximumFrameBytes)
            throw new InvalidDataException("File size bound exceeded.");
        byte[] result = new byte[(int)file.Length];
        file.ReadExactly(result);
        return result;
    }
    internal static void AssertProtected(string path, bool directory, bool requireProtected = true)
    {
        ValidateLocalPath(path);
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Reparse installation path forbidden.");
        FileSystemSecurity acl = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        ValidateAcl(acl.GetOwner(typeof(SecurityIdentifier))?.Value, !requireProtected || acl.AreAccessRulesProtected,
            acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(r => (r.IdentityReference.Value, r.AccessControlType, r.FileSystemRights)));
    }
    internal static void AssertTrustedAncestors(string root)
    {
        const string installer = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        for (string? path = Path.GetDirectoryName(root); path is not null; path = Path.GetDirectoryName(path))
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException("Reparse install ancestor.");
            var acl = new DirectoryInfo(path).GetAccessControl();
            string? owner = acl.GetOwner(typeof(SecurityIdentifier))?.Value;
            if (owner is not ("S-1-5-18" or "S-1-5-32-544") && owner != installer)
                throw new UnauthorizedAccessException("Untrusted install ancestor ownership.");
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == AccessControlType.Allow && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                    rule.IdentityReference.Value is not ("S-1-5-18" or "S-1-5-32-544") && rule.IdentityReference.Value != installer &&
                    InstallLocation.AllowsAncestorReplacement(path, rule.FileSystemRights))
                    throw new UnauthorizedAccessException("Ancestor allows untrusted replacement/repermission.");
        }
    }
    internal static void ValidateAcl(string? objectOwner, bool protectedAcl, IEnumerable<(string Sid, AccessControlType Type, FileSystemRights Rights)> rules)
    {
        if (objectOwner is not ("S-1-5-18" or "S-1-5-32-544") || !protectedAcl)
            throw new UnauthorizedAccessException("Installation objects require protected SYSTEM/Administrators ownership.");
        const FileSystemRights write = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (var rule in rules)
            if (rule.Type == AccessControlType.Allow && rule.Sid is not ("S-1-5-18" or "S-1-5-32-544") && (rule.Rights & write) != 0)
                throw new UnauthorizedAccessException("Untrusted install object write/repermission access.");
    }
}
