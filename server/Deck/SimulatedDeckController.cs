using Microsoft.Extensions.Options;
using Vhs.Api.Domain;

namespace Vhs.Api.Deck;

/// <summary>
/// A deck that exists only in memory. Selected when <c>Deck:Simulate</c> is true,
/// so the state machine, queue, API and UI can be exercised on a machine with no
/// ESP32, no relay board and no tape.
///
/// It models the two behaviours the state machine actually depends on:
///   * commands take a moment to take effect, so an immediate observation still
///     shows the old state — which keeps the "verify, never assume" path honest;
///   * a rewind finishes, and a playing tape eventually runs out and stops, which
///     is what layer 1 of the tape-end arbiter watches for.
/// </summary>
public sealed class SimulatedDeckController : IDeckController
{
    private readonly ILogger<SimulatedDeckController> _log;
    private readonly TimeProvider _time;
    private readonly DeckOptions _options;
    private readonly object _gate = new();

    /// <summary>Scheduled transitions, applied lazily on observation.</summary>
    private readonly List<(DateTimeOffset At, DeckTransportState State)> _schedule = new();

    private DeckTransportState _state = DeckTransportState.Stopped;
    private bool _mains = true;

    public SimulatedDeckController(
        ILogger<SimulatedDeckController> log, TimeProvider time, IOptions<DeckOptions> options)
    {
        _log = log;
        _time = time;
        _options = options.Value;
    }

    public Task SendAsync(TransportCommand command, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_mains)
            {
                _log.LogWarning("Simulated deck: {Command} ignored, mains are off", command);
                return Task.CompletedTask;
            }

            var now = _time.GetUtcNow();
            var actuation = TimeSpan.FromSeconds(_options.SimulatedActuationSeconds);
            _schedule.Clear();

            switch (command)
            {
                case TransportCommand.Play:
                    _schedule.Add((now + actuation, DeckTransportState.Playing));
                    // The tape runs out. This is what makes layer 1 fire in
                    // simulation instead of falling through to the detectors.
                    _schedule.Add((
                        now + actuation + TimeSpan.FromSeconds(_options.SimulatedTapeSeconds),
                        DeckTransportState.Stopped));
                    break;

                case TransportCommand.Rewind:
                case TransportCommand.FastForward:
                    _schedule.Add((now + actuation, DeckTransportState.Winding));
                    _schedule.Add((
                        now + actuation + TimeSpan.FromSeconds(_options.SimulatedWindSeconds),
                        DeckTransportState.Stopped));
                    break;

                case TransportCommand.Stop:
                case TransportCommand.Pause:
                    _schedule.Add((now + actuation, DeckTransportState.Stopped));
                    break;

                default:
                    // SelectVhs and Record leave the transport where it is —
                    // which is exactly why SELECT_VHS cannot be verified directly.
                    break;
            }
        }

        _log.LogInformation("Simulated deck: {Command}", command);
        return Task.CompletedTask;
    }

    public Task<DeckTransportState> ObserveAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_mains) return Task.FromResult(DeckTransportState.Unknown);

            var now = _time.GetUtcNow();
            for (var i = _schedule.Count - 1; i >= 0; i--)
            {
                if (_schedule[i].At > now) continue;

                // Entries are appended in chronological order, so the last due one wins.
                _state = _schedule[i].State;
                _schedule.RemoveRange(0, i + 1);
                break;
            }

            return Task.FromResult(_state);
        }
    }

    public Task SetMainsAsync(bool on, CancellationToken ct)
    {
        lock (_gate)
        {
            _mains = on;
            // A power cycle drops the transport, exactly like the real thing.
            _schedule.Clear();
            _state = DeckTransportState.Stopped;
        }

        _log.LogInformation("Simulated deck: mains {State}", on ? "ON" : "OFF");
        return Task.CompletedTask;
    }

    public Task<bool> IsHealthyAsync(CancellationToken ct) => Task.FromResult(true);

    /// <summary>Test hook: end the tape now, as if it had run out.</summary>
    public void SimulateTapeEnd()
    {
        lock (_gate)
        {
            _schedule.Clear();
            _state = DeckTransportState.Stopped;
        }
    }
}
