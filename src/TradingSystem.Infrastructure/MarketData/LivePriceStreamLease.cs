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
        var container = new BlobContainerClient(ValidateContainerUri(address), new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned));
        var blob = container.GetBlobClient("upstox-index-display-owner.json");
        try { await blob.UploadAsync(BinaryData.FromString("{}"), overwrite: false, token); }
        catch (RequestFailedException error) when (error.Status is 409 or 412) { }
        var lease = blob.GetBlobLeaseClient();
        if (!await AcquireDuringHandoffAsync(
            async ct => { await lease.AcquireAsync(TimeSpan.FromSeconds(60), cancellationToken: ct); },
            clock, token)) return;
        await RunWhileOwnedAsync(display,
            async renewalToken => { await lease.RenewAsync(cancellationToken: renewalToken); },
            async releaseToken => { await lease.ReleaseAsync(cancellationToken: releaseToken); }, clock, token);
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
                await Task.Delay(TimeSpan.FromSeconds(2), clock, token);
            }
        }
    }

    internal static async Task RunWhileOwnedAsync(Func<CancellationToken, Task> capture,
        Func<CancellationToken, Task> renew, Func<CancellationToken, Task> release, TimeProvider clock, CancellationToken token,
        Action<string, Exception?, TimeSpan>? report = null)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token);
        var confirmedAt = clock.GetUtcNow();
        // Start the lease clock before any synchronous capture preparation.
        var renewal = RenewAsync();
        var work = CaptureAsync();
        try
        {
            var completed = await Task.WhenAny(work, renewal);
            await completed;
        }
        finally
        {
            report?.Invoke("stopping", null, clock.GetUtcNow() - confirmedAt);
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
            var delay = TimeSpan.FromSeconds(15);
            while (!owner.IsCancellationRequested)
            {
                await Task.Delay(delay, clock, owner.Token);
                var elapsed = clock.GetUtcNow() - confirmedAt;
                var remaining = TimeSpan.FromSeconds(45) - elapsed;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("Backup lease safety deadline exceeded.");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
                var budget = remaining < TimeSpan.FromSeconds(5) ? remaining : TimeSpan.FromSeconds(5);
                try
                {
                    await renew(deadline.Token).WaitAsync(budget, clock, owner.Token);
                    confirmedAt = clock.GetUtcNow();
                    if (delay != TimeSpan.FromSeconds(15)) report?.Invoke("recovered", null, TimeSpan.Zero);
                    delay = TimeSpan.FromSeconds(15);
                }
                catch (Exception error) when (!owner.IsCancellationRequested && IsTransientLeaseFailure(error))
                {
                    elapsed = clock.GetUtcNow() - confirmedAt;
                    report?.Invoke("renewal-retry", error, elapsed);
                    // Retry only while the previously acknowledged 60s lease is
                    // still ours. Stop 15s early; never continue on actual loss.
                    if (elapsed >= TimeSpan.FromSeconds(43)) throw;
                    delay = TimeSpan.FromSeconds(2);
                }
                catch (Exception error) when (!owner.IsCancellationRequested)
                {
                    report?.Invoke("renewal-lost", error, clock.GetUtcNow() - confirmedAt);
                    throw;
                }
                finally { await deadline.CancelAsync(); }
            }
        }
    }

    private static bool IsTransientLeaseFailure(Exception error) => error is TimeoutException or HttpRequestException ||
        error is RequestFailedException { Status: 0 or 408 or 429 or >= 500 };

}
