namespace RemoteView.Host;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(
            initiallyOwned: true,
            name: @"Global\RemoteView.Host",
            createdNew: out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "RemoteView Host đang chạy rồi.",
                "RemoteView Host",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        try
        {
            Application.Run(new MainForm());
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}
