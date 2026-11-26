using System.Globalization;

namespace WhatRuns;

internal static class Program
{
    internal const string ProductName = "Fabrik's What Runs";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--inspect-process", var pid, var started]
            && int.TryParse(pid, CultureInfo.InvariantCulture, out int processId)
            && long.TryParse(started, CultureInfo.InvariantCulture, out long creationTime))
        {
            return HandleInspection.RunWorker(new ProcessIdentity(processId, creationTime));
        }

        using var instance = new Mutex(false, @"Local\Fabrik.WhatRuns.Instance");
        using var showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Fabrik.WhatRuns.Show");
        bool ownsMutex;
        try
        {
            ownsMutex = instance.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            ownsMutex = true;
        }

        if (!ownsMutex)
        {
            showWindow.Set();
            return 0;
        }

        try
        {
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            ApplicationConfiguration.Initialize();
            using var window = new MainWindow(showWindow);
            Application.Run(window);
            return 0;
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }
}
