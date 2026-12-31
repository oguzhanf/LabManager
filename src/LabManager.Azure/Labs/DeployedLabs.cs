using System.Text.Json;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;

namespace LabManager.Azure.Labs;

/// <summary>A lab that this computer deployed to Azure.</summary>
/// <param name="LabId">See <see cref="AzureTags.Lab"/>.</param>
public sealed record DeployedLab(string LabId, string SubscriptionId, string ResourceGroup, DateTimeOffset DeployedAt)
{
    public bool Is(string labId, string groupId) => ArmId.Same(LabId, labId) && ArmId.Same(ArmId.Group(SubscriptionId, ResourceGroup), groupId);
}

/// <summary>
/// The labs that this computer deployed to Azure, in a file that only administrators can change. The tags of a resource group
/// say the same, but whoever may set tags can copy them to the group of somebody else. So they are no proof alone.
/// </summary>
public sealed class DeployedLabs(IProtectedFile file, TimeProvider? clock = null)
{
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(10);

    /// <summary>A job creates the resource group some time after its lab was written down.</summary>
    private static readonly TimeSpan UntilTheGroupIsThere = TimeSpan.FromHours(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Writes down the lab of a job that can create its resource group. Has to be done before the job starts.</summary>
    /// <exception cref="InvalidOperationException">Somebody else could have changed the file. The job must not start then.</exception>
    public async Task AddAsync(AzureLabJob job, CancellationToken cancellationToken = default)
    {
        if (job.Command is not ("DeployAzureLab" or "InstallAzureLab") || job.Parameters["labId"] is not string { Length: > 0 } labId) return;
        var lab = new DeployedLab(labId, (string)job.Parameters["subscriptionId"]!, (string)job.Parameters["resourceGroup"]!, _clock.GetUtcNow());

        using var alone = await file.LockAsync(LongestWait, cancellationToken);
        IReadOnlyList<DeployedLab> known;
        try { known = Read(); }
        catch (JsonException) { known = []; } // It is damaged. What is left of the labs in it can only be deleted in the portal.
        Write([.. known.Where(l => !l.Is(lab.LabId, ArmId.Group(lab.SubscriptionId, lab.ResourceGroup))), lab]);
    }

    /// <summary>
    /// The labs that are in the list. Those whose resource group is gone are taken out of it, because somebody else can have a
    /// group of that name later.
    /// </summary>
    /// <exception cref="InvalidOperationException">Somebody else could have changed the file. A <see cref="JsonException"/> when it is damaged.</exception>
    public async Task<IReadOnlyList<DeployedLab>> GetAsync(AzureInventory azure, CancellationToken cancellationToken = default)
    {
        bool IsGone(DeployedLab lab) => ArmId.Same(lab.SubscriptionId, azure.SubscriptionId) && azure.ReadAt - lab.DeployedAt > UntilTheGroupIsThere
            && !azure.Groups.Any(g => lab.Is(g.Tags.GetValueOrDefault(AzureTags.Lab, ""), g.Id));

        var known = Read();
        if (!known.Any(IsGone)) return known;

        using var alone = await file.LockAsync(LongestWait, cancellationToken);
        known = [.. Read().Where(l => !IsGone(l))];
        Write(known);
        return known;
    }

    private IReadOnlyList<DeployedLab> Read() => file.Read() is { } content ? JsonSerializer.Deserialize<List<DeployedLab>>(content) ?? [] : [];

    private void Write(IReadOnlyList<DeployedLab> all) => file.Write(JsonSerializer.SerializeToUtf8Bytes(all));
}
