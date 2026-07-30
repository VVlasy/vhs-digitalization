using Microsoft.Extensions.Options;
using Vhs.Api.Capture;
using Vhs.Api.Domain;
using Vhs.Api.Storage;

namespace Vhs.Api.Orchestration;

public sealed record PostResult(
    string MasterPath,
    string? DerivativePath,
    string FrameMd5Path,
    string Checksum,
    IReadOnlyList<string> Warnings);

/// <summary>
/// The POST stage of build plan §5: <c>framemd5 → derivative → move → verify</c>.
///
/// Two rules from §10 are enforced here and nowhere else:
///   * a master is not "filed" until it has a checksum that still matches after
///     the move to the destination;
///   * nothing is ever overwritten — a name collision becomes <c>_002</c> plus a
///     warning, which is handled upstream by <see cref="OutputPathResolver"/>.
///
/// Captures are written to staging first and only moved once verified, so a NAS
/// hiccup mid-tape cannot leave a half-written file sitting in the archive.
/// </summary>
public sealed class PostProcessor
{
    private readonly ICaptureEngine _engine;
    private readonly IJobJournal _journal;
    private readonly ICaptureStatusPublisher _status;
    private readonly CaptureOptions _capture;
    private readonly ILogger<PostProcessor> _log;

    public PostProcessor(
        ICaptureEngine engine,
        IJobJournal journal,
        ICaptureStatusPublisher status,
        IOptions<CaptureOptions> capture,
        ILogger<PostProcessor> log)
    {
        _engine = engine;
        _journal = journal;
        _status = status;
        _capture = capture.Value;
        _log = log;
    }

    public async Task<PostResult> RunAsync(
        Job job,
        DestinationProfile profile,
        string stagedMasterPath,
        string finalMasterPath,
        CancellationToken ct)
    {
        var warnings = new List<string>();

        // ---- 0. sanity: did we actually capture something? ----
        var probe = await _engine.ProbeAsync(stagedMasterPath, ct);
        if (probe is null)
            throw new CaptureToolException(
                $"The captured master at '{stagedMasterPath}' could not be probed — " +
                "it is missing, empty or not a decodable container.");

        if (!probe.Value.IsInterlaced)
            // Not fatal — the file exists and is the only copy of this tape — but it
            // means the archival stream was deinterlaced or lost its field
            // signalling, which the build plan forbids (§10). The operator has to know.
            warnings.Add(
                $"Master reports field_order '{probe.Value.FieldOrder}', not interlaced. " +
                "Check Capture:MasterFieldOrder and that no filter is applied to the master output.");

        await _journal.RecordAsync(job.Id, CaptureEventKind.PostProcess,
            $"Master probed: {probe.Value.Width}x{probe.Value.Height} {probe.Value.VideoCodec}, " +
            $"{probe.Value.Duration:hh\\:mm\\:ss}, {probe.Value.SizeBytes / 1_000_000} MB, " +
            $"field_order={probe.Value.FieldOrder}", ct);

        // ---- 1. framemd5 ----
        await SetActivityAsync("Checksumming the master (framemd5)", ct);
        var stagedSidecar = OutputPathResolver.SiblingPath(stagedMasterPath, "", ".framemd5");
        var checksum = await _engine.WriteFrameMd5Async(stagedMasterPath, stagedSidecar, ct);

        await _journal.RecordAsync(job.Id, CaptureEventKind.Checksum,
            $"framemd5 digest {checksum}", ct);

        // ---- 2. derivative ----
        string? stagedDerivative = null;
        if (profile.MakeDerivative)
        {
            await SetActivityAsync("Encoding the AV1 derivative", ct);
            stagedDerivative = OutputPathResolver.SiblingPath(stagedMasterPath, "_av1", ".mkv");

            try
            {
                await _engine.EncodeDerivativeAsync(
                    profile, stagedMasterPath, stagedDerivative,
                    new Progress<FfmpegProgress>(p => _ = _status.MutateAsync(s => s with { Frames = p.Frame })),
                    ct);

                await _journal.RecordAsync(job.Id, CaptureEventKind.PostProcess,
                    $"Derivative encoded: {stagedDerivative}", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The master is the preservation artefact; the derivative is a
                // convenience copy that can be regenerated at any time. Losing it
                // must not fail a job that captured a tape successfully.
                warnings.Add($"Derivative encode failed (master unaffected): {ex.Message}");
                await _journal.RecordAsync(job.Id, CaptureEventKind.Warning,
                    $"Derivative encode failed: {ex.Message}", ct);
                stagedDerivative = null;
            }
        }

        // ---- 3. move to the destination ----
        await SetActivityAsync("Filing to the destination", ct);
        Directory.CreateDirectory(Path.GetDirectoryName(finalMasterPath)!);

        var finalSidecar = OutputPathResolver.SiblingPath(finalMasterPath, "", ".framemd5");
        MoveNoOverwrite(stagedMasterPath, finalMasterPath);
        MoveNoOverwrite(stagedSidecar, finalSidecar);

        string? finalDerivative = null;
        if (stagedDerivative is not null)
        {
            finalDerivative = OutputPathResolver.SiblingPath(finalMasterPath, "_av1", ".mkv");
            MoveNoOverwrite(stagedDerivative, finalDerivative);
        }

        await _journal.RecordAsync(job.Id, CaptureEventKind.PostProcess,
            $"Filed to {finalMasterPath}", ct);

        // ---- 4. re-verify at the destination ----
        await SetActivityAsync("Re-verifying the filed master", ct);
        var verifySidecar = finalSidecar + ".verify";

        try
        {
            var recomputed = await _engine.WriteFrameMd5Async(finalMasterPath, verifySidecar, ct);

            if (!string.Equals(recomputed, checksum, StringComparison.OrdinalIgnoreCase))
            {
                // The bytes changed between staging and the destination. The file is
                // already in the archive at this point, so it gets renamed rather
                // than left sitting there looking like a good master — and rather
                // than deleted, because it may still be the only copy of this tape.
                var quarantined = Quarantine(finalMasterPath);

                throw new CaptureToolException(
                    $"Checksum mismatch after filing '{finalMasterPath}'. " +
                    $"Expected {checksum}, got {recomputed}. The transfer is corrupt. " +
                    $"The suspect file has been set aside as '{Path.GetFileName(quarantined)}'.");
            }

            await _journal.RecordAsync(job.Id, CaptureEventKind.Checksum,
                $"Re-verified at destination: {recomputed}", ct);
        }
        finally
        {
            TryDelete(verifySidecar);
        }

        if (!profile.KeepMaster)
        {
            // Only ever reachable once the master has been checksummed, filed and
            // re-verified, and only when a derivative actually exists to replace it.
            if (finalDerivative is not null)
            {
                TryDelete(finalMasterPath);
                await _journal.RecordAsync(job.Id, CaptureEventKind.PostProcess,
                    "Master deleted per destination profile (KeepMaster=false)", ct);
                warnings.Add("Master was deleted per the destination profile; only the AV1 derivative remains.");
            }
            else
            {
                warnings.Add("KeepMaster=false was ignored: no derivative exists, so the master is the only copy.");
            }
        }

        return new PostResult(finalMasterPath, finalDerivative, finalSidecar, checksum, warnings);
    }

    /// <summary>
    /// Moves a file, falling back to copy+delete across filesystems (staging and
    /// the NAS share are almost always different mounts). Never overwrites.
    /// </summary>
    internal static void MoveNoOverwrite(string source, string destination)
    {
        if (File.Exists(destination))
            throw new IOException(
                $"Refusing to overwrite existing file '{destination}'. " +
                "This should have been caught by the path resolver.");

        try
        {
            File.Move(source, destination);
        }
        catch (IOException)
        {
            File.Copy(source, destination, overwrite: false);
            File.Delete(source);
        }
    }

    /// <summary>
    /// Renames a file that failed verification so it cannot be mistaken for a good
    /// master, without destroying it — it may be the only copy of a tape that has
    /// already been played once.
    /// </summary>
    internal static string Quarantine(string path)
    {
        var target = path + ".unverified";
        for (var n = 2; File.Exists(target) && n < 100; n++)
            target = $"{path}.unverified{n:D2}";

        try
        {
            File.Move(path, target);
            return target;
        }
        catch
        {
            // If even the rename fails, the caller's exception still surfaces the
            // mismatch — better that than masking it with a second failure.
            return path;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Leftover sidecars are harmless; failing here would be worse.
        }
    }

    private Task SetActivityAsync(string activity, CancellationToken ct)
    {
        _log.LogInformation("Post-processing: {Activity}", activity);
        return _status.MutateAsync(s => s with { State = JobState.Post, Activity = activity }, ct);
    }
}
