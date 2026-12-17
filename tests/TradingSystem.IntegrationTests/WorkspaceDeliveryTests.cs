using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using TradingSystem.Api.Hubs;
using TradingSystem.Application.MarketData;

namespace TradingSystem.IntegrationTests;

public sealed class WorkspaceDeliveryTests
{
    [Theory]
    [InlineData("nifty", "sensex")]
    [InlineData("sensex", "nifty")]
    public async Task SlowClientCannotBlockAnotherAndReceivesOnlyLatestPerMarketAndKind(string market, string other)
    {
        var publisher = new SignalRLiveMarketDataPublisher(NullLogger<SignalRLiveMarketDataPublisher>.Instance);
        var slow = new Client();
        var fast = new Client();
        fast.Release.SetResult();
        using var disconnected = new CancellationTokenSource();
        publisher.Connect("slow", slow, disconnected.Cancel, disconnected.Token);
        publisher.Connect("fast", fast, disconnected.Cancel, disconnected.Token);
        publisher.Subscribe("slow", market);
        publisher.Subscribe("slow", other);
        publisher.Subscribe("fast", other);
        var at = DateTimeOffset.UtcNow;
        try
        {
            await publisher.PublishIndexQuoteAsync(new(market, 1, "Groww", at, at), default);
            await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 1; i <= 1000; i++)
            {
                await publisher.PublishIndexQuoteAsync(new(market, i, "Groww", at, at), default);
                await publisher.PublishValuationAsync(new(market, at, at.AddMilliseconds(i), []), default);
            }
            var position = new WorkspaceValuationSnapshot(other, at, at, []);
            await publisher.PublishValuationAsync(position, default);
            Assert.Same(position, await fast.NextAsync("marketValuationUpdated"));
            Assert.False(disconnected.IsCancellationRequested);
            slow.Release.SetResult();
            Assert.Equal(1, ((WorkspaceIndexQuote)await slow.NextAsync("marketIndexQuoteUpdated")).Price);
            Assert.Equal(1000, ((WorkspaceIndexQuote)await slow.NextAsync("marketIndexQuoteUpdated")).Price);
            Assert.Equal(at.AddSeconds(1), ((WorkspaceValuationSnapshot)await slow.NextAsync("marketValuationUpdated")).ObservedAtUtc);
            Assert.Same(position, await slow.NextAsync("marketValuationUpdated"));
        }
        finally
        {
            await disconnected.CancelAsync();
            await publisher.DisconnectAsync("slow");
            await publisher.DisconnectAsync("fast");
        }
    }

    [Fact]
    public async Task StalledSocketIsAbortedAndReconnectDoesNotReplayOldPrices()
    {
        var publisher = new SignalRLiveMarketDataPublisher(NullLogger<SignalRLiveMarketDataPublisher>.Instance);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var at = DateTimeOffset.UtcNow;
        publisher.Connect("stalled", new Client(), aborted.SetResult, default);
        publisher.Subscribe("stalled", "nifty");
        await publisher.PublishValuationAsync(new("nifty", at, at, []), default);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(6));
        await publisher.DisconnectAsync("stalled");
        var replacement = new Client();
        replacement.Release.SetResult();
        publisher.Connect("new", replacement, aborted.SetResult, default);
        publisher.Subscribe("new", "nifty");
        var fresh = new WorkspaceValuationSnapshot("nifty", at.AddSeconds(5), at.AddSeconds(5), []);
        await publisher.PublishValuationAsync(fresh, default);
        Assert.Same(fresh, await replacement.NextAsync("marketValuationUpdated"));
        await publisher.DisconnectAsync("new");
    }

    private sealed class Client : IClientProxy
    {
        private readonly Channel<(string Method, object?[] Args)> received = Channel.CreateUnbounded<(string, object?[])>();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            await received.Writer.WriteAsync((method, args), cancellationToken);
        }

        public async Task<object> NextAsync(string method)
        {
            var result = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(method, result.Method);
            return Assert.Single(result.Args)!;
        }
    }
}
