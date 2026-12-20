using System.Text;
using System.Security.AccessControl;

namespace AppRoute.Service;

internal static class DailyAttributedFirstInstall
{
    internal const string MarkerName = "first-install.sha256";
    // Called only after the attributed SCM installation, SYSTEM and runtime-lease checks.
    internal static DailyStore Open(BrokerInstallation install) => OpenProtected(install.DataDirectory, install.OwnerSid, install.ManifestSha256,
        (path, directory) =>
        {
            bool marker = Path.GetFileName(path) == MarkerName;
            BrokerInstallation.AssertProtected(path, directory, directory || marker);
            if (marker)
                DailyStartupAdmission.ValidateAcl(new FileInfo(path).GetAccessControl());
        });

    // Local filesystem seam; the production caller supplies only the verified fixed installation.
    internal static DailyStore OpenProtected(string directory, string owner, string manifestSha256, Action<string, bool> verify)
    {
        verify(directory, true);
        string database = Path.Combine(directory, "experiment.db"), marker = Path.Combine(directory, MarkerName);
        if (!File.Exists(marker))
        {
            verify(database, false);
            return new DailyStore(database, owner); // Missing databases are never reconstructed without first-install authorization.
        }
        verify(marker, false);
        var entries = Directory.EnumerateFileSystemEntries(directory).Take(2).ToArray();
        if (entries.Length != 1 || !string.Equals(entries[0], marker, StringComparison.Ordinal))
            throw new InvalidDataException("First-install marker requires an otherwise empty runtime directory.");
        if (manifestSha256.Length != 64 || manifestSha256.Any(c => !char.IsAsciiHexDigit(c) || char.IsAsciiLetterLower(c)))
            throw new InvalidDataException("Exact uppercase installation digest required.");
        DailyStore store;
        using (var file = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            byte[] bytes = new byte[64];
            if (file.Length != 64)
                throw new InvalidDataException("First-install marker must contain exactly 64 ASCII bytes.");
            file.ReadExactly(bytes);
            if (!bytes.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(manifestSha256)))
                throw new InvalidDataException("First-install manifest identity mismatch.");
            store = DailyStore.CreateOffline(database, owner);
            verify(database, false);
            var state = store.Read();
            if (state.State != AppRoute.Contracts.ExperimentalRunState.Stopped || state.SavedRevision != 0 || state.SavedConfiguration is not null)
                throw new InvalidDataException("Fresh store readback mismatch.");
            verify(marker, false);
        }
        File.Delete(marker); // Any partial creation/readback/delete failure is retained and refused on the next startup.
        return store;
    }
}
