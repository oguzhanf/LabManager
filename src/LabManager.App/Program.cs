using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Automation;
using LabManager.Azure;
using LabManager.Core.PowerShell;
using LabManager.Core.Security;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LabManager.App;

public static class Program
{
    /// <summary>
    /// Runs a plan job, or answers a lab job's question for an Azure token or a PowerShell module, when the command line asks
    /// for it, and the app otherwise. The first three have no window: they must finish before any XAML is started.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        ProcessEnvironment.Clean();

        try
        {
            if (PlanJobArguments.TryParse(args, Backend.StateDirectory, out var job))
            {
                // The app has prepared the folder before it started this process.
                WorkProfile.Use(Path.Combine(Backend.StateDirectory, WorkProfile.FolderName));
                return PlanJobRunner.RunAsync(job, AppServices.PlanExecutors).GetAwaiter().GetResult();
            }

            if (AzureTokenCommand.TryParse(args, out var token))
            {
                Console.Out.WriteLine(token.RunAsync(AzureFeature.SignIn, AppServices.Access).GetAwaiter().GetResult());
                return 0;
            }

            if (ModuleCommand.TryParse(args, out var modules))
            {
                Console.Out.WriteLine(modules.RunAsync(Backend.CreateModuleInstaller, AppServices.ModuleSources.Current, AppServices.Access).GetAwaiter().GetResult());
                return 0;
            }
        }
        catch (ArgumentException ex)
        {
            // Only someone typing the command by hand gets here.
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        ProcessEnvironment.DropStandardHandles();

        // What the generated entry point does.
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });

        return 0;
    }
}
