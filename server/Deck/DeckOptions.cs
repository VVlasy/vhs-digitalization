using Vhs.Api.Domain;

namespace Vhs.Api.Deck;

/// <summary>
/// Home Assistant wiring. Every transport command is an HA service call against an
/// entity; the orchestrator never addresses the ESP32 directly (§5).
///
/// Bound from configuration section <c>Deck</c>. In Kubernetes these arrive as
/// <c>Deck__BaseUrl</c>, <c>Deck__Token</c>, <c>Deck__CommandEntities__Play</c>, …
/// </summary>
public sealed class DeckOptions
{
    public const string Section = "Deck";

    public string BaseUrl { get; set; } = "http://homeassistant.local:8123";

    /// <summary>Long-lived access token. Supplied via a Kubernetes Secret.</summary>
    public string Token { get; set; } = "";

    /// <summary>
    /// Transport command -> HA entity id. Buttons (<c>button.*</c>) and scripts
    /// (<c>script.*</c>) are both fine; the service is derived from the entity's
    /// domain by <see cref="ServiceFor"/>.
    /// </summary>
    public Dictionary<string, string> CommandEntities { get; set; } = new()
    {
        [nameof(TransportCommand.Stop)] = "button.vhs_deck_stop",
        [nameof(TransportCommand.Pause)] = "button.vhs_deck_pause",
        [nameof(TransportCommand.Play)] = "button.vhs_deck_play",
        [nameof(TransportCommand.Rewind)] = "button.vhs_deck_rewind",
        [nameof(TransportCommand.FastForward)] = "button.vhs_deck_fast_forward",
        [nameof(TransportCommand.Record)] = "button.vhs_deck_record",
        [nameof(TransportCommand.SelectVhs)] = "button.vhs_deck_select_vhs",
    };

    /// <summary>Relay channel 1 — deck mains. The only thing the relay board does.</summary>
    public string MainsSwitchEntity { get; set; } = "switch.vhs_deck_mains";

    /// <summary>
    /// Phototransistor over the PLAY segment of the front VFD, exposed as a binary
    /// sensor. <c>on</c> = PLAY lit = transport running.
    /// </summary>
    public string PlaySensorEntity { get; set; } = "binary_sensor.vhs_deck_play";

    /// <summary>
    /// Optional second sensor over the REW/FF segment. When set, the controller can
    /// tell "stopped" apart from "auto-rewinding at tape end", which matters because
    /// many decks rewind automatically when the tape runs out (§4).
    /// </summary>
    public string WindingSensorEntity { get; set; } = "";

    /// <summary>
    /// Whether a VHS source-select must precede every transport command. True by
    /// default: on a combo deck one transport key set may drive whichever section is
    /// currently selected, and the build plan is explicit that section state is
    /// never assumed (§2.1).
    ///
    /// Set false if the LG remote turns out to have section-specific transport keys
    /// (a separate VCR PLAY and DVD PLAY) — then the section is already implicit in
    /// the captured code and there is nothing to select. Delete the Select VHS
    /// button from <c>esphome/vhs-deck.yaml</c> at the same time.
    /// </summary>
    public bool SelectSourceBeforeEveryCommand { get; set; } = true;

    /// <summary>Settle time after a source-select before the transport command follows.</summary>
    public int SourceSelectSettleMs { get; set; } = 400;

    public int HttpTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// When true the deck layer is stubbed out and no HTTP is attempted. Lets the
    /// orchestrator, API and UI run on a dev box with no ESP32 present.
    /// </summary>
    public bool Simulate { get; set; }

    /// <summary>Simulation only: delay between a command and the front panel showing it.</summary>
    public double SimulatedActuationSeconds { get; set; } = 1;

    /// <summary>Simulation only: how long a simulated rewind takes.</summary>
    public double SimulatedWindSeconds { get; set; } = 5;

    /// <summary>
    /// Simulation only: how long a simulated tape plays before running out. This is
    /// what makes layer 1 of the arbiter fire in simulation rather than falling
    /// through to the stream detectors.
    /// </summary>
    public double SimulatedTapeSeconds { get; set; } = 25;

    public string EntityFor(TransportCommand command) =>
        CommandEntities.TryGetValue(command.ToString(), out var e) && !string.IsNullOrWhiteSpace(e)
            ? e
            : throw new InvalidOperationException(
                $"No Home Assistant entity configured for transport command '{command}'. " +
                $"Set Deck:CommandEntities:{command}.");

    /// <summary>
    /// Maps an entity id to the service that activates it. Anything unrecognised
    /// falls back to <c>homeassistant.turn_on</c>, which HA routes by domain.
    /// </summary>
    public static (string Domain, string Service) ServiceFor(string entityId)
    {
        var domain = entityId.Split('.', 2)[0];
        return domain switch
        {
            "button" => ("button", "press"),
            "input_button" => ("input_button", "press"),
            "script" => ("script", "turn_on"),
            "scene" => ("scene", "turn_on"),
            "switch" => ("switch", "turn_on"),
            _ => ("homeassistant", "turn_on"),
        };
    }
}
