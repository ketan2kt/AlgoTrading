using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.Execution;

internal sealed record ShadowEntry(Guid SourceId, string Market, string Strategy, string Symbol, int Quantity,
    decimal PaperPrice, DateTimeOffset Decision, DateTimeOffset PaperAt)
{
    internal GrowwQuoteRequest Contract => new(Market == "NIFTY" ? "NSE" : "BSE", "FNO", Symbol);
}

internal sealed class ShadowEntryQueue(ILogger<ShadowEntryQueue> logger)
{
    private readonly Channel<ShadowEntry> channel = Channel.CreateBounded<ShadowEntry>(
        new BoundedChannelOptions(64) { SingleReader = true, AllowSynchronousContinuations = false });
    internal ChannelReader<ShadowEntry> Reader => channel.Reader;

    internal void Enqueue(ShadowEntry entry)
    {
        if (entry.Market is not ("NIFTY" or "SENSEX") || entry.Quantity <= 0 || entry.PaperPrice <= 0) return;
        if (!channel.Writer.TryWrite(entry)) Dropped(logger, entry.Market, entry.SourceId, null);
    }

    private static readonly Action<ILogger, string, Guid, Exception?> Dropped =
        LoggerMessage.Define<string, Guid>(LogLevel.Warning, new EventId(6912, "ShadowQueueFull"),
            "Shadow measurement unavailable: queue full for {Market} entry {SourceId}");
}
