using System.ComponentModel.DataAnnotations;

namespace CloudSwitch.Persistence;

public sealed class HealthObservationOptions
{
    [Range(1, 100)]
    public int FreshnessMultiplier { get; set; } = 3;
}
