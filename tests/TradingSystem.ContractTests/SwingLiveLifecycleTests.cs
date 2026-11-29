using Microsoft.EntityFrameworkCore;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;
using TradingSystem.Application.Broker;
using System.Text.Json;

namespace TradingSystem.ContractTests;

public sealed class SwingLiveLifecycleTests
{
    internal static LiveExecutionIntent Intent(bool swing=true)
    {
        var at=new DateTimeOffset(2026,11,27,4,0,0,TimeSpan.Zero);
        var i=new LiveExecutionIntent(Guid.NewGuid(),"MARKET_POSITION",Guid.NewGuid(),"BANK-NIFTY",Guid.NewGuid(),Direction.Buy,60,100,70,200,
            "LE0123456789012345",at,isSwing:swing);
        i.Filled(60,100);i.Protected("old",at);return i;
    }
    [Fact] public void RenewalNeverChangesIntradayOrSameDayStops()
    {
        var next=new DateTimeOffset(2026,11,30,4,0,0,TimeSpan.Zero);
        Assert.True(AutomaticLiveExecutionService.SwingProtectionNeedsRenewal(Intent(),next));
        Assert.False(AutomaticLiveExecutionService.SwingProtectionNeedsRenewal(Intent(false),next));
        Assert.False(AutomaticLiveExecutionService.SwingProtectionNeedsRenewal(Intent(),next.AddDays(-3)));
        Assert.False(AutomaticLiveExecutionService.SwingProtectionNeedsRenewal(Intent(),next.AddHours(8)));
    }
    [Fact] public void RenewalReferenceIsDurableBeforeSubmissionAndCannotBeReservedTwice()
    {
        var i=Intent(); i.ReserveSwingProtection("LP1234567890123456");
        Assert.Equal("ProtectionSubmitting",i.Status);Assert.Equal("LP1234567890123456",AutomaticLiveExecutionService.ProtectionReference(i));
        Assert.Throws<InvalidOperationException>(()=>i.ReserveSwingProtection("LP1234567890123457"));
        Assert.Throws<InvalidOperationException>(()=>Intent(false).ReserveSwingProtection("LP1234567890123456"));
        Assert.Equal(70,i.StopLoss);Assert.Equal(60,i.FilledQuantity);
    }
    [Fact] public void GapPartialFillOnlyRetriesConfirmedRemainder()
    {
        var i=Intent();i.BeginSwingExit();i.ReserveSwingExit("SX1234567890123456");
        Assert.Throws<InvalidOperationException>(()=>i.ReserveSwingExit("SX1234567890123457"));
        i.SettleSwingExit(30,DateTimeOffset.UtcNow);Assert.Equal(30,i.FilledQuantity);Assert.Equal("SwingExitReady",i.Status);
        Assert.Throws<InvalidOperationException>(()=>i.SettleSwingExit(30,DateTimeOffset.UtcNow));
        i.ReserveSwingExit("SX1234567890123457");i.SettleSwingExit(30,DateTimeOffset.UtcNow);Assert.Equal("Closed",i.Status);
    }
    [Fact] public void AdditiveMigrationMatchesModel()
    {
        using var db=new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql("Host=localhost;Database=offline_model").Options,TimeProvider.System);
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Contains("20261129180000_PersistSwingExecutionOwnership",db.Database.GetMigrations());
    }
    [Fact] public void PriorSessionExternalFillsRemainAccountedWithoutInventingOrders()
    {
        var i=Intent();var friday=new DateTimeOffset(2026,11,27,5,0,0,TimeSpan.Zero);
        i.BeginExternalReconciliation();i.CompleteExternalReconciliation(30,30,
            JsonSerializer.Serialize(new ExternalExitFill[]{new("manual1",30,120,friday)}),friday);
        Assert.Empty(LiveExternalExitReconciler.CarriedExternalFills(i,friday));
        Assert.Equal(30,Assert.Single(LiveExternalExitReconciler.CarriedExternalFills(i,friday.AddDays(3))).Quantity);
    }
}
