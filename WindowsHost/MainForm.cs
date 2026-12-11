using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace RemoteView.Host;

public sealed class MainForm : Form
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunRegistryValue = "RemoteViewHost";
    private const string PreferencesRegistryPath = @"Software\RemoteView\Host";
    private const string CloseBehaviorRegistryValue = "CloseBehavior";
    private static readonly Color AccentColor = Color.FromArgb(0x18, 0xE0, 0xD9);
    private static readonly Color AccentOverlayColor = Color.FromArgb(0x87, 0x18, 0xE0, 0xD9);
    private static readonly Color DarkColor = Color.FromArgb(0x10, 0x24, 0x2B);
    private readonly Label _ipAddressesLabel = new();
    private readonly Label _statusLabel = new();
    private readonly CheckBox _startupCheckBox = new();
    private readonly RichTextBox _logView = new();
    private readonly System.Windows.Forms.Timer _networkRefreshTimer = new() { Interval = 3000 };
    private readonly object _logLock = new();
    private readonly string _logPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "RemoteView",
        "host.log");
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu = new();
    private readonly ToolStripMenuItem _startupMenuItem;
    private readonly VirtualMonitorManager _virtualMonitor = new();
    private readonly DiscoveryBroadcaster _discoveryBroadcaster = new();
    private readonly ScreenStreamer _screenStreamer;
    private readonly HashSet<IPAddress> _connectedClientAddresses = new();
    private ConfigListener? _configListener;
    private volatile bool _hasConnectedClients;
    private bool _driverInstallAttempted;
    private bool _driverInstallInProgress;
    private bool _exitRequested;
    private (int Width, int Height, int Fps)? _pendingConfig;
    private readonly SemaphoreSlim _configGate = new(1, 1);

    public MainForm(bool startedAtWindows = false)
    {
        _startedAtWindows = startedAtWindows;
        _screenStreamer = new ScreenStreamer(message =>
            BeginInvoke(() => AppendLog(message)));
        var hostVersion = typeof(MainForm).Assembly.GetName().Version?.ToString(3) ?? "1.1.0";
        Text = $"RemoteView Host v{hostVersion}";
        Width = 900;
        Height = 640;
        MinimumSize = new Size(720, 500);
        BackColor = Color.FromArgb(0xF2, 0xF7, 0xF7);
        StartPosition = FormStartPosition.CenterScreen;
        BuildInterface(hostVersion);
        LoadPreviousLogs();

        var versionItem = _trayMenu.Items.Add($"RemoteView Host v{hostVersion}");
        versionItem.Enabled = false;
        _trayMenu.Items.Add("Mở RemoteView", null, (_, _) =>
        {
            ShowMainWindow();
        });
        _trayMenu.Items.Add("Thu xuống khay", null, (_, _) => HideToTray());
        _trayMenu.Items.Add("Thoát", null, (_, _) => Close());
        _trayMenu.Items.Add("Thoát hẳn", null, (_, _) => ExitHost());
        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = $"RemoteView Host v{hostVersion}",
            Visible = true,
            ContextMenuStrip = _trayMenu
        };
        _trayIcon.MouseDoubleClick += (_, _) =>
        {
            ShowMainWindow();
        };
        _startupCheckBox.Checked = IsStartupEnabled();
        _startupCheckBox.CheckedChanged += StartupCheckBox_CheckedChanged;
        _networkRefreshTimer.Tick += (_, _) => RefreshIpAddresses();
        Load += (_, _) =>
        {
            RefreshIpAddresses();
            _networkRefreshTimer.Start();
            StartNetworkServices();
            AppendLog("Host sẵn sàng; virtual display chỉ bật khi Android kết nối.");
        };
        FormClosing += MainForm_FormClosing;
        FormClosed += (_, _) =>
        {
            _networkRefreshTimer.Stop();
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
        _screenStreamer.Configure();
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
            () => BeginInvoke(DisconnectVirtualMonitor),
            (address, connected) => BeginInvoke(() => OnClientConnectionChanged(address, connected)),
            (quality, bandwidthLimitMbps) => BeginInvoke(() =>
                _screenStreamer.ConfigureStream(quality, bandwidthLimitMbps)));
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
        _pendingConfig = (width, height, fps);
        _ = Task.Run(async () =>
        {
            await _configGate.WaitAsync();
            try
            {
                if (!_hasConnectedClients)
                {
                    return;
                }

                _virtualMonitor.Configure(width, height, fps);
                BeginInvoke(() =>
                    AppendLog($"Đã áp dụng virtual display {width}x{height} @ {fps}Hz."));
            }

            catch (Exception ex)
            {
                BeginInvoke(() =>
                {
                    AppendLog(ex.Message);
                    InstallDriver();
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
        if (_connectedClientAddresses.Count != 0)
        {
            return;
        }

        _pendingConfig = null;
        var updateLiveDriver = !_driverInstallInProgress;
        _ = Task.Run(async () =>
        {
            await _configGate.WaitAsync();
            try
            {
                if (_hasConnectedClients)
                {
                    return;
                }

                _virtualMonitor.Disconnect(updateLiveDriver);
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

    private void OnClientConnectionChanged(IPAddress address, bool connected)
    {
        if (connected)
        {
            _connectedClientAddresses.Add(address);
        }
        else
        {
            _connectedClientAddresses.Remove(address);
        }

        _hasConnectedClients = _connectedClientAddresses.Count > 0;
        AppendLog($"Android {address} {(connected ? "đã kết nối" : "đã ngắt kết nối")}.");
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

    private void InstallDriver()
    {
        if (!_hasConnectedClients || _pendingConfig is null)
        {
            return;
        }

        if (_driverInstallInProgress)
        {
            return;
        }

        if (_driverInstallAttempted)
        {
            AppendLog("Đã thử cài Virtual Display Driver trong phiên này. Hãy khởi động lại RemoteView để thử lại.");
            return;
        }

        var script = FindInstallScript();
        if (script is null)
        {
            AppendLog("Không tìm thấy Install-Driver.ps1 cạnh Host hoặc trong thư mục VirtualDriver.");
            return;
        }

        _driverInstallAttempted = true;
        _driverInstallInProgress = true;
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

                if (_connectedClientAddresses.Count == 0 || _pendingConfig is not { } config)
                {
                    AppendLog("Đã cài driver; giữ virtual display tắt vì không còn client kết nối.");
                    return;
                }

                AppendLog("Đã cài driver. Đang tạo virtual display cho client...");
                ApplyConfig(config.Width, config.Height, config.Fps);
            });
        });
    }

    private static string? FindInstallScript()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Install-Driver.ps1"),
            Path.Combine(AppContext.BaseDirectory, "Install.ps1"),
            Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..", "..",
                "VirtualDriver", "Install-Driver.ps1")),
            Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..",
                "VirtualDriver", "Install-Driver.ps1"))
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private void BuildInterface(string hostVersion)
    {
        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 112,
            BackColor = DarkColor,
            Padding = new Padding(28, 18, 28, 16)
        };
        header.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "RemoteView Host",
            Font = new Font("Segoe UI", 22, FontStyle.Bold),
            ForeColor = Color.White,
            Location = new Point(24, 14)
        });
        header.Controls.Add(new Label
        {
            AutoSize = true,
            Text = $"Màn hình ảo, truyền hình ảnh qua mạng LAN  |  v{hostVersion}",
            Font = new Font("Segoe UI", 9),
            ForeColor = AccentOverlayColor,
            Location = new Point(28, 59)
        });
        _statusLabel.AutoSize = true;
        _statusLabel.Text = "Đang khởi tạo dịch vụ...";
        _statusLabel.Font = new Font("Segoe UI", 9, FontStyle.Bold);
        _statusLabel.ForeColor = AccentColor;
        _statusLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        header.Controls.Add(_statusLabel);
        header.Resize += (_, _) =>
            _statusLabel.Location = new Point(header.ClientSize.Width - _statusLabel.Width - 26, 28);
        Controls.Add(header);

        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(22),
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Color.FromArgb(0xF2, 0xF7, 0xF7)
        };
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 160));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(content);

        var networkCard = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.White,
            Padding = new Padding(20, 14, 20, 14),
            Margin = new Padding(0, 0, 0, 14)
        };
        networkCard.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "ĐỊA CHỈ IP HIỆN TẠI",
            Font = new Font("Segoe UI", 9, FontStyle.Bold),
            ForeColor = Color.FromArgb(0x5A, 0x70, 0x75),
            Location = new Point(18, 12)
        });
        _ipAddressesLabel.AutoSize = false;
        _ipAddressesLabel.Text = "Đang tìm địa chỉ mạng...";
        _ipAddressesLabel.Font = new Font("Segoe UI", 14, FontStyle.Bold);
        _ipAddressesLabel.ForeColor = DarkColor;
        _ipAddressesLabel.Location = new Point(18, 35);
        _ipAddressesLabel.Size = new Size(650, 32);
        _ipAddressesLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        networkCard.Controls.Add(_ipAddressesLabel);

        _startupCheckBox.AutoSize = false;
        _startupCheckBox.Text = "Khởi động RemoteView cùng Windows";
        _startupCheckBox.Size = new Size(360, 28);
        _startupCheckBox.Font = new Font("Segoe UI", 10);
        _startupCheckBox.ForeColor = DarkColor;
        _startupCheckBox.FlatStyle = FlatStyle.Flat;
        _startupCheckBox.FlatAppearance.CheckedBackColor = AccentColor;
        _startupCheckBox.Location = new Point(18, 94);
        networkCard.Controls.Add(_startupCheckBox);
        content.Controls.Add(networkCard, 0, 0);

        var logCard = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.White,
            Padding = new Padding(18)
        };
        var logTitle = new Label
        {
            Dock = DockStyle.Top,
            Height = 32,
            Text = "HOẠT ĐỘNG GẦN ĐÂY",
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            ForeColor = DarkColor
        };
        _logView.Dock = DockStyle.Fill;
        _logView.ReadOnly = true;
        _logView.BorderStyle = BorderStyle.None;
        _logView.BackColor = Color.White;
        _logView.ForeColor = DarkColor;
        _logView.Font = new Font("Consolas", 9);
        _logView.DetectUrls = false;
        logCard.Controls.Add(_logView);
        logCard.Controls.Add(logTitle);
        content.Controls.Add(logCard, 0, 1);
    }

    private void RefreshIpAddresses()
    {
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .Where(address =>
                address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(address) &&
                !address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            .Distinct()
            .Select(address => address.ToString())
            .ToArray();

        _ipAddressesLabel.Text = addresses.Length > 0
            ? string.Join("  |  ", addresses)
            : "Chưa tìm thấy địa chỉ IPv4";
        _statusLabel.Text = addresses.Length > 0
            ? "SẴN SÀNG TRÊN MẠNG LAN"
            : "CHƯA CÓ KẾT NỐI MẠNG";
        if (_statusLabel.Parent is { } parent)
        {
            _statusLabel.Location = new Point(parent.ClientSize.Width - _statusLabel.Width - 26, 28);
        }
    }

    private bool IsStartupEnabled()
    {
        using var runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunRegistryPath);
        return runKey?.GetValue(RunRegistryValue) is string;
    }

    private void UpdateStartupSetting()
    {
        var previousValue = !_startupCheckBox.Checked;
        try
        {
            using var runKey = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
            if (runKey is null)
            {
                throw new IOException("Windows không mở được khóa khởi động cùng Windows.");
            }

            if (_startupCheckBox.Checked)
            {
                var executable = Environment.ProcessPath ??
                    Path.Combine(AppContext.BaseDirectory, "RemoteView.Host.exe");
                runKey.SetValue(RunRegistryValue, $"\"{executable}\"");
                AppendLog("Đã bật khởi động RemoteView cùng Windows.");
            }
            else
            {
                runKey.DeleteValue(RunRegistryValue, throwOnMissingValue: false);
                AppendLog("Đã tắt khởi động RemoteView cùng Windows.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   System.Security.SecurityException)
        {
            AppendLog($"Không thể cập nhật khởi động cùng Windows: {ex.Message}");
            _startupCheckBox.CheckedChanged -= StartupCheckBox_CheckedChanged;
            _startupCheckBox.Checked = previousValue;
            _startupCheckBox.CheckedChanged += StartupCheckBox_CheckedChanged;
        }
    }

    private void StartupCheckBox_CheckedChanged(object? sender, EventArgs e) =>
        UpdateStartupSetting();

    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_exitRequested || e.CloseReason != CloseReason.UserClosing)
        {
            return;
        }

        var behavior = ReadRememberedCloseBehavior();
        if (behavior is null)
        {
            using var dialog = new CloseBehaviorDialog();
            if (dialog.ShowDialog(this) != DialogResult.OK ||
                dialog.SelectedBehavior is not { } selectedBehavior)
            {
                e.Cancel = true;
                return;
            }

            behavior = selectedBehavior;
            if (dialog.RememberSelection)
            {
                SaveCloseBehavior(behavior.Value);
            }
        }

        if (behavior == CloseBehavior.HideToTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        _exitRequested = true;
    }

    private CloseBehavior? ReadRememberedCloseBehavior()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PreferencesRegistryPath);
            var value = key?.GetValue(CloseBehaviorRegistryValue) as string;
            return value switch
            {
                nameof(CloseBehavior.HideToTray) => CloseBehavior.HideToTray,
                nameof(CloseBehavior.Exit) => CloseBehavior.Exit,
                _ => null
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   System.Security.SecurityException)
        {
            AppendLog($"Không thể đọc tùy chọn đóng Host: {ex.Message}");
            return null;
        }
    }

    private void SaveCloseBehavior(CloseBehavior behavior)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(PreferencesRegistryPath, writable: true);
            if (key is null)
            {
                throw new IOException("Windows không mở được khóa tùy chọn RemoteView.");
            }

            key.SetValue(CloseBehaviorRegistryValue, behavior.ToString(), RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   System.Security.SecurityException)
        {
            AppendLog($"Không thể lưu tùy chọn đóng Host: {ex.Message}");
        }
    }

    private void ShowMainWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void HideToTray() => Hide();

    private void ExitHost()
    {
        _exitRequested = true;
        Close();
    }

    private void AppendLog(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);
            lock (_logLock)
            {
                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
        }
        catch (IOException ex)
        {
            Debug.WriteLine($"Unable to write RemoteView log: {ex.Message}");
            SetStatusText("KHÔNG GHI ĐƯỢC LOG");
        }
        catch (UnauthorizedAccessException ex)
        {
            Debug.WriteLine($"Unable to write RemoteView log: {ex.Message}");
            SetStatusText("KHÔNG GHI ĐƯỢC LOG");
        }

        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLogToView(line));
        }
        else
        {
            AppendLogToView(line);
        }
    }

    private void AppendLogToView(string line)
    {
        _logView.AppendText(line + Environment.NewLine);
        _logView.SelectionStart = _logView.TextLength;
        _logView.ScrollToCaret();
    }

    private void LoadPreviousLogs()
    {
        try
        {
            if (!File.Exists(_logPath))
            {
                return;
            }

            foreach (var line in File.ReadLines(_logPath).TakeLast(200))
            {
                AppendLogToView(line);
            }
        }
        catch (IOException ex)
        {
            Debug.WriteLine($"Unable to load RemoteView log: {ex.Message}");
            SetStatusText("KHÔNG ĐỌC ĐƯỢC LOG");
        }
        catch (UnauthorizedAccessException ex)
        {
            Debug.WriteLine($"Unable to load RemoteView log: {ex.Message}");
            SetStatusText("KHÔNG ĐỌC ĐƯỢC LOG");
        }
    }

    private void SetStatusText(string text)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        if (InvokeRequired)
        {
            BeginInvoke(() => _statusLabel.Text = text);
        }
        else
        {
            _statusLabel.Text = text;
        }
    }

    private enum CloseBehavior
    {
        HideToTray,
        Exit
    }

    private sealed class CloseBehaviorDialog : Form
    {
        private readonly CheckBox _rememberCheckBox = new()
        {
            AutoSize = true,
            Text = "Ghi nhớ lựa chọn này",
            Location = new Point(22, 78)
        };

        public CloseBehavior? SelectedBehavior { get; private set; }
        public bool RememberSelection => _rememberCheckBox.Checked;

        public CloseBehaviorDialog()
        {
            Text = "Đóng RemoteView Host";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(430, 172);
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;

            Controls.Add(new Label
            {
                AutoSize = false,
                Text = "Bạn muốn ẩn Host xuống khay hệ thống hay thoát hoàn toàn?",
                Font = new Font("Segoe UI", 10),
                Location = new Point(22, 18),
                Size = new Size(385, 42)
            });
            Controls.Add(_rememberCheckBox);

            var hideButton = new Button
            {
                Text = "Thu xuống khay",
                Location = new Point(22, 118),
                Size = new Size(145, 32),
                DialogResult = DialogResult.OK,
                UseVisualStyleBackColor = true
            };
            hideButton.Click += (_, _) =>
            {
                SelectedBehavior = CloseBehavior.HideToTray;
            };

            var exitButton = new Button
            {
                Text = "Thoát hẳn",
                Location = new Point(176, 118),
                Size = new Size(105, 32),
                DialogResult = DialogResult.OK,
                UseVisualStyleBackColor = true
            };
            exitButton.Click += (_, _) =>
            {
                SelectedBehavior = CloseBehavior.Exit;
            };

            var cancelButton = new Button
            {
                Text = "Hủy",
                Location = new Point(290, 118),
                Size = new Size(90, 32),
                DialogResult = DialogResult.Cancel,
                UseVisualStyleBackColor = true
            };

            Controls.Add(hideButton);
            Controls.Add(exitButton);
            Controls.Add(cancelButton);
            AcceptButton = hideButton;
            CancelButton = cancelButton;
        }
    }
}
