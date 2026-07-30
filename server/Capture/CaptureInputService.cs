using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vhs.Api.Data;
using Vhs.Api.Domain;

namespace Vhs.Api.Capture;

/// <summary>
/// Lists and switches the capture card's inputs.
///
/// Switching is not just a v4l2 call: the idle preview holds the device open, and
/// the driver will not change input underneath a streaming capture. So the monitor
/// is stopped, the input is set, and the monitor comes back on the new input.
/// </summary>
public sealed partial class CaptureInputService
{
    private readonly CaptureOptions _options;
    private readonly CaptureInputState _state;
    private readonly IdlePreviewService _idlePreview;
    private readonly ICaptureEngine _engine;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<CaptureInputService> _log;

    public CaptureInputService(
        IOptions<CaptureOptions> options,
        CaptureInputState state,
        IdlePreviewService idlePreview,
        ICaptureEngine engine,
        IServiceScopeFactory scopes,
        ILogger<CaptureInputService> log)
    {
        _options = options.Value;
        _state = state;
        _idlePreview = idlePreview;
        _engine = engine;
        _scopes = scopes;
        _log = log;
    }

    [GeneratedRegex(@"Input\s*:\s*(?<index>\d+)\s*\n\s*Name\s*:\s*(?<name>.+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InputPattern();

    /// <summary>
    /// Enumerates the device's inputs. Signal status is reported only for the
    /// currently selected one — see <see cref="CaptureInput.HasSignal"/>.
    /// </summary>
    public async Task<IReadOnlyList<CaptureInput>> ListAsync(CancellationToken ct)
    {
        if (_options.Simulate || _options.VideoInputFormat != "v4l2")
            return new[]
            {
                new CaptureInput(0, "Composite1", _state.Current == 0, null),
                new CaptureInput(1, "S-Video", _state.Current == 1, null),
            };

        var result = await ProcessRunner.RunAsync(
            _options.V4l2CtlPath,
            new[] { "-d", _options.VideoDevice, "--list-inputs" },
            ct);

        var parsed = result.Success ? ParseInputs(result.StdOut) : new List<(int Index, string Name)>();
        if (parsed.Count == 0)
        {
            _log.LogWarning("Could not enumerate capture inputs: {Error}", result.StdErr.Trim());
            return Array.Empty<CaptureInput>();
        }

        var current = _state.Current;
        var signal = await _engine.HasSignalAsync(ct);

        return parsed
            .Select(p => new CaptureInput(
                p.Index, p.Name, p.Index == current,
                // Only the active input gets a verdict; the rest are unknown.
                p.Index == current ? signal : null))
            .ToList();
    }

    /// <summary>Switches the device to <paramref name="index"/> and remembers it.</summary>
    public async Task<IReadOnlyList<CaptureInput>> SelectAsync(int index, CancellationToken ct)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));

        _log.LogInformation("Switching capture input to {Index}", index);

        // The monitor owns the device between jobs, and V4L2 refuses to change
        // input while a stream is running. Stop it, switch, then let it come back
        // on the new input.
        await _idlePreview.SuspendAsync(ct);
        try
        {
            if (!_options.Simulate && _options.VideoInputFormat == "v4l2")
            {
                var result = await ProcessRunner.RunAsync(
                    _options.V4l2CtlPath,
                    new[] { "-d", _options.VideoDevice, $"--set-input={index.ToString(CultureInfo.InvariantCulture)}" },
                    ct);

                if (!result.Success)
                    throw new CaptureToolException(
                        $"Could not select input {index} on {_options.VideoDevice}: {result.StdErr.Trim()}");
            }

            _state.Current = index;
            await PersistAsync(index, ct);
        }
        finally
        {
            _idlePreview.Resume();
        }

        // The driver needs a moment on the new input before its sync status means
        // anything, and the monitor has to restart before a picture appears.
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        return await ListAsync(ct);
    }

    /// <summary>Restores the operator's last choice at startup.</summary>
    public async Task LoadPersistedAsync(CancellationToken ct = default)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<VhsDbContext>();

            var stored = await db.Settings
                .FirstOrDefaultAsync(s => s.Key == CaptureInputState.SettingKey, ct);

            if (stored is null) return;

            if (int.TryParse(stored.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            {
                _state.Current = index;
                _log.LogInformation("Restored capture input {Index} from the last operator choice", index);
            }
        }
        catch (Exception ex)
        {
            // Falling back to the configured default is fine; failing to start is not.
            _log.LogWarning(ex, "Could not restore the persisted capture input");
        }
    }

    private async Task PersistAsync(int index, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VhsDbContext>();

        var stored = await db.Settings
            .FirstOrDefaultAsync(s => s.Key == CaptureInputState.SettingKey, ct);

        if (stored is null)
            db.Settings.Add(new Setting
            {
                Key = CaptureInputState.SettingKey,
                Value = index.ToString(CultureInfo.InvariantCulture),
            });
        else
        {
            stored.Value = index.ToString(CultureInfo.InvariantCulture);
            stored.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Pulls index/name pairs out of <c>v4l2-ctl --list-inputs</c>. The Status
    /// lines are deliberately ignored: they are only meaningful for the selected
    /// input, and reporting them per-input would tell the operator that whichever
    /// input they are not using is the one with a signal.
    /// </summary>
    internal static List<(int Index, string Name)> ParseInputs(string output)
    {
        var inputs = new List<(int, string)>();
        if (string.IsNullOrWhiteSpace(output)) return inputs;

        foreach (Match m in InputPattern().Matches(output.Replace("\r\n", "\n")))
        {
            if (!int.TryParse(m.Groups["index"].Value, out var index)) continue;

            var name = m.Groups["name"].Value.Trim();
            if (name.Length > 0) inputs.Add((index, name));
        }

        return inputs;
    }
}
