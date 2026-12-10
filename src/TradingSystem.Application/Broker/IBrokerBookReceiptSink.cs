namespace TradingSystem.Application.Broker;

// Called only on new provider responses, never on a cache hit or display-only tick.
public interface IBrokerBookReceiptSink
{
    void ObserveBrokerBook(GrowwQuoteRequest contract, GrowwQuote book, DateTimeOffset receivedAt);
}
