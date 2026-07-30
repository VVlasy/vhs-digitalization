using Microsoft.EntityFrameworkCore;
using Vhs.Api.Data;
using Vhs.Api.Domain;
using Vhs.Api.Dtos;

namespace Vhs.Api.Endpoints;

/// <summary>Tape inventory and destination profile CRUD.</summary>
public static class InventoryEndpoints
{
    public static void MapInventory(this IEndpointRouteBuilder app)
    {
        var tapes = app.MapGroup("/api/tapes");

        tapes.MapGet("/", async (VhsDbContext db) =>
            Results.Ok((await db.Tapes
                    .Include(t => t.Jobs)
                    .OrderByDescending(t => t.Id)
                    .ToListAsync())
                .Select(TapeDto.From)));

        tapes.MapGet("/{id:int}", async (int id, VhsDbContext db) =>
        {
            var tape = await db.Tapes.Include(t => t.Jobs).FirstOrDefaultAsync(t => t.Id == id);
            return tape is null ? Results.NotFound() : Results.Ok(TapeDto.From(tape));
        });

        tapes.MapPost("/", async (TapeInput input, VhsDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(input.Label))
                return Results.BadRequest(new { error = "Label is required." });

            var tape = new Tape
            {
                Label = input.Label.Trim(),
                Collection = input.Collection.Trim(),
                Notes = input.Notes,
                ExpectedRuntimeMin = Math.Clamp(input.ExpectedRuntimeMin, 1, 600),
                SourceDeck = input.SourceDeck.Trim(),
            };

            db.Tapes.Add(tape);
            await db.SaveChangesAsync();
            return Results.Created($"/api/tapes/{tape.Id}", TapeDto.From(tape));
        });

        tapes.MapPut("/{id:int}", async (int id, TapeInput input, VhsDbContext db) =>
        {
            var tape = await db.Tapes.Include(t => t.Jobs).FirstOrDefaultAsync(t => t.Id == id);
            if (tape is null) return Results.NotFound();

            tape.Label = input.Label.Trim();
            tape.Collection = input.Collection.Trim();
            tape.Notes = input.Notes;
            tape.ExpectedRuntimeMin = Math.Clamp(input.ExpectedRuntimeMin, 1, 600);
            tape.SourceDeck = input.SourceDeck.Trim();

            if (input.Status is not null && Enum.TryParse<TapeStatus>(input.Status, out var status))
                tape.Status = status;

            await db.SaveChangesAsync();
            return Results.Ok(TapeDto.From(tape));
        });

        tapes.MapDelete("/{id:int}", async (int id, VhsDbContext db) =>
        {
            var tape = await db.Tapes.Include(t => t.Jobs).FirstOrDefaultAsync(t => t.Id == id);
            if (tape is null) return Results.NotFound();

            // Deleting a tape cascades to its jobs, and with them the record of
            // where the masters were filed. Refuse while any capture exists.
            if (tape.Jobs.Count > 0)
                return Results.BadRequest(new
                {
                    error = "This tape has capture jobs. Retire it instead of deleting it, " +
                            "so the record of where its masters were filed survives.",
                });

            db.Tapes.Remove(tape);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        var profiles = app.MapGroup("/api/profiles");

        profiles.MapGet("/", async (VhsDbContext db) =>
            Results.Ok((await db.DestinationProfiles.OrderBy(p => p.Id).ToListAsync())
                .Select(ProfileDto.From)));

        profiles.MapPost("/", async (ProfileInput input, VhsDbContext db) =>
        {
            var profile = new DestinationProfile
            {
                Name = input.Name.Trim(),
                RootPath = input.RootPath.Trim(),
                PathTemplate = input.PathTemplate.Trim(),
                Container = input.Container.Trim(),
                KeepMaster = input.KeepMaster,
                MakeDerivative = input.MakeDerivative,
            };
            if (!string.IsNullOrWhiteSpace(input.MasterCodecArgs))
                profile.MasterCodecArgs = input.MasterCodecArgs;
            if (!string.IsNullOrWhiteSpace(input.DerivativeCodecArgs))
                profile.DerivativeCodecArgs = input.DerivativeCodecArgs;

            db.DestinationProfiles.Add(profile);
            await db.SaveChangesAsync();
            return Results.Created($"/api/profiles/{profile.Id}", ProfileDto.From(profile));
        });

        profiles.MapPut("/{id:int}", async (int id, ProfileInput input, VhsDbContext db) =>
        {
            var profile = await db.DestinationProfiles.FindAsync(id);
            if (profile is null) return Results.NotFound();

            profile.Name = input.Name.Trim();
            profile.RootPath = input.RootPath.Trim();
            profile.PathTemplate = input.PathTemplate.Trim();
            profile.Container = input.Container.Trim();
            profile.KeepMaster = input.KeepMaster;
            profile.MakeDerivative = input.MakeDerivative;
            if (!string.IsNullOrWhiteSpace(input.MasterCodecArgs))
                profile.MasterCodecArgs = input.MasterCodecArgs;
            if (!string.IsNullOrWhiteSpace(input.DerivativeCodecArgs))
                profile.DerivativeCodecArgs = input.DerivativeCodecArgs;

            await db.SaveChangesAsync();
            return Results.Ok(ProfileDto.From(profile));
        });
    }
}
