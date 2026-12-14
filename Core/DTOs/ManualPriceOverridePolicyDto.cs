using System.Collections.Generic;

namespace Core.DTOs;

public sealed class ManualPriceOverridePolicyDto
{
    public List<string> AllowedRoles { get; set; } = new() { "Admin", "Manager" };
    public bool CanDirectOverrideManualPrice { get; set; }
}

public sealed class UpdateManualPriceOverridePolicyRequest
{
    public List<string> AllowedRoles { get; set; } = new();
}
