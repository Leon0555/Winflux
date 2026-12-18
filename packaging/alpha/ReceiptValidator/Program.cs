using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;

internal sealed class QuiescenceReceipt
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
    [JsonRequired] public List<RuntimeFile>? RuntimeFiles { get; set; }
    [JsonRequired] public List<string>? RuntimeDirectories { get; set; }
}
internal sealed class RuntimeFile
{
    [JsonRequired] public string? Path { get; set; }
    [JsonRequired] public string? Sha256 { get; set; }
    [JsonRequired] public long Length { get; set; }
}

internal sealed class DisabledQuiescenceReceipt
{
    [JsonRequired] public string? Schema { get; set; }
    [JsonRequired] public uint ExpectedStartType { get; set; }
    [JsonRequired] public QuiescenceReceipt? Quiescence { get; set; }
}

internal static class Program
{
    private const string Schema = "Winflux.Experimental.Quiescence.v1";
    private const string DisabledSchema = "Winflux.Experimental.DisabledQuiescence.v1";
    private const string RetiredSchema = "Winflux.Experimental.RetiredQuiescence.v1";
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
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess)
                throw new InvalidDataException("Receipt validation requires Windows x64.");
            if (args.Length is not (2 or 3) || !Guid.TryParseExact(args[0], "D", out var expectedRequest) || expectedRequest == Guid.Empty || !IsHash(args[1]))
                throw new InvalidDataException("Expected request GUID and raw receipt SHA256 are required.");
            string? mode = args.Length == 3 ? args[2] : null;
            if (mode is not (null or "--disabled" or "--retired"))
                throw new InvalidDataException("Unknown receipt validation mode.");
            byte[] raw = ReadBounded(Console.OpenStandardInput(), MaxBytes);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(raw), Convert.FromHexString(args[1])))
                throw new InvalidDataException("Raw receipt hash does not match trusted expected hash.");
            using var document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            RejectDuplicateProperties(document.RootElement);
            byte[] canonical;
            if (mode == "--disabled")
            {
                var disabled = document.RootElement.Deserialize<DisabledQuiescenceReceipt>(Options);
                if (disabled is not { Schema: DisabledSchema, ExpectedStartType: 4, Quiescence: { } quiescence })
                    throw new InvalidDataException("Disabled receipt must bind the exact disabled schema, start type, and inner observation.");
                Validate(quiescence, expectedRequest);
                canonical = JsonSerializer.SerializeToUtf8Bytes(disabled, Options);
            }
            else
            {
                var receipt = document.RootElement.Deserialize<QuiescenceReceipt>(Options) ?? throw new JsonException("Receipt must be an object.");
                Validate(receipt, expectedRequest, retired: mode == "--retired");
                canonical = JsonSerializer.SerializeToUtf8Bytes(receipt, Options);
            }
            using Stream output = Console.OpenStandardOutput();
            output.Write(canonical);
            output.WriteByte((byte)'\n');
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException or FormatException or IOException)
        {
            Console.Error.WriteLine("Receipt rejected: " + ex.Message);
            return 2;
        }
    }

    private static void Validate(QuiescenceReceipt r, Guid expectedRequest, bool retired = false)
    {
        string expectedSchema = retired ? RetiredSchema : Schema;
        string expectedScmState = retired ? "Absent" : "Stopped";
        if (r.Schema != expectedSchema || r.RequestId != expectedRequest) throw new InvalidDataException("Schema or request ID mismatch.");
        if (r.ObservationStartedUtc.Offset != TimeSpan.Zero || r.IssuedUtc.Offset != TimeSpan.Zero || r.ObservationStartedUtc == default || r.IssuedUtc == default)
            throw new InvalidDataException("Receipt times must be explicit UTC timestamps.");
        var interval = r.IssuedUtc - r.ObservationStartedUtc;
        var now = DateTimeOffset.UtcNow;
        if (interval < TimeSpan.Zero || interval > TimeSpan.FromSeconds(30) || r.IssuedUtc > now.AddSeconds(30) || now - r.IssuedUtc > TimeSpan.FromSeconds(120))
            throw new InvalidDataException("Receipt observation interval or freshness is outside limits.");
        if (r.OwnerSid is null || !IsCanonicalUserSid(r.OwnerSid)) throw new InvalidDataException("OwnerSid is not a canonical local/domain or Entra user SID.");
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinfluxExperimental");
        if (!string.Equals(r.InstallRoot, root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("InstallRoot does not match fixed native Program Files root.");
        if (!IsHash(r.InstallMarkerSha256) || !IsHash(r.ManifestSha256)) throw new InvalidDataException("Marker or manifest hash is invalid.");
        if (r.BrokerState != expectedScmState || r.WorkerState != "Absent" || r.DriverState != expectedScmState || !r.DeviceEndpointAbsent || !r.WfpManagementObjectsAbsent || r.PersistedState is not ("Idle" or "Stopped") || !r.ResultKnown)
            throw new InvalidDataException("Receipt does not assert the exact successful stopped/absence state.");
        if (r.RuntimeFiles is not { Count: 1 } || r.RuntimeDirectories is not { Count: 1 } || r.RuntimeDirectories[0] != "runtime")
            throw new InvalidDataException("Only the runtime directory and one runtime file are accepted.");
        var file = r.RuntimeFiles[0];
        if (file is not { Path: "runtime/experiment.db", Length: >= 100 and <= 67108864 } || !IsHash(file.Sha256))
            throw new InvalidDataException("Runtime must contain exactly a bounded hashed experiment.db.");
    }

    private static byte[] ReadBounded(Stream input, int limit)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
        {
            if (output.Length + read > limit) throw new InvalidDataException("Receipt exceeds input bound.");
            output.Write(buffer, 0, read);
        }
        var bytes = output.ToArray();
        _ = new UTF8Encoding(false, true).GetString(bytes);
        return bytes;
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("Duplicate JSON property: " + property.Name);
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RejectDuplicateProperties(item);
    }

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool IsCanonicalUserSid(string value)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(value, @"^S-1-(5-21(?:-[0-9]+){4}|12-1(?:-[0-9]+){4})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)) return false;
        try { return new SecurityIdentifier(value).Value == value; } catch (PlatformNotSupportedException) { return false; } catch (ArgumentException) { return false; }
    }
}
