using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed class DailyQuiescence
{
    [JsonRequired] public string? Schema { get; set; }
    [JsonRequired] public Guid RequestId { get; set; }
    [JsonRequired] public DateTimeOffset ObservationStartedUtc { get; set; }
    [JsonRequired] public DateTimeOffset IssuedUtc { get; set; }
    [JsonRequired] public string? OwnerSid { get; set; }
    [JsonRequired] public string? InstallRoot { get; set; }
    [JsonRequired] public string? InstallMarkerSha256 { get; set; }
    [JsonRequired] public string? ManifestSha256 { get; set; }
    [JsonRequired] public string? BrokerState { get; set; }
    [JsonRequired] public string? WorkerState { get; set; }
    [JsonRequired] public string? DriverState { get; set; }
    [JsonRequired] public bool DeviceEndpointAbsent { get; set; }
    [JsonRequired] public bool WfpManagementObjectsAbsent { get; set; }
    [JsonRequired] public string? PersistedState { get; set; }
    [JsonRequired] public bool ResultKnown { get; set; }
    [JsonRequired] public List<DailyRuntimeFile>? RuntimeFiles { get; set; }
    [JsonRequired] public List<string>? RuntimeDirectories { get; set; }
}
internal sealed class DailyRuntimeFile
{
    [JsonRequired] public string? Path { get; set; }
    [JsonRequired] public string? Sha256 { get; set; }
    [JsonRequired] public long Length { get; set; }
}
internal sealed class DailyDisabled
{
    [JsonRequired] public string? Schema { get; set; }
    [JsonRequired] public uint ExpectedStartType { get; set; }
    [JsonRequired] public DailyQuiescence? Quiescence { get; set; }
}
internal sealed class DailyMigration
{
    [JsonRequired] public string? Schema { get; set; }
    [JsonRequired] public Guid RequestId { get; set; }
    [JsonRequired] public string? OwnerSid { get; set; }
    [JsonRequired] public string? InstallRoot { get; set; }
    [JsonRequired] public string? InstallMarkerSha256 { get; set; }
    [JsonRequired] public string? ManifestSha256 { get; set; }
    [JsonRequired] public string? SourceDatabaseSha256 { get; set; }
    [JsonRequired] public string? DatabaseSha256 { get; set; }
    [JsonRequired] public long SavedRevision { get; set; }
}

internal static class Program
{
    private const string Root = @"C:\Program Files\WinfluxExperimental";
    private const int MaxBytes = 65536;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 16
    };

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 5 || !Guid.TryParseExact(args[0], "D", out var request) || request == Guid.Empty ||
                !IsHash(args[1]) || !IsHash(args[3]) || !IsHash(args[4]) || args[2] is not ("--quiescence" or "--disabled" or "--retired" or "--migration"))
                throw new InvalidDataException("Expected request GUID, raw SHA256, exact daily mode, trusted manifest SHA256, and trusted install-marker SHA256.");
            byte[] bytes = ReadBounded(Console.OpenStandardInput());
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(args[1])))
                throw new InvalidDataException("Raw receipt digest mismatch.");
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            RejectDuplicates(document.RootElement);
            byte[] canonical;
            switch (args[2])
            {
                case "--migration":
                    var migration = document.RootElement.Deserialize<DailyMigration>(Options) ?? throw new JsonException("Migration receipt must be an object.");
                    ValidateMigration(migration, request, args[3], args[4]);
                    canonical = JsonSerializer.SerializeToUtf8Bytes(migration, Options);
                    break;
                case "--disabled":
                    var wrapper = document.RootElement.Deserialize<DailyDisabled>(Options) ?? throw new JsonException("Disabled receipt must be an object.");
                    if (wrapper.Schema != "Winflux.Daily.DisabledQuiescence.v1" || wrapper.ExpectedStartType != 4 || wrapper.Quiescence is null)
                        throw new InvalidDataException("Exact disabled wrapper and StartType 4 required.");
                    ValidateQuiescence(wrapper.Quiescence, request, args[3], args[4], "Winflux.Daily.Quiescence.v1", disabled: true);
                    canonical = JsonSerializer.SerializeToUtf8Bytes(wrapper, Options);
                    break;
                default:
                    var receipt = document.RootElement.Deserialize<DailyQuiescence>(Options) ?? throw new JsonException("Quiescence receipt must be an object.");
                    bool retired = args[2] == "--retired";
                    ValidateQuiescence(receipt, request, args[3], args[4], retired ? "Winflux.Daily.RetiredQuiescence.v1" : "Winflux.Daily.Quiescence.v1", retired: retired);
                    canonical = JsonSerializer.SerializeToUtf8Bytes(receipt, Options);
                    break;
            }
            using Stream output = Console.OpenStandardOutput();
            output.Write(canonical);
            output.WriteByte((byte)'\n');
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException or FormatException or IOException)
        {
            Console.Error.WriteLine("Daily receipt rejected: " + ex.Message);
            return 2;
        }
    }

    private static void ValidateMigration(DailyMigration r, Guid request, string manifest, string installMarker)
    {
        if (r.Schema != "Winflux.Daily.Migration.v1" || r.RequestId != request || r.InstallRoot != Root ||
            !IsUserSid(r.OwnerSid) || !FixedHash(r.InstallMarkerSha256, installMarker) || !FixedHash(r.ManifestSha256, manifest) ||
            !IsHash(r.SourceDatabaseSha256) || !IsHash(r.DatabaseSha256) ||
            r.SavedRevision < 0)
            throw new InvalidDataException("Migration receipt fields, owner, candidate binding, hashes, or revision are invalid.");
    }

    private static void ValidateQuiescence(DailyQuiescence r, Guid request, string manifest, string installMarker, string schema, bool disabled = false, bool retired = false)
    {
        string scm = retired ? "Absent" : "Stopped";
        if (r.Schema != schema || r.RequestId != request || r.ObservationStartedUtc == default || r.IssuedUtc == default ||
            r.ObservationStartedUtc.Offset != TimeSpan.Zero || r.IssuedUtc.Offset != TimeSpan.Zero ||
            r.IssuedUtc < r.ObservationStartedUtc || r.IssuedUtc - r.ObservationStartedUtc > TimeSpan.FromSeconds(30) ||
            r.IssuedUtc > DateTimeOffset.UtcNow.AddSeconds(30) || DateTimeOffset.UtcNow - r.IssuedUtc > TimeSpan.FromSeconds(120) ||
            !IsUserSid(r.OwnerSid) || r.InstallRoot != Root || !FixedHash(r.InstallMarkerSha256, installMarker) ||
            !FixedHash(r.ManifestSha256, manifest) || r.BrokerState != scm || r.WorkerState != "Absent" || r.DriverState != scm ||
            !r.DeviceEndpointAbsent || !r.WfpManagementObjectsAbsent || r.PersistedState is not ("Idle" or "Stopped") || !r.ResultKnown ||
            r.RuntimeFiles is not { Count: 1 } || r.RuntimeDirectories is not { Count: 1 } || r.RuntimeDirectories[0] != "runtime" ||
            r.RuntimeFiles[0] is not { Path: "runtime/experiment.db", Length: >= 100 and <= 67108864 } file || !IsHash(file.Sha256))
            throw new InvalidDataException("Daily quiescence evidence does not prove the exact fixed stopped/absent state.");
        _ = disabled; // StartType is independently bound by the exact disabled wrapper.
    }

    private static bool IsUserSid(string? value)
    {
        if (value is null || !System.Text.RegularExpressions.Regex.IsMatch(value, @"^S-1-(5-21(?:-[0-9]+){4}|12-1(?:-[0-9]+){4})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)) return false;
        try { return new SecurityIdentifier(value).Value == value; }
        catch (Exception ex) when (ex is ArgumentException or PlatformNotSupportedException) { return false; }
    }
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool FixedHash(string? actual, string expected) => IsHash(actual) && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual!), Convert.FromHexString(expected));
    private static byte[] ReadBounded(Stream input)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            if (output.Length + count > MaxBytes) throw new InvalidDataException("Receipt exceeds strict input bound.");
            output.Write(buffer, 0, count);
        }
        byte[] bytes = output.ToArray();
        _ = new System.Text.UTF8Encoding(false, true).GetString(bytes);
        return bytes;
    }
    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("Duplicate JSON property: " + property.Name);
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) RejectDuplicates(item);
    }
}
