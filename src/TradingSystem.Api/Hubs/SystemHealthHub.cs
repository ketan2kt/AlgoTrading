using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace TradingSystem.Api.Hubs;

[Authorize(Roles = "Administrator")]
public sealed class SystemHealthHub(SignalRLiveMarketDataPublisher delivery, IHubContext<SystemHealthHub> hub) : Hub
{
    public override Task OnConnectedAsync()
    {
        var context = Context;
        delivery.Connect(context.ConnectionId, hub.Clients.Client(context.ConnectionId),
            context.Abort, context.ConnectionAborted);
        return base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await delivery.DisconnectAsync(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public const string NiftyWorkspaceGroup = "nifty-workspace";

    public static string WorkspaceGroup(string market) => $"market-workspace:{market}";

    public Task SubscribeNiftyWorkspace() =>
        Groups.AddToGroupAsync(Context.ConnectionId, NiftyWorkspaceGroup);

    // Older clients retry the entire batch if a join throws. Ignore retired
    // groups without disrupting delivery for the remaining subscriptions.
    public async Task SubscribeMarketWorkspace(string market)
    {
        if (market is not ("nifty" or "sensex")) return;
        await Groups.AddToGroupAsync(Context.ConnectionId, WorkspaceGroup(market));
        delivery.Subscribe(Context.ConnectionId, market);
    }
}
