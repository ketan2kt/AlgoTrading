using TradingSystem.Application.Execution;

namespace TradingSystem.Api;

public sealed partial class HistoricalGapReplayWorker
{
    private DateOnly? verificationQueued;
    private DateTimeOffset nextVerificationCheck;

    internal async Task QueueDailyVerificationAsync(CancellationToken token)
    {
        var now = clock.GetUtcNow();
        if (DailyReplayVerification.DueDate(now) is not { } date || verificationQueued == date || now < nextVerificationCheck) return;
        nextVerificationCheck = now.AddMinutes(1);
        await using var scope = scopes.CreateAsyncScope();
        var recorded = scope.ServiceProvider.GetService<IRecordedPaperSessionReader>();
        var builds = scope.ServiceProvider.GetService<IHistoricalPolicyBuildStore>();
        if (recorded is null || builds is null) return;
        var receipt = await recorded.ReceiptAsync(date, token);
        if (receipt?.ValidFor(date) != true) return;
        // An after-hours release must not silently rebind today's original
        // policy to new code or start an expensive retrospective investigation.
        var current = await builds.CaptureCurrentAsync(token);
        if (current.Id != receipt.BuildId) return;
        var job = await jobs.EnqueueAsync(date, null, token,
            DailyReplayVerification.RequestId(date, receipt.Fingerprint), "paper-verification", defaultBuildId: receipt.BuildId);
        if (job is not null)
        {
            verificationQueued = date;
            ComparisonProgress(logger, job.Id, "Automatic end-of-session all-index paper verification queued");
        }
    }
}
