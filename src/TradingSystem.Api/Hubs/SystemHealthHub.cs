using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace TradingSystem.Api.Hubs;

[Authorize(Roles = "Administrator")]
public sealed class SystemHealthHub : Hub
{
    public const string NiftyWorkspaceGroup = "nifty-workspace";

    public static string WorkspaceGroup(string market) => $"market-workspace:{market}";

    public Task SubscribeNiftyWorkspace() =>
        Groups.AddToGroupAsync(Context.ConnectionId, NiftyWorkspaceGroup);

    // Older clients retry the entire batch if a join throws. Ignore retired
    // groups without disrupting delivery for the remaining subscriptions.
    public Task SubscribeMarketWorkspace(string market) =>
        market is "nifty" or "sensex"
            ? Groups.AddToGroupAsync(Context.ConnectionId, WorkspaceGroup(market))
            : Task.CompletedTask;
}
