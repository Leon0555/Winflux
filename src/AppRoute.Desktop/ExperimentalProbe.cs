using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using AppRoute.Contracts;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Desktop;
internal sealed record ProbeIdentity(string Sid, bool IsElevated);
internal static class ExperimentalProbe
{
    const string Schema = "Winflux.Experimental.ClientProbe.v1";
    internal static ExperimentalClient CreateRealClient() => new(new ExperimentalPipeTransport(new WindowsBrokerInspector()));
    internal static ProbeIdentity CurrentIdentity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("missing SID");
        if (!GetTokenInformation(identity.AccessToken, 20, out int elevation, sizeof(int), out int returned) || returned != sizeof(int) || elevation is not (0 or 1)) throw new InvalidOperationException("token elevation unavailable");
        return new ProbeIdentity(sid, elevation != 0);
    }
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, out int info, int length, out int returned);
    internal static async Task<int> Run(string[] args, Stream input, Stream output, Func<ProbeIdentity> identityProvider, Func<ExperimentalClient> clientFactory)
    {
        string? operation = null, sid = null; bool? elevated = null; object? result = null; string? failure = null;
        try
        {
            if (args.Length < 2 || args[0] != "--experimental-client-probe" || (args[1] != "get_state" && args[1] != "save")) throw new ProbeException("invalid_arguments");
            operation = args[1]; long revision = 0;
            if (operation == "get_state" ? args.Length != 2 : args.Length != 3 || !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out revision) || revision < 0 || revision == long.MaxValue) throw new ProbeException("invalid_arguments");
            ProbeIdentity identity;
            try { identity = identityProvider(); } catch { throw new ProbeException("identity_unavailable"); }
            sid = identity.Sid; elevated = identity.IsElevated;
            if (string.IsNullOrWhiteSpace(sid)) throw new ProbeException("identity_unavailable");
            if (sid == "S-1-5-18" || elevated == true) throw new ProbeException("identity_forbidden");
            ExperimentalConfiguration? configuration = null;
            if (operation == "save")
            {
                byte[] bytes = await ReadBounded(input);
                try { configuration = ExperimentalProtocol.Parse<ExperimentalConfiguration>(bytes); } catch (Exception ex) when (ex is JsonException or ArgumentException) { throw new ProbeException("invalid_input"); }
                if (ExperimentalValidation.ValidateConfiguration(configuration).Count != 0) throw new ProbeException("invalid_input");
            }
            var client = clientFactory();
            if (operation == "get_state") result = await client.Send<ExperimentalState>(ExperimentalProtocol.GetState, new ExperimentalGetStatePayload());
            else { var saved = await client.Send<ExperimentalSaveResult>(ExperimentalProtocol.Save, new ExperimentalSavePayload { ExpectedSavedRevision = revision, Configuration = configuration! }); if (saved.SavedRevision != revision + 1) throw new InvalidDataException("revision mismatch"); result = saved; }
        }
        catch (ProbeException ex) { failure = ex.Kind; }
        catch (Exception) { failure = "request_failed_or_outcome_unknown"; }
        var response = new { schema = Schema, operation, sid, isElevated = elevated, success = failure is null, result, failureType = failure };
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(response, ExperimentalProtocol.CreateJsonOptions());
        if (json.Length > ExperimentalProtocol.MaximumFrameBytes - 1) { failure = "output_too_large"; json = JsonSerializer.SerializeToUtf8Bytes(new { schema = Schema, operation, sid, isElevated = elevated, success = false, result = (object?)null, failureType = failure }); }
        await output.WriteAsync(json); await output.WriteAsync("\n"u8.ToArray()); await output.FlushAsync();
        return failure is null ? 0 : 1;
    }
    static async Task<byte[]> ReadBounded(Stream input)
    {
        using var buffer = new MemoryStream(); var chunk = new byte[8192];
        while (true) { int count = await input.ReadAsync(chunk); if (count == 0) break; if (buffer.Length + count > ExperimentalProtocol.MaximumFrameBytes) throw new ProbeException("invalid_input"); buffer.Write(chunk, 0, count); }
        return buffer.ToArray();
    }
    sealed class ProbeException(string kind) : Exception { public string Kind => kind; }
}
