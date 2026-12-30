using LabManager.Core.Models;

namespace LabManager.Core.Inventory;

/// <summary>Where labs and machines are, in words.</summary>
public static class Places
{
    /// <summary>"on this host" or "in Azure".</summary>
    public static string Of(LabPlatform platform) => platform switch
    {
        LabPlatform.HyperV => "on this host",
        LabPlatform.Azure => "in Azure",
        _ => "on its platform",
    };

    /// <summary>
    /// Why Lab Manager does not start, change or remove a lab as a whole. Null for a lab that is completely on this host
    /// or completely in Azure, and for one whose definition cannot be read or trusted: its health says that.
    /// </summary>
    public static string? WhyNotManaged(Lab lab)
    {
        if (lab.IsHyperVOnly || lab.IsAzureOnly || (lab.ParseError ?? lab.TrustProblem) is not null) return null;

        var platforms = lab.Machines.Select(m => m.Platform).Concat(lab.Networks.Select(n => n.Platform)).Append(lab.Platform).ToHashSet();
        if (lab.Azure is not null) platforms.Add(LabPlatform.Azure);

        return platforms.Contains(LabPlatform.Other) ? "Lab Manager does not start, change or remove labs on this platform."
            : platforms.Count > 1
                ? "This lab uses both this host and Azure. Lab Manager starts, changes and removes only labs that are in one place. The machines of this one can be started and stopped one by one."
            : "The definition does not say completely where in Azure this lab is, so Lab Manager does not start, change or remove it.";
    }
}
