using System.Diagnostics;
using System.Net.Sockets;

namespace RemoteView.Host;

public sealed class MainForm : Form
{
    private readonly bool _startedAtWindows;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu = new();
    private readonly ToolStripMenuItem _startupMenuItem;
    private readonly VirtualMonitorManager _virtualMonitor = new();
    private readonly DiscoveryBroadcaster _discoveryBroadcaster = new();
    private readonly ScreenStreamer _screenStreamer;
    private readonly StartupManager _startupManager = new();
    private readonly CheckBox _startupCheckBox = new();
    private readonly RichTextBox _logView = new();
    private ConfigListener? _configListener;
    private bool _updatingStartupOption;
    private bool _driverInstallAttempted;
    private bool _driverInstallInProgress;
    private readonly SemaphoreSlim _configGate = new(1, 1);

    public MainForm(bool startedAtWindows = false)
    {
        _startedAtWindows = startedAtWindows;
        _screenStreamer = new ScreenStreamer(message =>
            BeginInvoke(() => AppendLog(message)));
        Text = "RemoteView - Windows Host";
        Width = 820;
        Height = 520;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(247, 246, 255);
        Font = new Font("Segoe UI", 9F);

        BuildInterface();

        var startupMenuItem = new ToolStripMenuItem(
            "Khởi động cùng Windows");
        startupMenuItem.CheckOnClick = true;
        startupMenuItem.Click += (_, _) =>
            SetStartupEnabled(startupMenuItem.Checked);
        _startupMenuItem = startupMenuItem;
        _trayMenu.Items.Add("Mở RemoteView", null, (_, _) => ShowMainWindow());
        _trayMenu.Items.Add(_startupMenuItem);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add("Thoát", null, (_, _) => Close());
        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "RemoteView Windows Host",
            Visible = true,
            ContextMenuStrip = _trayMenu
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
        Load += (_, _) =>
        {
            SyncStartupOption();
            if (_startedAtWindows)
            {
                Hide();
                ShowInTaskbar = false;
                WindowState = FormWindowState.Minimized;
            }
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

    private void BuildInterface()
    {
        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 96,
            BackColor = Color.FromArgb(108, 99, 255)
        };
        var title = new Label
        {
            AutoSize = true,
            Text = "RemoteView",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 22F, FontStyle.Bold),
            Location = new Point(24, 18)
        };
        var subtitle = new Label
        {
            AutoSize = true,
            Text = "Windows Host",
            ForeColor = Color.FromArgb(226, 224, 255),
            Font = new Font("Segoe UI", 10F),
            Location = new Point(27, 59)
        };
        header.Controls.Add(title);
        header.Controls.Add(subtitle);

        var content = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(24)
        };
        var startupPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 78,
            BackColor = Color.FromArgb(232, 230, 255),
            Padding = new Padding(18, 12, 18, 12)
        };
        _startupCheckBox.Text = "Khởi động cùng Windows";
        _startupCheckBox.AutoSize = true;
        _startupCheckBox.ForeColor = Color.FromArgb(55, 48, 145);
        _startupCheckBox.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
        _startupCheckBox.Location = new Point(18, 13);
        _startupCheckBox.CheckedChanged += (_, _) =>
            SetStartupEnabled(_startupCheckBox.Checked);

        var startupHint = new Label
        {
            AutoSize = true,
            Text = "RemoteView sẽ chạy ngầm và chỉ bật virtual driver khi Android kết nối.",
            ForeColor = Color.FromArgb(103, 97, 155),
            Location = new Point(18, 43)
        };
        startupPanel.Controls.Add(_startupCheckBox);
        startupPanel.Controls.Add(startupHint);

        _logView.Dock = DockStyle.Fill;
        _logView.BorderStyle = BorderStyle.None;
        _logView.BackColor = Color.White;
        _logView.ForeColor = Color.FromArgb(52, 48, 84);
        _logView.ReadOnly = true;
        _logView.Font = new Font("Consolas", 9F);
        _logView.Margin = new Padding(0, 12, 0, 0);

        content.Controls.Add(_logView);
        content.Controls.Add(startupPanel);

        Controls.Add(content);
        Controls.Add(header);
    }

    private void ShowMainWindow()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void SyncStartupOption()
    {
        try
        {
            var enabled = _startupManager.IsEnabled();
            _startupCheckBox.Checked = enabled;
            _startupMenuItem.Checked = enabled;
        }
        catch (Exception ex)
        {
            AppendLog(ex.Message);
        }
    }

    private void SetStartupEnabled(bool enabled)
    {
        if (_updatingStartupOption)
        {
            return;
        }

        _updatingStartupOption = true;
        try
        {
            _startupManager.SetEnabled(enabled);
            _startupCheckBox.Checked = enabled;
            _startupMenuItem.Checked = enabled;
            AppendLog(enabled
                ? "Đã bật khởi động cùng Windows."
                : "Đã tắt khởi động cùng Windows.");
        }
        catch (Exception ex)
        {
            SyncStartupOption();
            AppendLog(ex.Message);
        }
        finally
        {
            _updatingStartupOption = false;
        }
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
        try
        {
            _virtualMonitor.Stop();
        }
        catch (Exception ex)
        {
            AppendLog(ex.Message);
        }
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

    private void AppendLog(string message)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(message));
            return;
        }

        _logView.AppendText(
            $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        _logView.ScrollToCaret();
    }
}
