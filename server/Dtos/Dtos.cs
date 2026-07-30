using Vhs.Api.Domain;

namespace Vhs.Api.Dtos;

public record TapeDto(
    int Id, string Label, string Collection, string Notes,
    int ExpectedRuntimeMin, string Status, string SourceDeck,
    DateTimeOffset CreatedAt, int JobCount)
{
    public static TapeDto From(Tape t) => new(
        t.Id, t.Label, t.Collection, t.Notes, t.ExpectedRuntimeMin,
        t.Status.ToString(), t.SourceDeck, t.CreatedAt, t.Jobs.Count);
}

public record TapeInput(
    string Label, string Collection = "", string Notes = "",
    int ExpectedRuntimeMin = 180, string SourceDeck = "", string? Status = null);

public record JobDto(
    int Id, int TapeId, string TapeLabel, int DestinationProfileId, string DestinationName,
    string State, string EndReason, int QueuePosition,
    DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? EndedAt,
    long FrameCount, int DroppedFrames, int DuplicatedFrames,
    string? MasterPath, string? DerivativePath, string? MasterChecksum,
    int TapeRetryCount, bool NeedsReview, IReadOnlyList<string> Warnings)
{
    public static JobDto From(Job j) => new(
        j.Id, j.TapeId, j.Tape?.Label ?? "", j.DestinationProfileId,
        j.DestinationProfile?.Name ?? "", j.State.ToString(), j.EndReason.ToString(),
        j.QueuePosition, j.CreatedAt, j.StartedAt, j.EndedAt,
        j.FrameCount, j.DroppedFrames, j.DuplicatedFrames,
        j.MasterPath, j.DerivativePath, j.MasterChecksum,
        j.TapeRetryCount, j.NeedsReview, j.WarningList());
}

public record EnqueueInput(int TapeId, int? DestinationProfileId = null);

public record ProfileDto(
    int Id, string Name, string RootPath, string PathTemplate, string Container,
    string MasterCodecArgs, string DerivativeCodecArgs, bool KeepMaster, bool MakeDerivative)
{
    public static ProfileDto From(DestinationProfile p) => new(
        p.Id, p.Name, p.RootPath, p.PathTemplate, p.Container,
        p.MasterCodecArgs, p.DerivativeCodecArgs, p.KeepMaster, p.MakeDerivative);
}

public record ProfileInput(
    string Name, string RootPath, string PathTemplate, string Container = "mkv",
    string? MasterCodecArgs = null, string? DerivativeCodecArgs = null,
    bool KeepMaster = true, bool MakeDerivative = true);

public record CaptureEventDto(long Id, DateTimeOffset Timestamp, string Kind, string Detail)
{
    public static CaptureEventDto From(CaptureEvent e) =>
        new(e.Id, e.Timestamp, e.Kind.ToString(), e.Detail);
}

public record HaltInput(string Reason);
