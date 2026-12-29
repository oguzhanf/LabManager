using LabManager.App.Services;
using LabManager.Automation;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LabManager.App;

public static class Program
{
    /// <summary>
    /// Runs a plan job when the command line asks for one, and the app otherwise. A plan job has no window: it
    /// must finish before any XAML is started.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (PlanJobArguments.TryParse(args, out var job))
                return PlanJobRunner.RunAsync(job, AppServices.PlanExecutors).GetAwaiter().GetResult();
        }
        catch (ArgumentException ex)
        {
            // Only someone typing the command by hand gets here.
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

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
