using System.IO;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Desktop;

// Authentication must succeed before a pipe is opened or any request is sent.
internal interface IExperimentalTransport { Task<byte[]> Exchange(byte[] request); }
internal sealed class UnavailableExperimentalTransport : IExperimentalTransport
{
    public Task<byte[]> Exchange(byte[] request) => throw new InvalidOperationException("实验服务不可用：尚无可核验的受保护安装身份配置，未连接管道。");
}
internal sealed class ExperimentalClient(IExperimentalTransport transport)
{
    internal Type TransportType => transport.GetType();
    public async Task<T> Send<T>(string operation, object payload) where T : class
    {
        var id = Guid.NewGuid();
        var request = new ExperimentalRequest { Version = new(ExperimentalProtocol.Major, ExperimentalProtocol.Minor), RequestId = id, Operation = operation, Payload = JsonSerializer.SerializeToElement(payload, ExperimentalProtocol.CreateJsonOptions()) };
        var requestErrors = ExperimentalValidation.Validate(request);
        if (requestErrors.Count != 0) throw new InvalidOperationException("请求无效：" + string.Join(", ", requestErrors.Select(x => x.Field)));
        byte[] responseBytes = await transport.Exchange(JsonSerializer.SerializeToUtf8Bytes(request, ExperimentalProtocol.CreateJsonOptions()));
        var response = ExperimentalProtocol.Parse<ExperimentalResponse>(responseBytes);
        if (ExperimentalValidation.ValidateResponse(response, id).Count != 0) throw new InvalidDataException("实验服务响应信封无效。");
        if (!response.Success) throw new InvalidOperationException($"实验服务拒绝请求：{response.Error!.Message}（{response.Error.Code}）");
        var result = ExperimentalProtocol.Parse<T>(Encoding.UTF8.GetBytes(response.Payload!.Value.GetRawText()));
        if (result is ExperimentalState state && ExperimentalValidation.ValidateState(state).Count != 0) throw new InvalidDataException("实验服务状态无效。");
        if (result is ExperimentalSaveResult saved && saved.SavedRevision <= 0) throw new InvalidDataException("保存修订无效。");
        if (result is ExperimentalAccepted accepted && accepted.RunId == Guid.Empty) throw new InvalidDataException("运行标识无效。");
        return result;
    }
}

