using Microsoft.EntityFrameworkCore;
using Vhs.Api.Capture;
using Vhs.Api.Data;
using Vhs.Api.Deck;
using Vhs.Api.Domain;
using Vhs.Api.Dtos;
using Vhs.Api.Orchestration;

namespace Vhs.Api.Endpoints;

/// <summary>Queue management, live status, the audit log, and the manual override panel.</summary>
public static class OperationsEndpoints
{
    public static void MapOperations(this IEndpointRouteBuilder app)
    {
        // ------------------------------------------------------------- jobs

        var jobs = app.MapGroup("/api/jobs");

        jobs.MapGet("/", async (VhsDbContext db, string? state) =>
        {
            var query = db.Jobs.Include(j => j.Tape).Include(j => j.DestinationProfile).AsQueryable();

            if (!string.IsNullOrWhiteSpace(state) && Enum.TryParse<JobState>(state, true, out var parsed))
                query = query.Where(j => j.State == parsed);

            var result = await query
                .OrderBy(j => j.State == JobState.Idle ? 0 : 1)
                .ThenBy(j => j.QueuePosition)
                .ThenByDescending(j => j.Id)
                .Take(500)
                .ToListAsync();

            return Results.Ok(result.Select(JobDto.From));
        });

        jobs.MapGet("/{id:int}", async (int id, VhsDbContext db) =>
        {
            var job = await db.Jobs
                .Include(j => j.Tape).Include(j => j.DestinationProfile)
                .FirstOrDefaultAsync(j => j.Id == id);

            return job is null ? Results.NotFound() : Results.Ok(JobDto.From(job));
        });

        jobs.MapGet("/{id:int}/events", async (int id, VhsDbContext db, int? take) =>
        {
            var events = await db.CaptureEvents
                .Where(e => e.JobId == id)
                .OrderByDescending(e => e.Id)
                .Take(Math.Clamp(take ?? 300, 1, 2000))
                .ToListAsync();

            return Results.Ok(events.Select(CaptureEventDto.From));
        });

        jobs.MapPost("/", async (EnqueueInput input, VhsDbContext db, CaptureQueueService queue) =>
        {
            var tape = await db.Tapes.FindAsync(input.TapeId);
            if (tape is null) return Results.NotFound(new { error = "No such tape." });

            var profile = input.DestinationProfileId is { } pid
                ? await db.DestinationProfiles.FindAsync(pid)
                : await db.DestinationProfiles.OrderBy(p => p.Id).FirstOrDefaultAsync();

            if (profile is null)
                return Results.BadRequest(new { error = "No destination profile exists." });

            var tail = await db.Jobs.MaxAsync(j => (int?)j.QueuePosition) ?? 0;

            var job = new Job
            {
                TapeId = tape.Id,
                DestinationProfileId = profile.Id,
                State = JobState.Idle,
                QueuePosition = tail + 1,
            };

            db.Jobs.Add(job);
            tape.Status = TapeStatus.Queued;
            await db.SaveChangesAsync();

            queue.Wake();
            return Results.Created($"/api/jobs/{job.Id}", JobDto.From(job));
        });

        jobs.MapDelete("/{id:int}", async (int id, VhsDbContext db, IQueueController queue) =>
        {
            var job = await db.Jobs.Include(j => j.Tape).FirstOrDefaultAsync(j => j.Id == id);
            if (job is null) return Results.NotFound();

            // A running job is stopped through /api/capture/abort, which unwinds
            // the deck properly. Deleting the row underneath it would not.
            if (job.Id == queue.CurrentJobId)
                return Results.BadRequest(new
                {
                    error = "This job is running. Abort it first.",
                });

            if (job.State != JobState.Idle)
                return Results.BadRequest(new { error = "Only queued jobs can be removed." });

            if (job.Tape is not null) job.Tape.Status = TapeStatus.Registered;
            db.Jobs.Remove(job);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        jobs.MapPost("/{id:int}/position", async (int id, int position, VhsDbContext db, CaptureQueueService queue) =>
        {
            var job = await db.Jobs.FindAsync(id);
            if (job is null) return Results.NotFound();
            if (job.State != JobState.Idle)
                return Results.BadRequest(new { error = "Only queued jobs can be reordered." });

            job.QueuePosition = position;
            await db.SaveChangesAsync();
            queue.Wake();
            return Results.Ok(JobDto.From(job));
        });

        // ------------------------------------------------------------- status

        app.MapGet("/api/status", (ICaptureStatusPublisher status) => Results.Ok(status.Current));

        app.MapGet("/api/health", async (VhsDbContext db, IDeckController deck, CancellationToken ct) =>
        {
            var dbOk = await db.Database.CanConnectAsync(ct);
            var deckOk = await deck.IsHealthyAsync(ct);

            // The app is "up" for the ingress as long as it serves; deck reachability
            // is reported but does not fail the probe, or a deck powered off between
            // batches would restart the container in a loop.
            return Results.Ok(new { status = dbOk ? "ok" : "degraded", database = dbOk, deck = deckOk });
        });

        // ------------------------------------------------------------- queue control

        var queueGroup = app.MapGroup("/api/queue");

        queueGroup.MapGet("/", (IQueueController queue) =>
            Results.Ok(new { queue.IsHalted, queue.HaltReason, queue.CurrentJobId }));

        queueGroup.MapPost("/halt", async (HaltInput input, IQueueController queue) =>
        {
            await queue.HaltAsync(string.IsNullOrWhiteSpace(input.Reason)
                ? "Halted by the operator."
                : input.Reason);
            return Results.Ok(new { queue.IsHalted, queue.HaltReason });
        });

        queueGroup.MapPost("/resume", async (IQueueController queue) =>
        {
            await queue.ResumeAsync();
            return Results.Ok(new { queue.IsHalted });
        });

        // ------------------------------------------------------------- capture control

        var capture = app.MapGroup("/api/capture");

        capture.MapPost("/force-end", (IQueueController queue) =>
        {
            if (queue.CurrentJobId is null) return Results.BadRequest(new { error = "No capture is running." });
            queue.ForceEndCapture();
            return Results.Ok(new { forced = true });
        });

        capture.MapPost("/abort", (IQueueController queue) =>
        {
            if (queue.CurrentJobId is null) return Results.BadRequest(new { error = "No capture is running." });
            queue.AbortCurrent();
            return Results.Ok(new { aborted = true });
        });

        // ------------------------------------------------------------- capture inputs

        capture.MapGet("/inputs", async (CaptureInputService inputs, CancellationToken ct) =>
            Results.Ok(await inputs.ListAsync(ct)));

        capture.MapPost("/inputs/{index:int}", async (
            int index,
            CaptureInputService inputs,
            IQueueController queue,
            CancellationToken ct) =>
        {
            // Switching mid-capture would change the source underneath the master
            // being written, and V4L2 would refuse anyway.
            if (queue.CurrentJobId is not null)
                return Results.BadRequest(new
                {
                    error = "A capture is running. Switching the input would change the source " +
                            "underneath the master being written.",
                });

            var available = await inputs.ListAsync(ct);
            if (available.Count > 0 && available.All(i => i.Index != index))
                return Results.BadRequest(new
                {
                    error = $"The capture device has no input {index}.",
                    available = available.Select(i => new { i.Index, i.Name }),
                });

            try
            {
                return Results.Ok(await inputs.SelectAsync(index, ct));
            }
            catch (CaptureToolException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // ------------------------------------------------------------- manual override

        var deckGroup = app.MapGroup("/api/deck");

        deckGroup.MapGet("/", async (IDeckController deck, CancellationToken ct) =>
            Results.Ok(new { state = (await deck.ObserveAsync(ct)).ToString() }));

        // Raw transport buttons for the override panel. Deliberately unguarded by
        // queue state: the operator needs these most when something has gone wrong
        // and the state machine is not driving the deck.
        deckGroup.MapPost("/{command}", async (
            string command, IDeckController deck, IJobJournal journal,
            IQueueController queue, CancellationToken ct) =>
        {
            if (!Enum.TryParse<TransportCommand>(command, true, out var parsed))
                return Results.BadRequest(new
                {
                    error = $"Unknown command '{command}'.",
                    valid = Enum.GetNames<TransportCommand>(),
                });

            await deck.SendAsync(parsed, ct);

            if (queue.CurrentJobId is { } jobId)
                await journal.RecordAsync(jobId, CaptureEventKind.ManualCommand,
                    $"Operator sent {parsed} from the override panel", ct);

            // Report what the deck actually does, rather than echoing the command
            // back as if it had landed.
            await Task.Delay(TimeSpan.FromMilliseconds(1500), ct);
            var observed = await deck.ObserveAsync(ct);

            return Results.Ok(new { sent = parsed.ToString(), observed = observed.ToString() });
        });

        deckGroup.MapPost("/mains/{state}", async (
            string state, IDeckController deck, CancellationToken ct) =>
        {
            var on = state.Equals("on", StringComparison.OrdinalIgnoreCase);
            await deck.SetMainsAsync(on, ct);
            return Results.Ok(new { mains = on ? "on" : "off" });
        });
    }
}
