namespace LabManager.Azure;

/// <summary>Tags that say whose an Azure resource is.</summary>
public static class AzureTags
{
    /// <summary>AutomatedLab's own, on nearly everything it creates: the name of the lab.</summary>
    public const string AutomatedLab = "AutomatedLab";

    /// <summary>On the resource group of a lab: the ID Lab Manager gave the lab. Two labs can share a name, but not this.</summary>
    public const string Lab = "lab-manager-lab";

    /// <summary>On the resource group of a lab: the installation of Lab Manager that deployed it.</summary>
    public const string Host = "lab-manager-host";

    /// <summary>On everything a hybrid link created. Only the page of the links changes or deletes it.</summary>
    public const string Link = "lab-manager-link";
}
