namespace TradingSystem.Application.Broker;

/// <summary>One execution account. Market-data providers and paper execution are deliberately separate.</summary>
public interface ILiveExecutionBrokerGateway : IBrokerGateway, ILiveBrokerProtectionGateway, ILiveAccountEvidenceGateway
{
    string Broker { get; }
    string Account { get; }
    decimal ProtectionLimit(decimal stopLoss);
    // After idempotency lookups and rate limiting, run the specified guard
    // immediately before sending. Only fresh buys use entry admission; exits
    // use this boundary to journal the sale and coordinate the existing stop.
    Task<BrokerOrderSnapshot> SubmitEntryAsync(BrokerOrderRequest request,
        Func<CancellationToken, Task> beforeSend, CancellationToken cancellationToken);
    new Task CancelProtectionAsync(string brokerProtectionId, CancellationToken cancellationToken);
    new Task<BrokerProtectionSnapshot> ModifyProtectionAsync(string brokerProtectionId, int quantity,
        decimal stopLoss, CancellationToken cancellationToken);
    Task<BrokerProtectionSnapshot> ConfirmProtectionAsync(string id, int quantity, decimal stopLoss,
        CancellationToken cancellationToken);
}
