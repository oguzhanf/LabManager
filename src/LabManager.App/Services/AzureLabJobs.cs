using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.Automation;
using LabManager.Azure;
using LabManager.Azure.Labs;
using LabManager.Core.Plans;
using Microsoft.UI.Xaml;

namespace LabManager.App.Services;

/// <summary>Starts the jobs in which AutomatedLab works on a lab in Azure, after the user has reviewed what they do.</summary>
internal static class AzureLabJobs
{
    /// <summary>Whether a job changes something in Azure, with AutomatedLab or without. Links have pages of their own.</summary>
    public static bool IsAzure(JobSnapshot job) => job.Scope.StartsWith("azure", StringComparison.OrdinalIgnoreCase);

    /// <summary>Works out what the job will do, shows it, and starts the job when the user agrees.</summary>
    /// <param name="build">One of the methods of <see cref="AzureLabReviews"/>.</param>
    /// <param name="installationPassword">For a new lab: the password of the administrator on its machines.</param>
    /// <returns>The job id, or null when the user did not start it.</returns>
    public static async Task<string?> ReviewAndStartAsync(
        XamlRoot root, string title, Func<CancellationToken, Task<AzureLabJob>> build, string? installationPassword = null)
    {
        AzureLabJob? job = null;
        return await PlanFlow.ReviewAndApplyAsync(root, title,
            async cancellationToken =>
            {
                job = await build(cancellationToken);
                if (job.Command != "RemoveAzureLab") job = job with { Review = await LabCapabilities.AddBlockersAsync(job.Review, machineFolder: null, cancellationToken) };
                return job.Review;
            },
            review => StartAsync(job!, review.Approval, installationPassword));
    }

    /// <param name="approval">What the user agreed to. It has to fit the review of the job.</param>
    public static async Task<string> StartAsync(
        AzureLabJob job, PlanApproval approval, string? installationPassword = null, CancellationToken cancellationToken = default)
    {
        // It proves later that what is left of the lab can be deleted.
        await AzureFeature.DeployedLabs.AddAsync(job, cancellationToken);

        var parameters = new Dictionary<string, object?>(job.Parameters)
        {
            // The job asks this program for a token whenever it needs one. See AzureTokenCommand.
            ["signIn"] = new Dictionary<string, object?> { ["fileName"] = Environment.ProcessPath, ["arguments"] = new[] { AzureTokenCommand.Switch } },
        };
        if (installationPassword is not null) parameters["installationPassword"] = installationPassword;

        return await App.Automation.StartReviewedJobAsync(job.Command, parameters, job.Review, approval, cancellationToken);
    }
}
