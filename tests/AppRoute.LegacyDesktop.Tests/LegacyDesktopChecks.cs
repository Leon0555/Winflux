namespace AppRoute.Desktop;

internal static class LegacyDesktopChecks
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--tray-fake-check"))
            return TrayChecks.Run();
        if (args.Contains("--experimental-fake-check"))
            return ExperimentalChecks.Run();
        if (args.Contains("--daily-test-captures"))
            return DailyTestCaptures.Run(args);
        return 2;
    }
}