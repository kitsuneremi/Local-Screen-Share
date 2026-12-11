using System.Diagnostics;
using System.Net.Sockets;

namespace RemoteView.Host;

public sealed class MainForm : Form
{
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu = new();
    private readonly VirtualMonitorManager _virtualMonitor = new();
    private readonly DiscoveryBroadcaster _discoveryBroadcaster = new();
    private readonly ScreenStreamer _screenStreamer;
    private ConfigListener? _configListener;
    private bool _driverInstallAttempted;
    private bool _driverInstallInProgress;
    private readonly SemaphoreSlim _configGate = new(1, 1);

    public MainForm()
    {
        _screenStreamer = new ScreenStreamer(message =>
            BeginInvoke(() => AppendLog(message)));
        Text = "RemoteView - Windows Host";
        Width = 760;
        Height = 420;
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Minimized;
        ShowInTaskbar = false;

        _trayMenu.Items.Add("Thoát", null, (_, _) => Close());
        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "RemoteView Windows Host",
            Visible = true,
            ContextMenuStrip = _trayMenu
        };
        Load += (_, _) =>
        {
            Hide();
            StartNetworkServices();
        };
        FormClosing += (_, _) =>
        {
            StopAll();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayMenu.Dispose();
        };
    }

    private void StartNetworkServices()
    {
        _discoveryBroadcaster.Start();
        try
        {
            _screenStreamer.Start();
        }
        catch (SocketException ex)
        {
            AppendLog(ex.Message);
        }
        _configListener = new ConfigListener(
            (width, height, fps) => BeginInvoke(() => ApplyConfig(width, height, fps)),
            () => BeginInvoke(DisconnectVirtualMonitor));
        try
        {
            _configListener.Start();
        }
        catch (Exception ex)
        {
            AppendLog(ex.Message);
        }
        AppendLog("Đang tìm Android trên mạng LAN...");
    }

    private void ApplyConfig(int width, int height, int fps)
    {
        _screenStreamer.Configure(fps);
        _ = Task.Run(async () =>
        {
            await _configGate.WaitAsync();
            try
            {
                _virtualMonitor.Configure(width, height, fps);
                BeginInvoke(() =>
                    AppendLog($"Đã áp dụng virtual display {width}x{height} @ {fps}Hz."));
            }

            catch (Exception ex)
            {
                BeginInvoke(() =>
                {
                    AppendLog(ex.Message);
                    InstallDriver(width, height, fps);
                });
            }
            finally
            {
                _configGate.Release();
            }
        });
    }

    private void DisconnectVirtualMonitor()
    {
        _ = Task.Run(async () =>
        {
            await _configGate.WaitAsync();
            try
            {
                _virtualMonitor.Disconnect();
                BeginInvoke(() => AppendLog("Đã ngắt virtual display."));
            }
            catch (Exception ex)
            {
                BeginInvoke(() => AppendLog(ex.Message));
            }
            finally
            {
                _configGate.Release();
            }
        });
    }

    private void StopAll()
    {
        _configListener?.Stop();
        _discoveryBroadcaster.Stop();
        _screenStreamer.Stop();
        _virtualMonitor.Stop();
    }

    private void InstallDriver(int width, int height, int fps)
    {
        if (_driverInstallInProgress)
        {
            return;
        }

        if (_driverInstallAttempted)
        {
            AppendLog("Đã thử cài Virtual Display Driver trong phiên này. Hãy khởi động lại RemoteView để thử lại.");
            return;
        }

        _driverInstallAttempted = true;
        _driverInstallInProgress = true;

        var script = FindInstallScript();
        if (!File.Exists(script))
        {
            AppendLog($"Không tìm thấy {script}");
            _driverInstallInProgress = false;
            return;
        }

        AppendLog("Đang cài virtual display driver...");
        Process? process;
        try
        {
            process = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"",
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Exception ex)
        {
            AppendLog(ex.Message);
            _driverInstallInProgress = false;
            return;
        }

        if (process is null)
        {
            AppendLog("Không thể mở cửa sổ cài driver.");
            _driverInstallInProgress = false;
            return;
        }

        _ = Task.Run(async () =>
        {
            await process.WaitForExitAsync();
            BeginInvoke(() =>
            {
                _driverInstallInProgress = false;
                if (process.ExitCode != 0)
                {
                    AppendLog($"Cài driver thất bại ({process.ExitCode}). Không tự thử lại.");
                    return;
                }

                AppendLog("Đã cài driver. Đang tạo lại monitor...");
                ApplyConfig(width, height, fps);
            });
        });
    }

    private static string FindInstallScript()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Install-Driver.ps1"),
            Path.Combine(AppContext.BaseDirectory, "Install.ps1"),
            Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..", "..",
                "VirtualDriver", "Install.ps1"))
        };

        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    private void AppendLog(string message) { }
}
