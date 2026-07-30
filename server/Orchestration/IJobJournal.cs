using Vhs.Api.Domain;

namespace Vhs.Api.Orchestration;

/// <summary>
/// Append-only audit sink. Every IR command, every observation that did or did not
/// confirm it, every detector edge and every retry goes here — this log is how a
/// job's outcome is explained after the fact.
/// </summary>
public interface IJobJournal
{
    Task RecordAsync(int jobId, CaptureEventKind kind, string detail, CancellationToken ct = default);
}

/// <summary>Publishes live state to connected UIs.</summary>
public interface ICaptureStatusPublisher
{
    CaptureStatus Current { get; }

    Task PublishAsync(CaptureStatus status, CancellationToken ct = default);

    /// <summary>Applies a partial change to the current snapshot and publishes it.</summary>
    Task MutateAsync(Func<CaptureStatus, CaptureStatus> change, CancellationToken ct = default);
}

/// <summary>
/// A transition exhausted its retries. The runner responds with the escalation the
/// build plan specifies: cut mains, wait, restore, retry the whole tape once, then
/// halt the queue (§5).
/// </summary>
public sealed class DeckUnresponsiveException : Exception
{
    public string Step { get; }

    public DeckUnresponsiveException(string step, string message) : base(message) => Step = step;
}
