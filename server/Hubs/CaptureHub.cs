using Microsoft.AspNetCore.SignalR;
using Vhs.Api.Orchestration;

namespace Vhs.Api.Hubs;

/// <summary>
/// Live capture state for the UI. Push-only: the client sends nothing here, and
/// every control action goes through the REST API instead, so that operator
/// commands are authorised and audited on one path rather than two.
/// </summary>
public sealed class CaptureHub : Hub
{
    private readonly ICaptureStatusPublisher _status;

    public CaptureHub(ICaptureStatusPublisher status) => _status = status;

    public override async Task OnConnectedAsync()
    {
        // Send the current snapshot immediately, so a UI that connects mid-capture
        // is not blank until the next mutation.
        await Clients.Caller.SendAsync("status", _status.Current);
        await base.OnConnectedAsync();
    }
}
