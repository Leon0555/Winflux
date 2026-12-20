using System.IO;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Desktop;

internal sealed class RoutingServiceException(string code, string message) : Exception(message)
{
    internal string Code => code;
}
internal sealed class RoutingClient(IBrokerTransport transport)
{
    public async Task<T> Send<T>(string operation, object payload) where T : class
    {
        var id = Guid.NewGuid();
        var options = DailyRoutingProtocol.CreateJsonOptions();
        var request = new ExperimentalRequest
        {
            Version = new(DailyRoutingProtocol.Major, DailyRoutingProtocol.Minor),
            RequestId = id,
            Operation = operation,
            Payload = JsonSerializer.SerializeToElement(payload, options)
        };
        if (DailyRoutingValidation.ValidateRequest(request).Count != 0)
            throw new InvalidDataException("请求配置无效，请检查字段。");
        byte[] outgoing = JsonSerializer.SerializeToUtf8Bytes(request, options);
        byte[] bytes;
        try
        {
            bytes = await transport.Exchange(outgoing);
        }
        finally
        {
            if (operation == DailyRoutingProtocol.ProtectLogin)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(outgoing);
        }
        var response = DailyRoutingProtocol.Parse<ExperimentalResponse>(bytes);
        if (DailyRoutingValidation.ValidateResponse(response, id).Count != 0)
            throw new InvalidDataException("服务响应版本或内容无效。");
        if (!response.Success)
            throw new RoutingServiceException(response.Error!.Code, $"服务拒绝：{response.Error.Message}（{response.Error.Code}）");
        var result = DailyRoutingProtocol.Parse<T>(Encoding.UTF8.GetBytes(response.Payload!.Value.GetRawText()));
        if (result is DailyTestUpstreamResult test && !DailyRoutingValidation.IsValidTestResult(test))
            throw new InvalidDataException("代理测试结果无效。");
        if (result is DailyConnectionsResult connections && !DailyRoutingValidation.IsValidConnectionsResult(connections))
            throw new InvalidDataException("连接回执无效。");
        if (result is DailyRoutingState state && DailyRoutingValidation.ValidateState(state).Count != 0)
            throw new InvalidDataException("服务状态无效。");
        if (result is ExperimentalSaveResult saved && !DailyRoutingValidation.IsValidSaveResult(saved))
            throw new InvalidDataException("保存修订无效。");
        if (result is ExperimentalAccepted accepted && !DailyRoutingValidation.IsValidAccepted(accepted))
            throw new InvalidDataException("运行标识无效。");
        if (result is DailyApplyAccepted applied && !DailyRoutingValidation.IsValidApplyAccepted(applied))
            throw new InvalidDataException("应用受理响应无效。");
        if (result is DailyProtectedLogin login && !DailyRoutingValidation.ValidEnvelope(login.Blob))
            throw new InvalidDataException("凭据保护失败。");
        return result;
    }
}
