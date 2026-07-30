using Microsoft.EntityFrameworkCore;
using Vhs.Api.Domain;

namespace Vhs.Api.Data;

public class VhsDbContext : DbContext
{
    public VhsDbContext(DbContextOptions<VhsDbContext> options) : base(options) { }

    public DbSet<Tape> Tapes => Set<Tape>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<DestinationProfile> DestinationProfiles => Set<DestinationProfile>();
    public DbSet<CaptureEvent> CaptureEvents => Set<CaptureEvent>();
    public DbSet<Setting> Settings => Set<Setting>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Job>(e =>
        {
            e.HasOne(j => j.Tape)
                .WithMany(t => t.Jobs)
                .HasForeignKey(j => j.TapeId)
                .OnDelete(DeleteBehavior.Cascade);

            // Destinations are referenced by historical jobs; deleting one would
            // orphan the record of where a master was filed.
            e.HasOne(j => j.DestinationProfile)
                .WithMany()
                .HasForeignKey(j => j.DestinationProfileId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(j => j.State);
            e.HasIndex(j => new { j.QueuePosition, j.Id });

            e.Ignore(j => j.NeedsReview);
        });

        b.Entity<CaptureEvent>(e =>
        {
            e.HasOne(c => c.Job)
                .WithMany(j => j.Events)
                .HasForeignKey(c => c.JobId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(c => new { c.JobId, c.Timestamp });
        });

        b.Entity<Tape>().HasIndex(t => t.Status);

        b.Entity<Setting>().HasKey(s => s.Key);
    }
}
