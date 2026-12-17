namespace RemoteView.Host;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        var startedAtWindows = args.Contains("--startup", StringComparer.OrdinalIgnoreCase) ||
            StartupManager.HasLegacyStartupEntry();
        using var mutex = new Mutex(
            initiallyOwned: true,
            name: @"Global\RemoteView.Host",
            createdNew: out var createdNew);
        if (!createdNew)
        {
            return;
        }

        ApplicationConfiguration.Initialize();
        try
        {
            Application.Run(new MainForm(startedAtWindows));
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}
