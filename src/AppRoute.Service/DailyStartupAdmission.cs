using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace AppRoute.Service;

internal sealed class DailyStartupAdmission(FileStream gate, string root, Action<string, bool> verify) : IDisposable
{
    internal static DailyStartupAdmission Enter() => EnterFixed(false);
    internal static DailyStartupAdmission EnterMaintenance() => EnterFixed(true);
    private static DailyStartupAdmission EnterFixed(bool maintenance)
    {
        DriverDeviceAuthorization.AssertCurrent(true);
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WinfluxV3Lifecycle");
        BrokerInstallation.AssertTrustedAncestors(root);
        return Open(root, VerifyProtected, maintenance);
    }
    // Internal filesystem seam for local tests; production has no path/ACL override or creation fallback.
    internal static DailyStartupAdmission Open(string root, Action<string, bool> verify, bool maintenance = false)
    {
        verify(root, true);
        string path = Path.Combine(root, "registration.lock");
        verify(path, false);
        var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            verify(root, true);
            verify(path, false);
            if (stream.Length != 0)
                throw new InvalidDataException("Registration lock content is unknown.");
            // Both valid maintenance and damaged/unknown state refuse startup. No operation token bypass.
            var files = Directory.EnumerateFileSystemEntries(root).Take(3).ToArray();
            if (files.Length != (maintenance ? 2 : 1) ||
                files.Any(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase) &&
                !(maintenance &&
                string.Equals(p, Path.Combine(root, "maintenance.json"), StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("Daily maintenance state present or gate inventory unknown.");
            return new(stream, root, verify);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
    internal void VerifyMaintenance(Guid operation, DailyMigrationIdentity identity, string machine)
    {
        if (gate.SafeFileHandle.IsClosed || operation == Guid.Empty)
            throw new InvalidDataException();
        string path = Path.Combine(root, "maintenance.json");
        verify(root, true);
        verify(path, false);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > 4096)
            throw new InvalidDataException("Maintenance state bound.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var state = doc.RootElement;
        WireProtocol.RejectDuplicates(state);
        string S(string name) => state.GetProperty(name).GetString() ?? throw new InvalidDataException();
        bool Hash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
        string id = S("OperationId"), manifest = S("ManifestSha256"), marker = S("InstallMarkerSha256");
        // This retired, host-bound V3 maintenance gate uses a non-deployable test identity in the repository.
        if (state.EnumerateObject().Count() != 8 ||
            S("Schema") != "Winflux.Daily.V3MaintenanceAdmission.v1" || S("State") != "Maintenance" ||
            id.Length != 32 || !id.All(Uri.IsHexDigit) || !Guid.TryParseExact(id, "N", out var parsed) ||
            parsed != operation || S("Machine") != "<V3-TEST-HOST>" || machine != "<V3-TEST-HOST>" ||
            S("OwnerSid") != "S-1-5-21-710-720-730-1001" || S("OwnerSid") != identity.OwnerSid ||
            !Hash(manifest) || !Hash(marker) ||
            !manifest.Equals(identity.ManifestSha256, StringComparison.OrdinalIgnoreCase) ||
            !marker.Equals(identity.InstallMarkerSha256, StringComparison.OrdinalIgnoreCase) ||
            !DateTime.TryParseExact(
            S("RecordedUtc"),
            "o",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind,
            out var recorded) ||
            recorded.Kind != DateTimeKind.Utc)
            throw new InvalidDataException("Maintenance identity differs or is unknown.");
    }
    internal T AcquireRuntime<T>(Func<T> acquire) where T : IDisposable
    {
        try
        {
            var runtime = acquire();
            if (runtime is null)
                throw new InvalidDataException("Runtime lease missing.");
            return runtime;
        }
        finally
        {
            Dispose();
        }
    } // Runtime lease exists before registration exclusion is released.
    public void Dispose() => gate.Dispose();
    private static void VerifyProtected(string path, bool directory)
    {
        BrokerInstallation.AssertProtected(path, directory);
        FileSystemSecurity acl = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        ValidateAcl(acl);
    }
    internal static void ValidateAcl(FileSystemSecurity acl)
    {
        if (!acl.AreAccessRulesProtected || acl.GetOwner(typeof(SecurityIdentifier))?.Value is not ("S-1-5-18" or "S-1-5-32-544"))
            throw new UnauthorizedAccessException("Untrusted lifecycle gate protection.");
        var found = new HashSet<string>();
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            string sid = rule.IdentityReference.Value;
            if (sid is not ("S-1-5-18" or "S-1-5-32-544") ||
                rule.AccessControlType != AccessControlType.Allow ||
                rule.FileSystemRights != (FileSystemRights.FullControl | FileSystemRights.Synchronize) ||
                rule.IsInherited || rule.InheritanceFlags != InheritanceFlags.None || rule.PropagationFlags != PropagationFlags.None ||
                !found.Add(sid))
                throw new UnauthorizedAccessException("Unexpected lifecycle gate ACE.");
        }
        if (found.Count != 2)
            throw new UnauthorizedAccessException("Incomplete lifecycle gate DACL.");
    }
}
