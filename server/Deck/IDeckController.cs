using Vhs.Api.Domain;

namespace Vhs.Api.Deck;

/// <summary>
/// The orchestrator's only view of the deck. Deliberately narrow, and deliberately
/// backed by Home Assistant services rather than the ESP32 (§5) — IR can be swapped
/// for a wired transport control later without touching orchestrator code.
///
/// Every method here is <em>open loop</em>. A successful call means "Home Assistant
/// accepted the service call", never "the deck did the thing". Confirmation is the
/// caller's job, via <see cref="ObserveAsync"/>.
/// </summary>
public interface IDeckController
{
    /// <summary>Fires the IR command. Returns when HA accepts it, not when the deck acts.</summary>
    Task SendAsync(TransportCommand command, CancellationToken ct);

    /// <summary>Reads the physically-observed transport state (phototransistor over the VFD).</summary>
    Task<DeckTransportState> ObserveAsync(CancellationToken ct);

    /// <summary>Switches deck mains via the relay board. The hard reset of last resort.</summary>
    Task SetMainsAsync(bool on, CancellationToken ct);

    /// <summary>True when the deck sensor is reachable and reporting. Used for preflight.</summary>
    Task<bool> IsHealthyAsync(CancellationToken ct);
}
