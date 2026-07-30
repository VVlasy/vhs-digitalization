using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vhs.Api.Domain;

namespace Vhs.Api.Deck;

/// <summary>
/// Talks to Home Assistant's REST API and nothing else. Transport commands are
/// service calls; deck state is a sensor read.
/// </summary>
public sealed class HomeAssistantDeckController : IDeckController
{
    private readonly HttpClient _http;
    private readonly DeckOptions _options;
    private readonly ILogger<HomeAssistantDeckController> _log;

    public HomeAssistantDeckController(
        IHttpClientFactory factory,
        IOptions<DeckOptions> options,
        ILogger<HomeAssistantDeckController> log)
    {
        _options = options.Value;
        _log = log;
        _http = factory.CreateClient(nameof(HomeAssistantDeckController));
        _http.BaseAddress = new Uri(_options.BaseUrl.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(_options.HttpTimeoutSeconds);
        if (!string.IsNullOrWhiteSpace(_options.Token))
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", _options.Token);
    }

    public async Task SendAsync(TransportCommand command, CancellationToken ct)
    {
        // A combo deck's transport keys may act on whichever section is currently
        // selected, so the section is re-selected before every transport command
        // rather than tracked (§2.1). Turn this off via
        // Deck:SelectSourceBeforeEveryCommand if the deck's remote has section-
        // specific keys. SelectVhs itself is exempt, or this would recurse.
        if (_options.SelectSourceBeforeEveryCommand && command != TransportCommand.SelectVhs)
        {
            await CallServiceAsync(_options.EntityFor(TransportCommand.SelectVhs), ct);
            await Task.Delay(_options.SourceSelectSettleMs, ct);
        }

        await CallServiceAsync(_options.EntityFor(command), ct);
        _log.LogInformation("Deck: sent {Command} (open loop — awaiting observation)", command);
    }

    public async Task<DeckTransportState> ObserveAsync(CancellationToken ct)
    {
        var play = await ReadBinaryStateAsync(_options.PlaySensorEntity, ct);
        if (play is null) return DeckTransportState.Unknown;
        if (play is true) return DeckTransportState.Playing;

        // PLAY is dark. If a winding sensor exists, distinguish "stopped" from the
        // auto-rewind that many decks start the instant the tape runs out.
        if (!string.IsNullOrWhiteSpace(_options.WindingSensorEntity))
        {
            var winding = await ReadBinaryStateAsync(_options.WindingSensorEntity, ct);
            if (winding is true) return DeckTransportState.Winding;
            if (winding is null) return DeckTransportState.Unknown;
        }

        return DeckTransportState.Stopped;
    }

    public Task SetMainsAsync(bool on, CancellationToken ct)
    {
        var entity = _options.MainsSwitchEntity;
        var domain = entity.Split('.', 2)[0];
        return PostServiceAsync(domain, on ? "turn_on" : "turn_off", entity, ct);
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            return await ReadBinaryStateAsync(_options.PlaySensorEntity, ct) is not null;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Deck health check failed");
            return false;
        }
    }

    private Task CallServiceAsync(string entityId, CancellationToken ct)
    {
        var (domain, service) = DeckOptions.ServiceFor(entityId);
        return PostServiceAsync(domain, service, entityId, ct);
    }

    private async Task PostServiceAsync(string domain, string service, string entityId, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/services/{domain}/{service}",
            new { entity_id = entityId },
            ct);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new DeckCommandException(
                $"Home Assistant rejected {domain}.{service} for '{entityId}': " +
                $"{(int)response.StatusCode} {response.ReasonPhrase}. {body}");
        }
    }

    /// <summary>
    /// Reads an entity's state as a tri-state: true/false, or null when the sensor
    /// is unknown/unavailable. Null is never coerced to false — an unreadable
    /// sensor must not look like "deck stopped" and end a capture early.
    /// </summary>
    private async Task<bool?> ReadBinaryStateAsync(string entityId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entityId)) return null;

        using var response = await _http.GetAsync($"api/states/{entityId}", ct);
        if (!response.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("state", out var stateElement)) return null;

        return stateElement.GetString() switch
        {
            "on" or "true" or "playing" or "open" => true,
            "off" or "false" or "idle" or "closed" => false,
            _ => null, // "unknown", "unavailable", anything unexpected
        };
    }
}

public sealed class DeckCommandException : Exception
{
    public DeckCommandException(string message) : base(message) { }
}
