using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Configuration;

namespace TradingSystem.Infrastructure.MarketData;

// A single existing blob coordinates the live price socket across overlapping website workers.
// Keep its identity during rolling updates; this service never reads or publishes quote archives.
internal sealed class LivePriceStreamLease(IConfiguration configuration, TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SafetyDeadline = Lifetime - TimeSpan.FromSeconds(6);
    internal static Uri ValidateContainerUri(string value)
    {
        var uri = new Uri(value, UriKind.Absolute);
        if (uri.Scheme != "https" || !uri.Host.EndsWith(".blob.core.windows.net", StringComparison.Ordinal) ||
            uri.Query.Length != 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath.Trim('/').Split('/').Length != 1 || uri.AbsolutePath.Trim('/').Length == 0)
            throw new InvalidOperationException("Replay storage requires an Azure container HTTPS URI without credentials.");
        return uri;
    }

    internal async Task RunDisplayStreamOwnerAsync(Func<CancellationToken, Task> display, CancellationToken token)
    {
        var address = configuration["LivePrices:LeaseContainerUri"] ?? configuration["ReplayStorage:ContainerUri"];
        if (string.IsNullOrWhiteSpace(address)) throw new InvalidOperationException("Live price lease storage is not configured.");
        var settings = new BlobClientOptions();
        settings.Retry.MaxRetries = 0; // Back off in our bounded ownership loop, not inside the SDK.
        settings.Retry.NetworkTimeout = TimeSpan.FromSeconds(5);
        var container = new BlobContainerClient(ValidateContainerUri(address),
            new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned), settings);
        var blob = container.GetBlobClient("upstox-index-display-owner.json");
        var lease = blob.GetBlobLeaseClient();
        long requested = 0;
        async Task Acquire(CancellationToken ct)
        {
            requested = clock.GetTimestamp();
            try { await lease.AcquireAsync(Lifetime, cancellationToken: ct); }
            catch (RequestFailedException error) when (error.Status == 404 && error.ErrorCode == "BlobNotFound")
            {
                try { await blob.UploadAsync(BinaryData.FromString("{}"), overwrite: false, ct); }
                catch (RequestFailedException conflict) when (conflict.Status is 409 or 412) { }
                requested = clock.GetTimestamp();
                await lease.AcquireAsync(Lifetime, cancellationToken: ct);
            }
        }
        if (!await AcquireDuringHandoffAsync(Acquire, clock, token)) return;
        await RunWhileOwnedAsync(display,
            async renewalToken => { await lease.RenewAsync(cancellationToken: renewalToken); },
            async releaseToken => { await lease.ReleaseAsync(cancellationToken: releaseToken); }, clock, token,
            requestedAt: requested);
    }

    // During a rolling restart the outgoing owner may still be shutting down.
    // Retry only a held lease, on the same client, for one expiry window.
    // Never break a lease or start either feed before Azure grants ownership.
    internal static async Task<bool> AcquireDuringHandoffAsync(Func<CancellationToken, Task> acquire,
        TimeProvider clock, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { await acquire(token); return true; }
            catch (RequestFailedException error) when (error.Status == 409 &&
                error.ErrorCode == "LeaseAlreadyPresent")
            {
                if (attempt >= 30) return false;
                // The previous worker normally releases during its shutdown.
                // Recheck promptly, then return to the usual bounded cadence.
                await Task.Delay(TimeSpan.FromMilliseconds(attempt switch
                {
                    0 => 200, 1 => 300, 2 => 500, 3 => 1000, _ => 2000
                }), clock, token);
            }
        }
    }

    internal static async Task RunWhileOwnedAsync(Func<CancellationToken, Task> capture,
        Func<CancellationToken, Task> renew, Func<CancellationToken, Task> release, TimeProvider clock, CancellationToken token,
        Action<string, Exception?, TimeSpan>? report = null, long? requestedAt = null)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Use the request start, not the acknowledgement: a delayed response is
        // not a fresh lease. Wall-clock corrections must not extend ownership.
        var confirmedAt = requestedAt ?? clock.GetTimestamp();
        TimeSpan Age() => clock.GetElapsedTime(confirmedAt);
        // Start the lease clock before any synchronous capture preparation.
        var renewal = RenewAsync();
        var work = Age() < SafetyDeadline && !owner.IsCancellationRequested ? CaptureAsync() : Task.CompletedTask;
        try
        {
            var completed = await Task.WhenAny(work, renewal);
            await completed;
        }
        finally
        {
            report?.Invoke("stopping", null, Age());
            await owner.CancelAsync();
            try
            {
                try { await work; } catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
                try { await renewal; } catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await release(cleanup.Token); }
                catch (Exception error) when (error is RequestFailedException or OperationCanceledException) { }
            }
        }

        async Task CaptureAsync() => await capture(owner.Token);

        async Task RenewAsync()
        {
            var delay = RenewEvery - Age();
            while (!owner.IsCancellationRequested)
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, owner.Token);
                var remaining = SafetyDeadline - Age();
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("Backup lease safety deadline exceeded.");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
                var budget = remaining < TimeSpan.FromSeconds(3) ? remaining : TimeSpan.FromSeconds(3);
                var requested = clock.GetTimestamp();
                try
                {
                    await renew(deadline.Token).WaitAsync(budget, clock, owner.Token);
                    if (Age() >= SafetyDeadline) throw new TimeoutException("Delayed lease renewal.");
                    confirmedAt = requested;
                    delay = RenewEvery - Age();
                }
                catch (Exception error) when (!owner.IsCancellationRequested && IsTransientLeaseFailure(error))
                {
                    var elapsed = Age();
                    report?.Invoke("renewal-retry", error, elapsed);
                    if (elapsed >= SafetyDeadline - TimeSpan.FromSeconds(1)) throw;
                    delay = TimeSpan.FromSeconds(1);
                }
                catch (Exception error) when (!owner.IsCancellationRequested)
                {
                    report?.Invoke("renewal-lost", error, Age());
                    throw;
                }
                finally { await deadline.CancelAsync(); }
            }
        }
    }

    private static bool IsTransientLeaseFailure(Exception error) => error is TimeoutException or HttpRequestException ||
        error is RequestFailedException { Status: 0 or 408 or 429 or >= 500 };

}
