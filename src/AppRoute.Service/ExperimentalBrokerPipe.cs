using System.Security.Principal;
using AppRoute.Contracts;

namespace AppRoute.Service;

internal sealed class ExperimentalBrokerPipe(ExperimentalBroker broker, string owner)
{
    internal string PipeName => ExperimentalProtocol.PipePrefix + owner;
    internal async Task RunAsync(CancellationToken stop, Action? listening = null)
    {
        while (!stop.IsCancellationRequested)
        {
            using var pipe = LocalPipeHost.CreateRestrictedPipe(PipeName, owner);
            listening?.Invoke();
            listening = null;
            await pipe.WaitForConnectionAsync(stop);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                byte[] frame = await WireProtocol.ReadFrameAsync(pipe, deadline.Token);
                string? sid = null;
                pipe.RunAsClient(() =>
                {
                    using var identity = WindowsIdentity.GetCurrent(true);
                    sid = identity?.User?.Value;
                });
                var response = broker.Handle(frame, sid ?? "");
                await BrokerPrivateFrames.WriteAsync(pipe, response).WaitAsync(deadline.Token);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException) { }
        }
    }
}
