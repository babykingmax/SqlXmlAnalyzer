namespace SqlXmlAnalyzer.Application.Experiments;

// Own the post-read boundary so disposal/reset failures cannot discard collected evidence.
internal static class ExperimentSampleCompletion
{
    internal static async Task<ExperimentSample> CompleteAsync(Func<ExperimentSample> capture,
        Func<Task> disposeReader, Action releaseReader, Func<Task<bool>> confirmIdle,
        Func<CancellationToken, Task> resetStatistics, CancellationToken token)
    {
        Exception? disposalError = null;
        try { await disposeReader().ConfigureAwait(false); }
        catch (Exception ex) { disposalError = ex; }
        finally { releaseReader(); }

        var sample = capture();
        ExperimentSample Failed(Exception ex) => sample with
        {
            Status = ExperimentErrors.Status(ex, token.IsCancellationRequested),
            ErrorCode = ExperimentErrors.Record(ex, token.IsCancellationRequested)
        };
        if (disposalError != null) sample = Failed(disposalError);
        bool cleaned;
        try { cleaned = await confirmIdle().ConfigureAwait(false); }
        catch (Exception ex) { ExperimentErrors.Record(ex); cleaned = false; }
        if (cleaned && sample.Status == ExperimentSampleStatus.Completed)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await resetStatistics(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                sample = Failed(ex);
                // A reset command could itself have reached the server. Reconfirm its end.
                try { cleaned = await confirmIdle().ConfigureAwait(false); }
                catch (Exception checkError) { ExperimentErrors.Record(checkError); cleaned = false; }
            }
        }
        if (!cleaned)
            sample = sample with { Status = ExperimentSampleStatus.CleanupUncertain, ErrorCode = "EXPERIMENT_CLEANUP_UNCERTAIN" };
        return sample with { CleanupConfirmed = cleaned, FinishedUtc = DateTimeOffset.UtcNow };
    }
}
