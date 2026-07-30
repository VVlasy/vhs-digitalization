using Vhs.Api.Capture;
using Vhs.Api.Domain;
using Vhs.Api.Orchestration;

namespace Vhs.Api.Tests;

/// <summary>
/// The firing rule from build plan §4. These are the tests that matter most: a
/// false positive here truncates an irreplaceable tape, and a false negative burns
/// three hours of deck time.
/// </summary>
public class TapeEndArbiterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static TapeEndArbiter Build(
        double debounceSeconds = 10, double graceSeconds = 60, double timeoutMinutes = 195) =>
        new(T0,
            TimeSpan.FromSeconds(debounceSeconds),
            TimeSpan.FromSeconds(graceSeconds),
            TimeSpan.FromMinutes(timeoutMinutes));

    private static DetectorSignal Signal(DetectorKind kind, bool started) =>
        new(kind, started, 0, null, "test");

    // ----------------------------------------------------------- layer 1

    [Fact]
    public void Deck_stop_after_debounce_ends_cleanly()
    {
        var arbiter = Build(debounceSeconds: 10);
        arbiter.ObserveDeck(DeckTransportState.Playing, T0);
        arbiter.ObserveDeck(DeckTransportState.Stopped, T0.AddSeconds(30));

        Assert.Equal(ArbiterVerdict.Continue, arbiter.Evaluate(T0.AddSeconds(35)).Verdict);

        var decision = arbiter.Evaluate(T0.AddSeconds(41));
        Assert.Equal(ArbiterVerdict.EndClean, decision.Verdict);
        Assert.Equal(EndReason.DeckStopped, decision.ToEndReason());
    }

    [Fact]
    public void Auto_rewind_at_tape_end_counts_as_a_stop()
    {
        // Many decks never report "stopped" — they go straight to rewinding when
        // the tape runs out. Winding must therefore satisfy layer 1 (§4).
        var arbiter = Build(debounceSeconds: 10);
        arbiter.ObserveDeck(DeckTransportState.Playing, T0);
        arbiter.ObserveDeck(DeckTransportState.Winding, T0.AddSeconds(30));

        Assert.Equal(ArbiterVerdict.EndClean, arbiter.Evaluate(T0.AddSeconds(45)).Verdict);
    }

    [Fact]
    public void Playback_resuming_cancels_the_debounce()
    {
        var arbiter = Build(debounceSeconds: 10);
        arbiter.ObserveDeck(DeckTransportState.Playing, T0);
        arbiter.ObserveDeck(DeckTransportState.Stopped, T0.AddSeconds(10));
        arbiter.ObserveDeck(DeckTransportState.Playing, T0.AddSeconds(14));

        Assert.Equal(ArbiterVerdict.Continue, arbiter.Evaluate(T0.AddSeconds(30)).Verdict);
    }

    [Fact]
    public void Unknown_deck_state_never_ends_a_capture()
    {
        // An unreachable sensor must not look like a stopped deck.
        var arbiter = Build(debounceSeconds: 10);
        arbiter.ObserveDeck(DeckTransportState.Playing, T0);

        for (var s = 1; s <= 120; s++)
            arbiter.ObserveDeck(DeckTransportState.Unknown, T0.AddSeconds(s));

        Assert.Equal(ArbiterVerdict.Continue, arbiter.Evaluate(T0.AddSeconds(120)).Verdict);
    }

    [Fact]
    public void Layer_one_stays_disarmed_until_play_is_actually_observed()
    {
        // Without this guard a lagging phototransistor would end the capture in its
        // first seconds, before the deck had visibly started.
        var arbiter = Build(debounceSeconds: 5);
        arbiter.ObserveDeck(DeckTransportState.Stopped, T0);

        Assert.False(arbiter.DeckLayerArmed);
        Assert.Equal(ArbiterVerdict.Continue, arbiter.Evaluate(T0.AddSeconds(60)).Verdict);
    }

    // ----------------------------------------------------------- layer 2

    [Fact]
    public void Video_black_alone_does_not_end_a_capture()
    {
        // A genuinely black scene in the content still has audio.
        var arbiter = Build(graceSeconds: 60);
        arbiter.ObserveDetector(Signal(DetectorKind.Black, true), T0);

        Assert.False(arbiter.IsSuspected);
        Assert.Equal(ArbiterVerdict.Continue, arbiter.Evaluate(T0.AddSeconds(300)).Verdict);
    }

    [Fact]
    public void Silence_alone_does_not_end_a_capture()
    {
        var arbiter = Build(graceSeconds: 60);
        arbiter.ObserveDetector(Signal(DetectorKind.Silence, true), T0);

        Assert.False(arbiter.IsSuspected);
        Assert.Equal(ArbiterVerdict.Continue, arbiter.Evaluate(T0.AddSeconds(300)).Verdict);
    }

    [Theory]
    [InlineData(DetectorKind.Black)]
    [InlineData(DetectorKind.Freeze)]
    public void Video_dead_plus_silence_suspects_then_ends_after_the_grace(DetectorKind video)
    {
        var arbiter = Build(graceSeconds: 60);
        arbiter.ObserveDetector(Signal(video, true), T0.AddSeconds(100));
        arbiter.ObserveDetector(Signal(DetectorKind.Silence, true), T0.AddSeconds(100));

        Assert.True(arbiter.IsSuspected);
        // Still capturing during the grace period, exactly as §4 specifies.
        Assert.Equal(ArbiterVerdict.Continue, arbiter.Evaluate(T0.AddSeconds(140)).Verdict);

        var decision = arbiter.Evaluate(T0.AddSeconds(161));
        Assert.Equal(ArbiterVerdict.EndSuspected, decision.Verdict);
        Assert.Equal(EndReason.SuspectedEnd, decision.ToEndReason());
    }

    [Fact]
    public void Picture_returning_during_the_grace_cancels_the_suspicion()
    {
        var arbiter = Build(graceSeconds: 60);
        arbiter.ObserveDetector(Signal(DetectorKind.Freeze, true), T0.AddSeconds(10));
        arbiter.ObserveDetector(Signal(DetectorKind.Silence, true), T0.AddSeconds(10));
        Assert.True(arbiter.IsSuspected);

        arbiter.ObserveDetector(Signal(DetectorKind.Freeze, false), T0.AddSeconds(30));

        Assert.False(arbiter.IsSuspected);
        Assert.Equal(ArbiterVerdict.Continue, arbiter.Evaluate(T0.AddSeconds(200)).Verdict);
    }

    [Fact]
    public void Freeze_still_counts_when_black_ends_but_silence_holds()
    {
        // A blue screen is frozen but not black: blackdetect drops out while
        // freezedetect stays asserted, and that must still satisfy the video half.
        var arbiter = Build(graceSeconds: 30);
        arbiter.ObserveDetector(Signal(DetectorKind.Black, true), T0);
        arbiter.ObserveDetector(Signal(DetectorKind.Freeze, true), T0);
        arbiter.ObserveDetector(Signal(DetectorKind.Silence, true), T0);
        arbiter.ObserveDetector(Signal(DetectorKind.Black, false), T0.AddSeconds(5));

        Assert.True(arbiter.IsSuspected);
        Assert.Equal(ArbiterVerdict.EndSuspected, arbiter.Evaluate(T0.AddSeconds(40)).Verdict);
    }

    // ----------------------------------------------------------- layer 3 & precedence

    [Fact]
    public void Hard_timeout_always_fires()
    {
        var arbiter = Build(timeoutMinutes: 195);

        Assert.Equal(ArbiterVerdict.Continue, arbiter.Evaluate(T0.AddMinutes(194)).Verdict);

        var decision = arbiter.Evaluate(T0.AddMinutes(195));
        Assert.Equal(ArbiterVerdict.EndTimeout, decision.Verdict);
        Assert.Equal(EndReason.TimeoutTerminated, decision.ToEndReason());
    }

    [Fact]
    public void Hard_timeout_outranks_a_running_grace_period()
    {
        var arbiter = Build(graceSeconds: 60, timeoutMinutes: 10);
        arbiter.ObserveDetector(Signal(DetectorKind.Freeze, true), T0.AddMinutes(9));
        arbiter.ObserveDetector(Signal(DetectorKind.Silence, true), T0.AddMinutes(9));

        Assert.Equal(ArbiterVerdict.EndTimeout, arbiter.Evaluate(T0.AddMinutes(11)).Verdict);
    }

    [Fact]
    public void Deck_stop_outranks_a_suspected_end()
    {
        // Ground truth wins: the job ends clean rather than flagged for review.
        var arbiter = Build(debounceSeconds: 10, graceSeconds: 60);
        arbiter.ObserveDeck(DeckTransportState.Playing, T0);
        arbiter.ObserveDetector(Signal(DetectorKind.Freeze, true), T0.AddSeconds(20));
        arbiter.ObserveDetector(Signal(DetectorKind.Silence, true), T0.AddSeconds(20));
        arbiter.ObserveDeck(DeckTransportState.Stopped, T0.AddSeconds(25));

        var decision = arbiter.Evaluate(T0.AddSeconds(90));
        Assert.Equal(ArbiterVerdict.EndClean, decision.Verdict);
        Assert.Equal(EndReason.DeckStopped, decision.ToEndReason());
    }

    [Fact]
    public void Continue_maps_to_no_end_reason()
    {
        Assert.Equal(EndReason.None, Build().Evaluate(T0.AddSeconds(1)).ToEndReason());
        Assert.False(Build().Evaluate(T0.AddSeconds(1)).ShouldEnd);
    }
}
