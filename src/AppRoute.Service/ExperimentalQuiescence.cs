using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;

namespace AppRoute.Service;

// Service-owned receipt, intentionally independent of experimental GUI message versions/options.
internal sealed record QuiescenceRuntimeFile(string Path, string Sha256, long Length);
internal sealed record ExperimentalQuiescenceReceipt(
    string Schema, Guid RequestId, DateTimeOffset ObservationStartedUtc, DateTimeOffset IssuedUtc,
    string OwnerSid, string InstallRoot, string InstallMarkerSha256, string ManifestSha256,
    string BrokerState, string WorkerState, string DriverState, bool DeviceEndpointAbsent,
    bool WfpManagementObjectsAbsent, string PersistedState, bool ResultKnown,
    IReadOnlyList<QuiescenceRuntimeFile> RuntimeFiles, IReadOnlyList<string> RuntimeDirectories);
internal sealed record ExperimentalDisabledQuiescenceReceipt(string Schema, uint ExpectedStartType, ExperimentalQuiescenceReceipt Quiescence);
internal sealed record QuiescenceInstallation(
    string OwnerSid,
    string InstallRoot,
    string Image,
    string DriverImage,
    string WorkerMutex,
    string MarkerHash,
    string ManifestHash);
internal sealed record QuiescenceNativeEvidence(uint BrokerState, uint DriverState, bool ConfigurationsMatch,
    bool ProcessSnapshotComplete, bool OtherFixedImageProcessPresent, bool AmbiguousProcess,
    bool WorkerMutexAbsent, int EndpointQueryError, uint ProviderResult, uint SublayerResult, IReadOnlyList<uint> CalloutResults,
    int? BrokerOpenError = null, int? DriverOpenError = null);
internal sealed record QuiescenceRuntimeEvidence(string PersistedState, IReadOnlyList<QuiescenceRuntimeFile> Files, IReadOnlyList<string> Directories);
internal interface IQuiescenceProbe
{
    QuiescenceInstallation VerifyInstallationReadOnly();
    QuiescenceNativeEvidence ObserveNative(QuiescenceInstallation installation);
    QuiescenceRuntimeEvidence ObserveRuntimeReadOnly(QuiescenceInstallation installation);
}

internal static class ExperimentalQuiescence
{
    internal const string Mode = "--experimental-quiescence", Schema = "Winflux.Experimental.Quiescence.v1";
    internal const string DisabledMode = "--experimental-quiescence-disabled", DisabledSchema = "Winflux.Experimental.DisabledQuiescence.v1";
    internal const string RetiredMode = "--experimental-quiescence-retired", RetiredSchema = "Winflux.Experimental.RetiredQuiescence.v1";
    internal const string DailyMode = "--daily-quiescence", DailyDisabledMode = "--daily-quiescence-disabled", DailyRetiredMode = "--daily-quiescence-retired";
    private enum ObservationMode
    {
        Demand, Disabled, Retired
    }
    internal const uint ProviderNotFound = 0x80320005, SublayerNotFound = 0x80320007, CalloutNotFound = 0x80320001;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };
    internal static bool TryParseArguments(string[] args, out Guid request)
    {
        request = Guid.Empty;
        return args is [Mode, var value] && Guid.TryParseExact(value, "D", out request) && request != Guid.Empty;
    }
    internal static ExperimentalQuiescenceReceipt Observe(Guid request, IQuiescenceProbe probe, QuiescenceTrace? trace = null)
        => ObserveCore(request, probe, trace, false);
    internal static ExperimentalQuiescenceReceipt ObserveRetired(Guid request, IQuiescenceProbe probe, QuiescenceTrace? trace = null)
        => ObserveCore(request, probe, trace, true);
    private static ExperimentalQuiescenceReceipt ObserveCore(Guid request, IQuiescenceProbe probe, QuiescenceTrace? trace, bool retired)
    {
        if (request == Guid.Empty)
            throw new InvalidDataException("Observation request ID required.");
        var began = DateTimeOffset.UtcNow;
        var install = QuiescenceTrace.Call(trace, QuiescencePhase.Installation, probe.VerifyInstallationReadOnly);
        if (string.IsNullOrWhiteSpace(install.OwnerSid) || !Hash(install.MarkerHash) || !Hash(install.ManifestHash) ||
            !string.Equals(install.InstallRoot, BrokerInstallation.ExpectedRoot, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(install.Image, Path.Combine(install.InstallRoot, "AppRoute.Service.exe"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(install.DriverImage, Path.Combine(install.InstallRoot, "driver", "AppRoute.sys"), StringComparison.OrdinalIgnoreCase) ||
            install.WorkerMutex != @"Global\AppRoute.Experimental.Worker." + install.OwnerSid)
            throw new InvalidDataException("Unconfirmed protected installation.");
        var native = QuiescenceTrace.Call(trace, QuiescencePhase.Native, () => probe.ObserveNative(install));
        QuiescenceTrace.Call(trace, QuiescencePhase.NativeValidation, () =>
        {
            if (retired)
                ValidateRetiredNative(native);
            else
                ValidateNative(native);
        });
        var runtime = QuiescenceTrace.Call(trace, QuiescencePhase.Runtime, () => probe.ObserveRuntimeReadOnly(install));
        QuiescenceTrace.Call(trace, QuiescencePhase.RuntimeValidation, () => ValidateRuntime(runtime));
        var receipt = new ExperimentalQuiescenceReceipt(retired ? RetiredSchema : Schema, request, began, DateTimeOffset.UtcNow,
            install.OwnerSid, install.InstallRoot, install.MarkerHash.ToUpperInvariant(), install.ManifestHash.ToUpperInvariant(),
            retired ? "Absent" : "Stopped", "Absent", retired ? "Absent" : "Stopped", true, true, runtime.PersistedState, true, runtime.Files, runtime.Directories);
        if (receipt.IssuedUtc < began)
            throw new InvalidDataException("Observation clock moved backwards.");
        QuiescenceTrace.Call(trace, QuiescencePhase.ReceiptSerialization, () =>
        {
            if (JsonSerializer.SerializeToUtf8Bytes(receipt, Json).Length > 65536)
                throw new InvalidDataException("Receipt exceeded bound.");
        });
        return receipt;
    }
    internal static void ValidateNative(QuiescenceNativeEvidence value)
    {
        if (!value.ConfigurationsMatch || value.BrokerState != 1 || value.DriverState != 1 || value.BrokerOpenError is not null || value.DriverOpenError is not null)
            throw new InvalidDataException("Stopped SCM configuration/state evidence incomplete.");
        ValidateResiduals(value);
    }
    internal static void ValidateRetiredNative(QuiescenceNativeEvidence value)
    {
        // Zero is an internal unused-state sentinel, not an inferred SCM state.
        if (value.BrokerOpenError != 1060 || value.DriverOpenError != 1060 || value.BrokerState != 0 || value.DriverState != 0 || value.ConfigurationsMatch)
            throw new InvalidDataException("Exact fixed-service absence evidence required.");
        ValidateResiduals(value);
    }
    internal static void ValidateResiduals(QuiescenceNativeEvidence value)
    {
        if (!value.ProcessSnapshotComplete || value.OtherFixedImageProcessPresent || value.AmbiguousProcess ||
            !value.WorkerMutexAbsent || value.EndpointQueryError != 2 || value.ProviderResult != ProviderNotFound || value.SublayerResult != SublayerNotFound ||
            value.CalloutResults is null || value.CalloutResults.Count != 4 || value.CalloutResults.Any(result => result != CalloutNotFound))
            throw new InvalidDataException("Stopped/absence evidence is incomplete or not the specific not-found result.");
    }
    internal static void ValidateRuntime(QuiescenceRuntimeEvidence value)
    {
        if (value.PersistedState is not ("Idle" or "Stopped") || value.Files is not { Count: 1 } || value.Directories is not { Count: 1 } ||
            value.Directories[0] != "runtime" || value.Files[0] is not { Path: "runtime/experiment.db", Length: > 0 and <= 67108864 } file || !Hash(file.Sha256))
            throw new InvalidDataException("Only a verified existing closed experiment.db is accepted; no no-store Idle is synthesized.");
    }
    private static bool Hash(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    internal static ExperimentalQuiescenceReceipt ParseReceipt(byte[] bytes)
        => ParseReceiptCore(bytes, false);
    internal static ExperimentalQuiescenceReceipt ParseRetiredReceipt(byte[] bytes)
        => ParseReceiptCore(bytes, true);
    private static ExperimentalQuiescenceReceipt ParseReceiptCore(byte[] bytes, bool retired)
    {
        if (bytes.Length is 0 or > 65536)
            throw new JsonException("Receipt bound exceeded.");
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        WireProtocol.RejectDuplicates(doc.RootElement);
        var receipt = doc.RootElement.Deserialize<ExperimentalQuiescenceReceipt>(Json) ?? throw new JsonException();
        if (receipt.Schema != (retired ? RetiredSchema : Schema) || receipt.RequestId == Guid.Empty || receipt.ObservationStartedUtc == default || receipt.IssuedUtc < receipt.ObservationStartedUtc ||
            receipt.BrokerState != (retired ? "Absent" : "Stopped") || receipt.WorkerState != "Absent" || receipt.DriverState != (retired ? "Absent" : "Stopped") || !receipt.DeviceEndpointAbsent || !receipt.WfpManagementObjectsAbsent || !receipt.ResultKnown ||
            !Hash(receipt.ManifestSha256) || !Hash(receipt.InstallMarkerSha256) || string.IsNullOrWhiteSpace(receipt.OwnerSid) || !string.Equals(receipt.InstallRoot, BrokerInstallation.ExpectedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid quiescence receipt.");
        ValidateRuntime(new(receipt.PersistedState, receipt.RuntimeFiles, receipt.RuntimeDirectories));
        return receipt;
    }

    internal static ExperimentalDisabledQuiescenceReceipt ParseDisabledReceipt(byte[] bytes)
    {
        if (bytes.Length is 0 or > 65536)
            throw new JsonException("Receipt bound exceeded.");
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        WireProtocol.RejectDuplicates(doc.RootElement);
        var receipt = doc.RootElement.Deserialize<ExperimentalDisabledQuiescenceReceipt>(Json) ?? throw new JsonException();
        if (receipt.Schema != DisabledSchema || receipt.ExpectedStartType != 4 || receipt.Quiescence is null)
            throw new InvalidDataException("Invalid disabled quiescence wrapper.");
        ParseReceipt(System.Text.Encoding.UTF8.GetBytes(doc.RootElement.GetProperty("Quiescence").GetRawText()));
        return receipt;
    }
    internal static ExperimentalQuiescenceReceipt ParseDailyReceipt(byte[] bytes, bool disabled = false, bool retired = false)
    {
        if (bytes.Length is 0 or > 65536 || disabled && retired)
            throw new JsonException();
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        WireProtocol.RejectDuplicates(doc.RootElement);
        ExperimentalQuiescenceReceipt receipt;
        if (disabled)
        {
            var wrapper = doc.RootElement.Deserialize<ExperimentalDisabledQuiescenceReceipt>(Json) ?? throw new JsonException();
            if (wrapper.Schema != "Winflux.Daily.DisabledQuiescence.v1" || wrapper.ExpectedStartType != 4 || wrapper.Quiescence is null)
                throw new InvalidDataException();
            receipt = wrapper.Quiescence;
        }
        else
            receipt = doc.RootElement.Deserialize<ExperimentalQuiescenceReceipt>(Json) ?? throw new JsonException();
        if (receipt.Schema != (retired ? "Winflux.Daily.RetiredQuiescence.v1" : "Winflux.Daily.Quiescence.v1"))
            throw new InvalidDataException();
        ParseReceiptCore(JsonSerializer.SerializeToUtf8Bytes(receipt with
        {
            Schema = retired ? RetiredSchema : Schema
        }, Json), retired);
        return receipt;
    }

    internal static Task<int> RunAsync(string[] args) => RunAsync(args, null, Console.Out, Console.Error);
    internal static Task<int> RunAsync(string[] args, IQuiescenceProbe? probe, TextWriter output, TextWriter error,
        TimeSpan? observerDeadline = null, QuiescenceRunTestHooks? testHooks = null)
        => RunCoreAsync(args, ObservationMode.Demand, probe, output, error, observerDeadline, testHooks);
    internal static Task<int> RunDisabledAsync(string[] args) => RunDisabledAsync(args, null, Console.Out, Console.Error);
    internal static Task<int> RunDisabledAsync(string[] args, IQuiescenceProbe? probe, TextWriter output, TextWriter error,
        TimeSpan? observerDeadline = null, QuiescenceRunTestHooks? testHooks = null)
        => RunCoreAsync(args, ObservationMode.Disabled, probe, output, error, observerDeadline, testHooks);
    internal static Task<int> RunRetiredAsync(string[] args) => RunRetiredAsync(args, null, Console.Out, Console.Error);
    internal static Task<int> RunRetiredAsync(string[] args, IQuiescenceProbe? probe, TextWriter output, TextWriter error,
        TimeSpan? observerDeadline = null, QuiescenceRunTestHooks? testHooks = null)
        => RunCoreAsync(args, ObservationMode.Retired, probe, output, error, observerDeadline, testHooks);
    internal static Task<int> RunDailyAsync(string[] args, IQuiescenceProbe? probe = null, TextWriter? output = null, TextWriter? error = null)
        => RunCoreAsync(
            args,
            args.FirstOrDefault() == DailyRetiredMode ? ObservationMode.Retired : args.FirstOrDefault() == DailyDisabledMode ? ObservationMode.Disabled : ObservationMode.Demand,
            probe,
            output ?? Console.Out,
            error ?? Console.Error,
            null,
            null,
            true);
    private static async Task<int> RunCoreAsync(string[] args, ObservationMode observationMode, IQuiescenceProbe? probe, TextWriter output, TextWriter error,
        TimeSpan? observerDeadline, QuiescenceRunTestHooks? testHooks, bool daily = false)
    {
        bool disabled = observationMode == ObservationMode.Disabled, retired = observationMode == ObservationMode.Retired;
        string mode = daily ? (retired ? DailyRetiredMode : disabled ? DailyDisabledMode : DailyMode) : retired ? RetiredMode : disabled ? DisabledMode : Mode;
        if (!(args is [var suppliedMode, var value] && suppliedMode == mode && Guid.TryParseExact(value, "D", out var request) && request != Guid.Empty))
        {
            error.WriteLine($"Winflux usage: {mode} <nonempty GUID in D format>");
            return 2;
        }
        TimeSpan limit = observerDeadline ?? TimeSpan.FromSeconds(20);
        var elapsed = Stopwatch.StartNew();
        var trace = new QuiescenceTrace(request, testHooks?.Clock);
        testHooks?.TraceCreated?.Invoke(trace);
        probe ??= new WindowsQuiescenceProbe(trace, disabled ? 4u : 3u, retired, daily);
        trace.Queued();
        ExperimentalQuiescenceReceipt Work() => trace.Run(QuiescencePhase.Worker, () => ObserveCore(request, probe, trace, retired));
        Task<ExperimentalQuiescenceReceipt> observation = testHooks is null ? Task.Run(Work) : testHooks.Queue(Work);
        Task deadline = testHooks is null ? Task.Delay(limit) : testHooks.Delay(limit);
        if (await Task.WhenAny(observation, deadline) != observation || (testHooks?.Elapsed() ?? elapsed.Elapsed) > limit)
        {
            trace.WriteSnapshot(error, QuiescenceSnapshotPoint.Timeout);
            try
            {
                await observation;
            }
            catch (Exception) { }
            trace.WriteSnapshot(error, QuiescenceSnapshotPoint.OriginalReturned);
            return 1; // Never turn a late completion into a success receipt.
        }
        try
        {
            var receipt = await observation;
            if (daily)
                receipt = receipt with
                {
                    Schema = retired ? "Winflux.Daily.RetiredQuiescence.v1" : "Winflux.Daily.Quiescence.v1"
                };
            QuiescenceTrace.Call(trace, QuiescencePhase.ReceiptOutput, () =>
            {
                string json = disabled ? JsonSerializer.Serialize(
                    new ExperimentalDisabledQuiescenceReceipt(daily ? "Winflux.Daily.DisabledQuiescence.v1" : DisabledSchema, 4, receipt),
                    Json) : JsonSerializer.Serialize(receipt, Json);
                if (System.Text.Encoding.UTF8.GetByteCount(json) > 65536)
                    throw new InvalidDataException("Receipt exceeded bound.");
                output.WriteLine(json);
            });
            return 0;
        }
        catch (Exception)
        {
            try
            {
                error.WriteLine("Winflux quiescence is unknown/not stopped; no successful receipt emitted.");
            }
            catch (Exception) { }
            return 1;
        }
    }
}
