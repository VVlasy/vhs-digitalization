using System.ComponentModel.DataAnnotations;

namespace Vhs.Api.Domain;

/// <summary>
/// A persisted operator choice that overrides configuration.
///
/// Used for the handful of settings that describe how the rig is physically
/// wired rather than how it is deployed — which capture input the lead is in,
/// for instance. Those belong with the operator, not in a root-owned config file
/// the application cannot write.
/// </summary>
public class Setting
{
    [MaxLength(100)]
    public string Key { get; set; } = "";

    [MaxLength(1000)]
    public string Value { get; set; } = "";

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
