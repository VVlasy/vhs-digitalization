using Microsoft.AspNetCore.SignalR;
using Vhs.Api.Data;
using Vhs.Api.Domain;
using Vhs.Api.Hubs;

namespace Vhs.Api.Orchestration;

/// <summary>
/// Writes audit entries to the database and mirrors them to connected UIs.
///
/// Journalling must never be able to fail a capture: a database hiccup three hours
/// into a tape would otherwise throw away the tape. Failures here are logged and
/// swallowed deliberately.
/// </summary>
public sealed class JobJournal : IJobJournal
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IHubContext<CaptureHub> _hub;
    private readonly TimeProvider _time;
    private readonly ILogger<JobJournal> _log;

    public JobJournal(
        IServiceScopeFactory scopes,
        IHubContext<CaptureHub> hub,
        TimeProvider time,
        ILogger<JobJournal> log)
    {
        _scopes = scopes;
        _hub = hub;
        _time = time;
        _log = log;
    }

    public async Task RecordAsync(
        int jobId, CaptureEventKind kind, string detail, CancellationToken ct = default)
    {
        var entry = new CaptureEvent
        {
            JobId = jobId,
            Kind = kind,
            Timestamp = _time.GetUtcNow(),
            // The column is capped; ffmpeg can emit very long lines.
            Detail = detail.Length > 4000 ? detail[..4000] : detail,
        };

        _log.LogDebug("Job {JobId} [{Kind}] {Detail}", jobId, kind, entry.Detail);

        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<VhsDbContext>();
            db.CaptureEvents.Add(entry);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not persist audit entry for job {JobId}", jobId);
        }

        try
        {
            await _hub.Clients.All.SendAsync(
                "captureEvent",
                new { entry.JobId, Kind = kind.ToString(), entry.Timestamp, entry.Detail },
                ct);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not broadcast audit entry");
        }
    }
}

/// <summary>Holds the live snapshot and pushes it to SignalR clients.</summary>
public sealed class CaptureStatusPublisher : ICaptureStatusPublisher
{
    private readonly IHubContext<CaptureHub> _hub;
    private readonly ILogger<CaptureStatusPublisher> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CaptureStatus Current { get; private set; } = CaptureStatus.Idle;

    public CaptureStatusPublisher(IHubContext<CaptureHub> hub, ILogger<CaptureStatusPublisher> log)
    {
        _hub = hub;
        _log = log;
    }

    public async Task PublishAsync(CaptureStatus status, CancellationToken ct = default)
    {
        Current = status;
        try
        {
            await _hub.Clients.All.SendAsync("status", status, ct);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not broadcast status");
        }
    }

    public async Task MutateAsync(
        Func<CaptureStatus, CaptureStatus> change, CancellationToken ct = default)
    {
        // Progress, detector and deck callbacks all mutate concurrently; without
        // this the read-modify-write races and updates get lost.
        await _gate.WaitAsync(ct);
        try
        {
            await PublishAsync(change(Current), ct);
        }
        finally
        {
            _gate.Release();
        }
    }
}
