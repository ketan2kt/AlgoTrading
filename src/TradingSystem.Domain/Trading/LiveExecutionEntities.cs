using TradingSystem.Domain.Common;

namespace TradingSystem.Domain.Trading;

public sealed class LiveExecutionIntent : MutableEntity
{
    public LiveExecutionIntent(Guid id, string sourceType, Guid sourceId, string market,
        Guid instrumentId, Direction direction, int quantity, decimal requestedEntry,
        decimal stopLoss, decimal target, string clientReference, DateTimeOffset createdAtUtc,
        string executionBroker = "Groww", string executionAccount = "primary", bool isSwing = false)
        : base(id, createdAtUtc)
    {
        if (string.IsNullOrWhiteSpace(sourceType) || sourceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(market) || instrumentId == Guid.Empty || quantity <= 0 ||
            requestedEntry <= 0 || stopLoss <= 0 || target <= 0 ||
            string.IsNullOrWhiteSpace(clientReference) || executionBroker is not ("Groww" or "Upstox") ||
            string.IsNullOrWhiteSpace(executionAccount) || executionAccount.Length > 100)
            throw new ArgumentException("Live execution intent values are invalid.");
        SourceType = sourceType;
        SourceId = sourceId;
        Market = market;
        InstrumentId = instrumentId;
        Direction = direction;
        Quantity = quantity;
        RequestedEntry = requestedEntry;
        StopLoss = stopLoss;
        Target = target;
        ClientReference = clientReference;
        ExecutionBroker = executionBroker;
        ExecutionAccount = executionAccount;
        IsSwing = isSwing;
    }

    public string SourceType { get; private init; }
    public bool IsSwing { get; private init; }
    public string? RenewedProtectionReference { get; private set; }
    public string? SwingExitReference { get; private set; }

    public void BeginSwingExit()
    {
        if (!IsSwing || FilledQuantity <= 0 || Status is not ("Protected" or "FinalExitPending"))
            throw new InvalidOperationException("Only confirmed swing exposure can enter gap recovery.");
        Status = "SwingExitReady";
    }
    public void ReserveSwingExit(string reference)
    {
        if (!IsSwing || Status != "SwingExitReady" || reference.Length != 18 ||
            !reference.StartsWith("SX", StringComparison.Ordinal) || reference.Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new InvalidOperationException("Invalid swing exit reservation.");
        SwingExitReference = reference;
        Status = "SwingExitSubmitting";
    }
    public void SettleSwingExit(int filled, DateTimeOffset at)
    {
        if (!IsSwing || Status != "SwingExitSubmitting" || filled < 0 || filled > FilledQuantity)
            throw new InvalidOperationException("Invalid confirmed swing exit fill.");
        FilledQuantity -= filled;
        Status = FilledQuantity == 0 ? "Closed" : "SwingExitReady";
        LastError = FilledQuantity == 0 ? null : "Swing exit partially filled or unfilled; confirmed remainder will be retried.";
        MarkUpdated(at);
    }

    public void ReserveSwingProtection(string reference)
    {
        if (!IsSwing || Status != "Protected" || FilledQuantity <= 0 || reference.Length != 18 ||
            !reference.StartsWith("LP", StringComparison.Ordinal) || reference.Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new InvalidOperationException("Invalid swing protection renewal.");
        RenewedProtectionReference = reference;
        BeginProtection();
    }
    public string ExecutionBroker { get; private init; } = "Groww";
    public string ExecutionAccount { get; private init; } = "primary";
    public Guid SourceId { get; private init; }
    public string Market { get; private init; }
    public Guid InstrumentId { get; private init; }
    public Direction Direction { get; private init; }
    public int Quantity { get; private init; }
    public decimal RequestedEntry { get; private init; }
    public decimal StopLoss { get; private set; }
    public decimal Target { get; private init; }
    public string ClientReference { get; private init; }
    public string Status { get; private set; } = "Pending";
    public string? BrokerOrderId { get; private set; }
    public string? ProtectionId { get; private set; }
    public int FilledQuantity { get; private set; }
    public int MirroredAddOnQuantity { get; private set; }
    public int MirroredPartialExitQuantity { get; private set; }
    public int ExternalExitQuantity { get; private set; }
    public string? ExternalExitEvidenceJson { get; private set; }
    public bool ExternalReconciliationPending { get; private set; }
    public decimal? AverageFillPrice { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? SubmittedAtUtc { get; private set; }
    public DateTimeOffset? ProtectedAtUtc { get; private set; }

    public void BeginEntrySubmission()
    {
        if (Status != "Pending")
            throw new InvalidOperationException("Only a pending live intent can begin broker submission.");
        Status = "EntrySubmitting";
    }

    public void BeginExternalReconciliation()
    {
        ExternalReconciliationPending = true;
        LastError = "Broker-side intervention is being reconciled; automated actions are held.";
    }

    public void CompleteExternalReconciliation(int totalExternalQuantity, int remaining,
        string evidenceJson, DateTimeOffset atUtc)
    {
        if (!ExternalReconciliationPending || totalExternalQuantity < ExternalExitQuantity || remaining < 0 ||
            FilledQuantity - (totalExternalQuantity - ExternalExitQuantity) != remaining ||
            string.IsNullOrWhiteSpace(evidenceJson))
            throw new InvalidOperationException("External exit does not balance managed exposure.");
        ExternalExitQuantity = totalExternalQuantity;
        ExternalExitEvidenceJson = evidenceJson;
        ExternalReconciliationPending = false;
        FilledQuantity = remaining;
        Status = remaining == 0 ? "Closed" : "Protected";
        LastError = null;
        MarkUpdated(atUtc.ToUniversalTime());
    }

    public void Submitted(string brokerOrderId, DateTimeOffset atUtc)
    {
        BrokerOrderId = brokerOrderId;
        Status = "Submitted";
        SubmittedAtUtc = atUtc.ToUniversalTime();
        LastError = null;
    }

    public void Filled(int quantity, decimal averagePrice)
    {
        if (quantity <= 0 || averagePrice <= 0) throw new ArgumentException("Fill is invalid.");
        FilledQuantity = quantity;
        AverageFillPrice = averagePrice;
        Status = quantity < Quantity ? "PartiallyFilled" : "FilledUnprotected";
    }

    public void Protected(string protectionId, DateTimeOffset atUtc)
    {
        ProtectionId = protectionId;
        ProtectedAtUtc = atUtc.ToUniversalTime();
        Status = "Protected";
        LastError = null;
    }

    public void AdjustProtectedExposure(int remainingQuantity, decimal paperStopLoss,
        DateTimeOffset atUtc)
    {
        if (Status is not ("Protected" or "ProtectedScaleMismatch") || remainingQuantity <= 0 || paperStopLoss <= 0)
            throw new InvalidOperationException("Only an open protected position can be adjusted.");
        FilledQuantity = remainingQuantity;
        StopLoss = paperStopLoss;
        MarkUpdated(atUtc.ToUniversalTime());
    }

    public void RecordAddOn(int quantity, DateTimeOffset atUtc)
    {
        if (Status is not ("Protected" or "AddOnSubmitting") || quantity <= 0)
            throw new InvalidOperationException("A live add-on requires an open protected position.");
        FilledQuantity = checked(FilledQuantity + quantity);
        MirroredAddOnQuantity = checked(MirroredAddOnQuantity + quantity);
        Status = "Protected";
        LastError = null;
        MarkUpdated(atUtc.ToUniversalTime());
    }

    public void RecordPartialExit(int quantity, DateTimeOffset atUtc)
    {
        if (Status is not ("Protected" or "PartialSubmitting") || quantity <= 0 || quantity >= FilledQuantity)
            throw new InvalidOperationException("A partial exit must leave a protected position.");
        FilledQuantity -= quantity;
        MirroredPartialExitQuantity = checked(MirroredPartialExitQuantity + quantity);
        Status = "Protected";
        LastError = null;
        MarkUpdated(atUtc.ToUniversalTime());
    }

    public void BeginProtection()
    {
        if (FilledQuantity <= 0) throw new InvalidOperationException("An unfilled order cannot be protected.");
        Status = "ProtectionSubmitting";
    }

    public void ReserveInitialStopRecovery()
    {
        if (Status is not ("ProtectionSubmitting" or "FilledUnprotected" or "PartiallyFilled") ||
            ExecutionBroker != "Groww" || IsSwing || Direction != Direction.Buy ||
            FilledQuantity <= 0 || FilledQuantity > Quantity || ProtectionId != null ||
            ExternalReconciliationPending || string.IsNullOrWhiteSpace(BrokerOrderId))
            throw new InvalidOperationException("Not an eligible initial stop recovery.");
        // Persist before touching the broker. A second restart may only read this attempt.
        Status = "ProtectionRecoverySubmitting";
    }

    public void BeginFinalExit()
    {
        if (Status is not ("Protected" or "ProtectedScaleMismatch")) throw new InvalidOperationException("Cannot start final exit.");
        Status = "FinalExitPending";
    }

    public void BeginFinalSell()
    {
        if (Status != "FinalExitPending") throw new InvalidOperationException("Final sale already attempted.");
        Status = "FinalSellSubmitting";
    }

    public void ReserveResidualProtection(int quantity)
    {
        if (quantity <= 0 || quantity > FilledQuantity) throw new ArgumentOutOfRangeException(nameof(quantity));
        FilledQuantity = quantity;
        Status = "ResidualStopSubmitting";
    }

    public void RecordExitUncertainty(string reason) => LastError = reason;

    private const string StopWarning = "Working stop unverified; check broker immediately. ";
    public bool HasProtectionWarning => LastError?.StartsWith(StopWarning, StringComparison.Ordinal) == true;

    public void SetProtectionWarning(bool missing)
    {
        if (missing == HasProtectionWarning) return;
        if (missing) LastError = StopWarning + LastError;
        else LastError = LastError!.Length == StopWarning.Length ? null : LastError[StopWarning.Length..];
    }

    public void RetainProtectedRemainder(string reason)
    {
        if (FilledQuantity <= 0 || ProtectionId is null) throw new InvalidOperationException("Missing managed protection.");
        Status = "ProtectedScaleMismatch";
        LastError = reason;
    }

    public void BeginScaleAction(string phase)
    {
        if (Status != "Protected" || phase is not ("PartialProtectionResizing" or "PartialSubmitting" or "AddOnSubmitting"))
            throw new InvalidOperationException("Invalid live scale action.");
        Status = phase;
    }

    public void BeginPartialSubmission()
    {
        if (Status != "PartialProtectionResizing") throw new InvalidOperationException("Partial protection was not reserved.");
        Status = "PartialSubmitting";
    }

    public void RecoverUnsentPartial()
    {
        if (Status is not ("PartialProtectionResizing" or "PartialSubmitting"))
            throw new InvalidOperationException("No partial preparation to recover.");
        Status = "PartialProtectionResizing";
    }

    public void ResidualProtected(string id, DateTimeOffset atUtc)
    {
        Protected(id, atUtc);
        Status = "ResidualProtected";
        LastError = "Final sell incomplete; residual broker stop verified. New entries blocked.";
    }

    public void RequireReconciliation(string reason)
    {
        Status = "ReconciliationRequired";
        LastError = reason;
    }

    public void FlagParityMismatch(string reason)
    {
        if (Status != "Protected" || string.IsNullOrWhiteSpace(reason))
            throw new InvalidOperationException("Only a protected live position can report a parity mismatch.");
        LastError = reason;
    }

    public void Reject(string reason, DateTimeOffset atUtc)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A rejection reason is required.", nameof(reason));
        Status = "Rejected";
        LastError = reason;
        MarkUpdated(atUtc.ToUniversalTime());
    }

    public void Closed(DateTimeOffset atUtc)
    {
        Status = "Closed";
        FilledQuantity = 0;
        LastError = null;
        MarkUpdated(atUtc.ToUniversalTime());
    }
}
