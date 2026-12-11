using Microsoft.Win32;

namespace RemoteView.Host;

public sealed class StartupManager
{
    private const string RunKeyPath =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "RemoteView";

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
        return key?.GetValue(ValueName) is string;
    }

    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true)
            ?? throw new InvalidOperationException(
                "Không thể mở khóa khởi động của Windows.");

        if (enabled)
        {
            var command = $"\"{Application.ExecutablePath}\" --startup";
            key.SetValue(ValueName, command, RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, false);
        }
    }
}
