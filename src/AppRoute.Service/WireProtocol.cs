using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Service;

public static class WireProtocol
{
    public const int MaximumFrame = 1024 * 1024;
    public static readonly JsonSerializerOptions Json = WireJson.CreateOptions();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length is 0 or > MaximumFrame)
            throw new InvalidDataException("Invalid frame length.");
        var body = new byte[(int)length];
        await stream.ReadExactlyAsync(body, token);
        return body;
    }

    public static async Task WriteFrameAsync(Stream stream, ServiceResponse response, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(response, Json);
        if (body.Length > MaximumFrame)
            throw new InvalidDataException("Response too large.");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)body.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    public static ServiceRequest Parse(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaximumFrame)
            throw new JsonException();
        string json = StrictUtf8.GetString(bytes);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicates(document.RootElement);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException();
        var request = JsonSerializer.Deserialize<ServiceRequest>(json, Json) ?? throw new JsonException();
        var version = root.EnumerateObject().FirstOrDefault(p => p.Name.Equals("version", StringComparison.OrdinalIgnoreCase)).Value;
        if (version.ValueKind != JsonValueKind.Object ||
            !version.EnumerateObject().Any(p => p.Name.Equals("major", StringComparison.OrdinalIgnoreCase)) ||
            !version.EnumerateObject().Any(p => p.Name.Equals("minor", StringComparison.OrdinalIgnoreCase)) ||
            request.Version is null || request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Operation))
            throw new JsonException();
        return request;
    }

    internal static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in element.EnumerateObject())
            {
                if (!names.Add(p.Name))
                    throw new JsonException("Duplicate field.");
                RejectDuplicates(p.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                RejectDuplicates(item);
    }
}
