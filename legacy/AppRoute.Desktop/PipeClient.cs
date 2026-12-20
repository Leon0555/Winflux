using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Desktop;

internal sealed class PipeClient
{
    private static readonly JsonSerializerOptions Options = WireJson.CreateOptions();
    public async Task<ServiceResponse> Send(string operation, object? payload = null, long? revision = null)
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("无法获取当前用户 SID。");
        using var pipe = new NamedPipeClientStream(".", $"AppRoute.Control.v1.{sid}", PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await pipe.ConnectAsync(timeout.Token);
        var request = new ServiceRequest { Version = new(1, 0), RequestId = Guid.NewGuid(), Operation = operation, ExpectedRevision = revision, Payload = JsonSerializer.SerializeToElement(payload, Options) };
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(request, Options);
        if (data.Length > 1024 * 1024) throw new InvalidDataException("请求超过 1 MiB 限制。");
        byte[] header = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
        await pipe.WriteAsync(header, timeout.Token); await pipe.WriteAsync(data, timeout.Token); await pipe.FlushAsync(timeout.Token);
        await pipe.ReadExactlyAsync(header, timeout.Token);
        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > 1024 * 1024) throw new InvalidDataException("服务响应长度无效。");
        data = new byte[length]; await pipe.ReadExactlyAsync(data, timeout.Token);
        var response = JsonSerializer.Deserialize<ServiceResponse>(data, Options) ?? throw new InvalidDataException("服务响应为空。");
        if (response.RequestId != request.RequestId || response.Version is null || response.Version.Major != 1 || response.Version.Minor != 0) throw new InvalidDataException("服务响应 ID 或协议版本不匹配。");
        if (response.Success == (response.Error is not null)) throw new InvalidDataException("服务响应成功状态与错误信息不一致。");
        return response;
    }
    public static T Payload<T>(ServiceResponse response) where T : class => response.Payload is { } payload ? payload.Deserialize<T>(Options) ?? throw new InvalidDataException("服务响应缺少数据。") : throw new InvalidDataException("服务响应缺少数据。");
}
