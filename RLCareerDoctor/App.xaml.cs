using System;
using System.Windows;
using RLCareerDoctor.Core;

namespace RLCareerDoctor;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 2 && e.Args[0].Equals(ElevatedBakkesUpdater.CliFlag, StringComparison.Ordinal))
        {
            int exitCode = ElevatedBakkesUpdater.RunElevatedJob(e.Args[1]);
            Shutdown(exitCode);
            return;
        }

        base.OnStartup(e);
    }
}
