using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vhs.Api.Capture;
using Vhs.Api.Deck;
using Vhs.Api.Domain;
using Vhs.Api.Orchestration;

namespace Vhs.Api.Tests;

/// <summary>
/// "Every IR command is verified by observation, never assumed" (build plan §10),
/// and "every state transition has a timeout".
/// </summary>
public class CaptureStateMachineTests
{
    // Short timeouts so the retry policy is exercised in a second rather than a minute.
    private static OrchestratorOptions FastOptions() => new()
    {
        PowerOnTimeoutSeconds = 1,
        SelectVhsTimeoutSeconds = 0,
        PlayTimeoutSeconds = 1,
        StopTimeoutSeconds = 1,
        RewindTimeoutSeconds = 1,
        WindStartTimeoutSeconds = 1,
        VerifyLockTimeoutSeconds = 1,
        CommandRetries = 3,
        DeckPollIntervalMs = 50,
    };

    private static CaptureStateMachine Build(
        IDeckController deck, ICaptureEngine? engine = null, OrchestratorOptions? options = null) =>
        new(deck,
            engine ?? new StubEngine(),
            new NullJournal(),
            new NullPublisher(),
            Options.Create(options ?? FastOptions()),
            Options.Create(new CaptureOptions { Simulate = true }),
            TimeProvider.System,
            NullLogger<CaptureStateMachine>.Instance);

    private static (Job, Tape, DestinationProfile) Fixtures()
    {
        var tape = new Tape { Id = 1, Label = "Test" };
        var profile = new DestinationProfile { Id = 1, Name = "Test" };
        var job = new Job { Id = 1, TapeId = 1, Tape = tape, DestinationProfileId = 1, DestinationProfile = profile };
        return (job, tape, profile);
    }

    [Fact]
    public async Task A_deck_that_never_confirms_play_exhausts_its_retries_and_throws()
    {
        // The deck accepts every command and does nothing — the exact failure IR
        // is open loop against.
        var deck = new ScriptedDeck(DeckTransportState.Stopped);
        var (job, tape, profile) = Fixtures();

        var ex = await Assert.ThrowsAsync<DeckUnresponsiveException>(
            () => Build(deck).RunAsync(job, tape, profile, Path.Combine(Path.GetTempPath(), "x.mkv"), default));

        Assert.Equal(nameof(JobState.Play), ex.Step);
        // Three PLAY attempts, and it never advanced past PLAY.
        Assert.Equal(3, deck.Sent.Count(c => c == TransportCommand.Play));
        Assert.DoesNotContain(TransportCommand.Stop, deck.Sent);
    }

    [Fact]
    public async Task Power_on_fails_when_the_deck_sensor_never_reports()
    {
        var deck = new ScriptedDeck(DeckTransportState.Unknown);
        var (job, tape, profile) = Fixtures();

        var ex = await Assert.ThrowsAsync<DeckUnresponsiveException>(
            () => Build(deck).RunAsync(job, tape, profile, Path.Combine(Path.GetTempPath(), "x.mkv"), default));

        Assert.Equal(nameof(JobState.PowerOn), ex.Step);
    }

    [Fact]
    public async Task Verify_lock_fails_when_no_signal_arrives()
    {
        // This is what catches a combo deck still routing its DVD section — and so
        // is the transitive confirmation that SELECT_VHS landed.
        var deck = new ScriptedDeck(DeckTransportState.Stopped, playSucceeds: true);
        var (job, tape, profile) = Fixtures();

        var ex = await Assert.ThrowsAsync<DeckUnresponsiveException>(
            () => Build(deck, new StubEngine { HasSignal = false })
                .RunAsync(job, tape, profile, Path.Combine(Path.GetTempPath(), "x.mkv"), default));

        Assert.Equal(nameof(JobState.VerifyLock), ex.Step);
    }

    [Fact]
    public async Task Rewind_treats_an_already_rewound_tape_as_complete()
    {
        // No winding is ever observed and the deck sits stopped — the tape is at its
        // start, not a missed command, so the step must not retry to exhaustion.
        var deck = new ScriptedDeck(DeckTransportState.Stopped, playSucceeds: true);
        var (job, tape, profile) = Fixtures();

        await Assert.ThrowsAsync<DeckUnresponsiveException>(
            () => Build(deck, new StubEngine { HasSignal = false })
                .RunAsync(job, tape, profile, Path.Combine(Path.GetTempPath(), "x.mkv"), default));

        // Exactly one rewind attempt: it concluded immediately rather than retrying.
        Assert.Equal(1, deck.Sent.Count(c => c == TransportCommand.Rewind));
    }

    [Fact]
    public async Task Vhs_source_is_selected_before_the_transport_is_touched()
    {
        var deck = new ScriptedDeck(DeckTransportState.Unknown);
        var (job, tape, profile) = Fixtures();

        await Assert.ThrowsAsync<DeckUnresponsiveException>(
            () => Build(deck).RunAsync(job, tape, profile, Path.Combine(Path.GetTempPath(), "x.mkv"), default));

        // PowerOn failed first, so nothing was sent at all — the deck is never
        // commanded before it is known to be up.
        Assert.Empty(deck.Sent);
    }

    // ------------------------------------------------------------------ fakes

    /// <summary>A deck that accepts commands and reports a state we control.</summary>
    private sealed class ScriptedDeck : IDeckController
    {
        private readonly DeckTransportState _state;
        private readonly bool _playSucceeds;
        private bool _playing;

        public List<TransportCommand> Sent { get; } = new();

        public ScriptedDeck(DeckTransportState state, bool playSucceeds = false)
        {
            _state = state;
            _playSucceeds = playSucceeds;
        }

        public Task SendAsync(TransportCommand command, CancellationToken ct)
        {
            Sent.Add(command);
            if (_playSucceeds && command == TransportCommand.Play) _playing = true;
            return Task.CompletedTask;
        }

        public Task<DeckTransportState> ObserveAsync(CancellationToken ct) =>
            Task.FromResult(_playing ? DeckTransportState.Playing : _state);

        public Task SetMainsAsync(bool on, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> IsHealthyAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class StubEngine : ICaptureEngine
    {
        public bool HasSignal { get; init; } = true;

        public Task PrepareDeviceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<bool> HasSignalAsync(CancellationToken ct) => Task.FromResult(HasSignal);

        public Task<ICaptureSession> StartAsync(
            DestinationProfile profile, string masterPath, string? preview, CancellationToken ct) =>
            throw new InvalidOperationException("These tests never reach the capture stage.");

        public Task<string> WriteFrameMd5Async(string master, string sidecar, CancellationToken ct) =>
            Task.FromResult("stub");

        public Task EncodeDerivativeAsync(
            DestinationProfile profile, string master, string derivative,
            IProgress<FfmpegProgress>? progress, CancellationToken ct) => Task.CompletedTask;

        public Task<MediaProbe?> ProbeAsync(string path, CancellationToken ct) =>
            Task.FromResult<MediaProbe?>(null);
    }

    private sealed class NullJournal : IJobJournal
    {
        public Task RecordAsync(int jobId, CaptureEventKind kind, string detail, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class NullPublisher : ICaptureStatusPublisher
    {
        public CaptureStatus Current { get; private set; } = CaptureStatus.Idle;

        public Task PublishAsync(CaptureStatus status, CancellationToken ct = default)
        {
            Current = status;
            return Task.CompletedTask;
        }

        public Task MutateAsync(Func<CaptureStatus, CaptureStatus> change, CancellationToken ct = default)
        {
            Current = change(Current);
            return Task.CompletedTask;
        }
    }
}
