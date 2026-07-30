using Vhs.Api.Domain;

namespace Vhs.Api.Deck;

/// <summary>
/// Sony SIRC 12-bit reference table (build plan §2.1).
///
/// A 12-bit frame is a 7-bit command followed by a 5-bit device address. ESPHome's
/// <c>remote_transmitter.transmit_sony</c> takes the frame as a single integer laid
/// out as <c>(address &lt;&lt; 7) | command</c>, which is what <see cref="Frame"/>
/// computes.
///
/// Nothing in the orchestrator transmits IR — the ESP32 does, and the orchestrator
/// only ever calls Home Assistant services (§5). This table exists so the ESPHome
/// config and the C# side cannot drift, and so the generated config is reviewable.
/// </summary>
public static class SircCommand
{
    /// <summary>Device address 11 = VTR3, the VHS section of a combo deck.</summary>
    public const int VtrAddress = 11;

    /// <summary>40 kHz carrier, per the SIRC spec.</summary>
    public const int CarrierHz = 40_000;

    /// <summary>Frames per command. At least 3 — a single frame is routinely missed.</summary>
    public const int RepeatCount = 3;

    /// <summary>Milliseconds between frame *starts* (not between frame ends).</summary>
    public const int RepeatIntervalMs = 45;

    /// <summary>7-bit command codes.</summary>
    public static readonly IReadOnlyDictionary<TransportCommand, int> Codes =
        new Dictionary<TransportCommand, int>
        {
            [TransportCommand.Stop] = 0x18,
            [TransportCommand.Pause] = 0x19,
            [TransportCommand.Play] = 0x1A,
            [TransportCommand.Rewind] = 0x1B,
            [TransportCommand.FastForward] = 0x1C,
            [TransportCommand.Record] = 0x2E,
            // Deliberately absent: SelectVhs. It is not in the standard SIRC table
            // and must be captured from the original remote with remote_receiver
            // (§9 q4). It is transmitted from ESPHome as a raw/pronto code.
        };

    /// <summary>The 12-bit frame value for a command at the VHS device address.</summary>
    public static int Frame(TransportCommand command, int address = VtrAddress)
    {
        if (!Codes.TryGetValue(command, out var code))
            throw new ArgumentOutOfRangeException(
                nameof(command),
                $"{command} has no standard SIRC code; it must be sent as a captured raw code.");

        return (address << 7) | code;
    }
}
