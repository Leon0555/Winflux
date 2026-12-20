namespace AppRoute.Service;

internal static class WorkerObservationPump
{
    // Injection seam covers callback/DB/pipe failures without ever launching a native worker.
    // waitOriginalExit MUST retain the original process and resolve only on proven actual exit.
    internal static async Task<bool> RunAsync(Guid run, Func<Task<BrokerWorkerObservation>> read,
        Action<BrokerWorkerObservation> publish, Action closeInput, Func<Task<int>> waitOriginalExit, Action first, bool trusted, bool daily = false, DailyStopTrace? diagnostic = null)
    {
        bool normal = false, publicationFailed = false;
        void Unknown()
        {
            publicationFailed = true;
            var diagnostic = !trusted ? new WorkerStartupFailure("Winflux.WorkerStartupFailure.v1", nameof(WorkerStartupPhase.ProcessIdentity), "Data", 0, null, null) : null;
            try
            {
                publish(new("unknown", run, null, false, false, false, true, diagnostic));
            }
            catch (Exception) { }
            first();
        }
        try
        {
            if (!trusted)
                throw new InvalidDataException();
            for (int count = 0; ; count++)
            {
                if (!daily && count == 8)
                    throw new InvalidDataException();
                BrokerWorkerObservation message;
                try
                {
                    message = await read();
                }
                catch (Exception error)
                {
                    diagnostic?.Record(DailyStopPhase.WorkerFrameRead, DailyStopResult.Fail, error: error);
                    throw;
                }
                if (message.Kind == "terminal")
                    diagnostic?.Record(DailyStopPhase.WorkerTerminal, DailyStopResult.Observed, worker: message);
                if (message.Kind == "unknown")
                    diagnostic?.Record(DailyStopPhase.WorkerUnknown, DailyStopResult.Observed, worker: message);
                DailyStopTrace.Call(diagnostic, DailyStopPhase.WorkerFrameValidation, () => ManagedBrokerWorker.ValidateObservation(message, run));
                publish(message);
                first();
                if (message.Kind == "terminal")
                {
                    normal = true;
                    break;
                }
                if (message.Kind == "unknown")
                    break;
            }
        }
        catch (Exception error)
        {
            diagnostic?.Record(DailyStopPhase.WorkerPumpResult, DailyStopResult.Fail, error: error);
            Unknown();
        }
        finally
        {
            try
            {
                DailyStopTrace.Call(diagnostic, DailyStopPhase.WorkerInputClose, closeInput);
            }
            catch (Exception)
            {
                Unknown();
            }
        }
        // Even a throwing publisher or Close cannot skip this original process wait.
        int exit = await waitOriginalExit();
        diagnostic?.Record(DailyStopPhase.WorkerPumpExit, DailyStopResult.Observed, exit);
        diagnostic?.Record(DailyStopPhase.WorkerPumpResult, normal && !publicationFailed && exit == 0 ? DailyStopResult.Yes : DailyStopResult.No);
        return normal && !publicationFailed && exit == 0;
    }
}
