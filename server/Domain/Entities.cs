using System.ComponentModel.DataAnnotations;

namespace Vhs.Api.Domain;

/// <summary>A physical cassette in the inventory.</summary>
public class Tape
{
    public int Id { get; set; }

    [MaxLength(200)]
    public string Label { get; set; } = "";

    /// <summary>Free-text grouping, used by <see cref="DestinationProfile.PathTemplate"/>.</summary>
    [MaxLength(200)]
    public string Collection { get; set; } = "";

    [MaxLength(4000)]
    public string Notes { get; set; } = "";

    /// <summary>
    /// Operator's estimate, in minutes. Advisory only — it never shortens the
    /// capture. The hard backstop in <c>CaptureOptions.MaxCaptureMinutes</c> is
    /// what actually terminates a runaway job.
    /// </summary>
    public int ExpectedRuntimeMin { get; set; } = 180;

    public TapeStatus Status { get; set; } = TapeStatus.Registered;

    [MaxLength(200)]
    public string SourceDeck { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<Job> Jobs { get; set; } = new();
}

/// <summary>One capture run of one tape. A tape may have several (retries).</summary>
public class Job
{
    public int Id { get; set; }

    public int TapeId { get; set; }
    public Tape? Tape { get; set; }

    public int DestinationProfileId { get; set; }
    public DestinationProfile? DestinationProfile { get; set; }

    public JobState State { get; set; } = JobState.Idle;

    /// <summary>Position in the queue; lower runs first. Ties break by <see cref="Id"/>.</summary>
    public int QueuePosition { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }

    public EndReason EndReason { get; set; } = EndReason.None;

    /// <summary>Frames ffmpeg reported as dropped. Non-zero is a quality signal, not a failure.</summary>
    public int DroppedFrames { get; set; }

    /// <summary>Frames ffmpeg duplicated to hold sync — the classic no-TBC symptom.</summary>
    public int DuplicatedFrames { get; set; }

    public long FrameCount { get; set; }

    [MaxLength(1000)]
    public string? MasterPath { get; set; }

    [MaxLength(1000)]
    public string? DerivativePath { get; set; }

    /// <summary>
    /// MD5 over the framemd5 sidecar. A master is only considered filed once
    /// this is set and re-verified at the destination (non-negotiable §10).
    /// </summary>
    [MaxLength(64)]
    public string? MasterChecksum { get; set; }

    [MaxLength(1000)]
    public string? FrameMd5Path { get; set; }

    /// <summary>
    /// How many whole-tape retries this job has consumed. The queue halts rather
    /// than burning through tapes badly (§10), so this is capped at 1.
    /// </summary>
    public int TapeRetryCount { get; set; }

    /// <summary>Newline-separated operator-facing warnings; surfaced in the UI.</summary>
    [MaxLength(8000)]
    public string Warnings { get; set; } = "";

    public List<CaptureEvent> Events { get; set; } = new();

    public bool NeedsReview =>
        EndReason is EndReason.SuspectedEnd or EndReason.TimeoutTerminated
        || DroppedFrames > 0
        || Warnings.Length > 0;

    public void AddWarning(string warning)
    {
        if (string.IsNullOrWhiteSpace(warning)) return;
        Warnings = Warnings.Length == 0 ? warning : Warnings + "\n" + warning;
    }

    public IReadOnlyList<string> WarningList() =>
        Warnings.Length == 0
            ? Array.Empty<string>()
            : Warnings.Split('\n', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>Where masters and derivatives are filed, and with which ffmpeg args.</summary>
public class DestinationProfile
{
    public int Id { get; set; }

    [MaxLength(200)]
    public string Name { get; set; } = "";

    /// <summary>Final home for masters — a mounted TrueNAS share in production.</summary>
    [MaxLength(1000)]
    public string RootPath { get; set; } = "";

    /// <summary>
    /// Tokens: {Collection} {TapeId} {Label} {Date} {Time} {JobId}.
    /// e.g. <c>{Collection}/{TapeId}_{Date}_{Label}.mkv</c>
    /// </summary>
    [MaxLength(500)]
    public string PathTemplate { get; set; } = "{Collection}/{TapeId}_{Date}_{Label}.mkv";

    [MaxLength(20)]
    public string Container { get; set; } = "mkv";

    /// <summary>
    /// FFV1 v3, intra-only. <c>-g 1</c> defeats long-GOP defaults; <c>-slicecrc 1</c>
    /// gives per-slice checksums so bit rot on the NAS is detectable (§2.2).
    /// </summary>
    [MaxLength(2000)]
    public string MasterCodecArgs { get; set; } =
        "-c:v ffv1 -level 3 -g 1 -slices 24 -slicecrc 1 -c:a flac";

    /// <summary>
    /// Deinterlacing happens here and only here — never at capture time (§2.2).
    /// </summary>
    [MaxLength(2000)]
    public string DerivativeCodecArgs { get; set; } =
        "-c:v libsvtav1 -crf 30 -preset 6 -vf bwdif=mode=send_field -c:a libopus";

    public bool KeepMaster { get; set; } = true;

    /// <summary>When false, the AV1 derivative step is skipped entirely.</summary>
    public bool MakeDerivative { get; set; } = true;
}

/// <summary>Append-only audit log. Never updated, never deleted.</summary>
public class CaptureEvent
{
    public long Id { get; set; }

    public int JobId { get; set; }
    public Job? Job { get; set; }

    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    public CaptureEventKind Kind { get; set; }

    [MaxLength(4000)]
    public string Detail { get; set; } = "";
}
