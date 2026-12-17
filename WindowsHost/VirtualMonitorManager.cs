using System.Diagnostics;
using System.Drawing;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;

namespace RemoteView.Host;

public sealed class VirtualMonitorManager
{
    private const string ConfigDirectory = @"C:\VirtualDisplayDriver";
    private const string ConfigFile = @"C:\VirtualDisplayDriver\vdd_settings.xml";

    public void Configure(int width, int height, int fps)
    {
        WriteConfig(width, height, fps);
        try
        {
            EnableDriver();
            ApplyLiveDisplayCount(1);
        }
        catch
        {
            DisableDriver();
            throw;
        }
    }

    public void Stop()
    {
        try
        {
            Disconnect();
        }
        finally
        {
            DisableDriver();
        }
    }

    public void Disconnect(bool updateLiveDriver = true)
    {
        WriteConfig(0);
        if (updateLiveDriver)
        {
            ApplyLiveDisplayCount(0);
        }
        DetachVirtualDisplay();
    }

    private static void DetachVirtualDisplay()
    {
        var deviceName = ScreenStreamer.FindVirtualDisplayDeviceName();
        if (deviceName is null)
        {
            return;
        }

        var mode = new DEVMODE
        {
            dmDeviceName = string.Empty,
            dmFormName = string.Empty,
            dmSize = (ushort)Marshal.SizeOf<DEVMODE>()
        };
        if (!EnumDisplaySettings(deviceName, CurrentSettings, ref mode))
        {
            throw new InvalidOperationException(
                $"Không đọc được cấu hình màn hình ảo {deviceName}.");
        }

        mode.dmFields = DmPosition | DmPelsWidth | DmPelsHeight;
        mode.dmPelsWidth = 0;
        mode.dmPelsHeight = 0;
        var result = ChangeDisplaySettingsEx(
            deviceName,
            ref mode,
            IntPtr.Zero,
            0,
            IntPtr.Zero);
        if (result != DisplayChangeSuccessful)
        {
            throw new InvalidOperationException(
                $"Windows không thể tháo màn hình ảo {deviceName} (mã {result}).");
        }

        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (!Screen.AllScreens.Any(screen =>
                    string.Equals(
                        screen.DeviceName,
                        deviceName,
                        StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            Thread.Sleep(100);
        }

        throw new InvalidOperationException(
            $"Màn hình ảo {deviceName} vẫn được Windows giữ hoạt động sau khi ngắt.");
    }

    private static void DisableDriver()
    {
        RunElevatedDriverScript("Disable-Driver.ps1");
    }

    private static void EnableDriver()
    {
        RunElevatedDriverScript("Enable-Driver.ps1");
    }

    private static void RunElevatedDriverScript(string scriptName)
    {
        var script = FindDriverScript(scriptName);
        if (!File.Exists(script))
        {
            throw new FileNotFoundException(
                $"Không tìm thấy script quản lý driver: {scriptName}",
                script);
        }

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"",
            Verb = "runas",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new InvalidOperationException(
            $"Không thể chạy script quản lý driver: {scriptName}");

        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Script quản lý driver thất bại ({process.ExitCode}): {scriptName}");
        }
    }

    private static string FindDriverScript(string scriptName)
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, scriptName),
            Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..", "..",
                "VirtualDriver", scriptName))
        };

        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    private static void WriteConfig(int monitorCount)
    {
        WriteConfig(monitorCount, null, null, null);
    }

    private static void WriteConfig(
        int width,
        int height,
        int fps)
    {
        WriteConfig(1, width, height, fps);
    }

    private static void WriteConfig(
        int monitorCount,
        int? width,
        int? height,
        int? fps)
    {
        Directory.CreateDirectory(ConfigDirectory);

        var document = LoadConfig();
        var root = document.DocumentElement ??
            throw new InvalidDataException("vdd_settings.xml không có phần tử gốc.");
        if (root.Name != "vdd_settings")
        {
            throw new InvalidDataException("vdd_settings.xml không có phần tử gốc <vdd_settings>.");
        }

        SetText(
            document,
            GetOrCreateElement(document, root, "monitors"),
            "count",
            monitorCount.ToString());

        var global = GetOrCreateElement(document, root, "global");
        global.RemoveAll();
        if (fps.HasValue)
        {
            AppendTextElement(document, global, "g_refresh_rate", fps.Value.ToString());
        }

        var resolutions = GetOrCreateElement(document, root, "resolutions");
        resolutions.RemoveAll();
        if (width.HasValue && height.HasValue && fps.HasValue)
        {
            var resolution = document.CreateElement("resolution");
            resolutions.AppendChild(resolution);
            AppendTextElement(document, resolution, "width", width.Value.ToString());
            AppendTextElement(document, resolution, "height", height.Value.ToString());
            AppendTextElement(document, resolution, "refresh_rate", fps.Value.ToString());
        }

        var tempFile = $"{ConfigFile}.tmp";
        try
        {
            var settings = new XmlWriterSettings
            {
                Encoding = Encoding.UTF8,
                Indent = true,
                IndentChars = "    ",
                NewLineChars = Environment.NewLine,
                NewLineHandling = NewLineHandling.Replace
            };
            using (var writer = XmlWriter.Create(tempFile, settings))
            {
                document.Save(writer);
            }
            File.Move(tempFile, ConfigFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    private static XmlDocument LoadConfig()
    {
        var document = new XmlDocument
        {
            PreserveWhitespace = true
        };

        if (File.Exists(ConfigFile))
        {
            document.Load(ConfigFile);
        }
        else
        {
            document.AppendChild(document.CreateXmlDeclaration("1.0", "utf-8", null));
            document.AppendChild(document.CreateElement("vdd_settings"));
        }

        return document;
    }

    private static XmlElement GetOrCreateElement(
        XmlDocument document,
        XmlElement parent,
        string name)
    {
        var element = parent.ChildNodes
            .OfType<XmlElement>()
            .FirstOrDefault(child => child.Name == name);
        if (element is not null)
        {
            return element;
        }

        element = document.CreateElement(name);
        parent.AppendChild(element);
        return element;
    }

    private static void SetText(
        XmlDocument document,
        XmlElement parent,
        string name,
        string value)
    {
        var element = GetOrCreateElement(document, parent, name);
        element.InnerText = value;
    }

    private static void AppendTextElement(
        XmlDocument document,
        XmlElement parent,
        string name,
        string value)
    {
        var element = document.CreateElement(name);
        element.InnerText = value;
        parent.AppendChild(element);
    }

    private static void ApplyLiveDisplayCount(int displayCount)
    {
        using var pipe = new NamedPipeClientStream(
            ".",
            "MTTVirtualDisplayPipe",
            PipeDirection.InOut,
            PipeOptions.None);
        pipe.Connect(5_000);
        pipe.ReadMode = PipeTransmissionMode.Message;

        var command = $"SETDISPLAYCOUNT {displayCount}";
        var commandBytes = Encoding.Unicode.GetBytes(command);
        pipe.Write(commandBytes);
        pipe.Flush();
    }

    private const int CurrentSettings = -1;
    private const int DisplayChangeSuccessful = 0;
    private const uint DmPosition = 0x00000020;
    private const uint DmPelsWidth = 0x00080000;
    private const uint DmPelsHeight = 0x00100000;

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(
        string deviceName,
        int modeNumber,
        ref DEVMODE devMode);

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(
        string deviceName,
        ref DEVMODE devMode,
        IntPtr window,
        uint flags,
        IntPtr parameter);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public DevModeUnion dmUnion;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct DevModeUnion
    {
        [FieldOffset(0)]
        public Point dmPosition;
        [FieldOffset(0)]
        public short dmOrientation;
        [FieldOffset(2)]
        public short dmPaperSize;
        [FieldOffset(4)]
        public short dmPaperLength;
        [FieldOffset(6)]
        public short dmPaperWidth;
        [FieldOffset(8)]
        public short dmScale;
        [FieldOffset(10)]
        public short dmCopies;
        [FieldOffset(12)]
        public short dmDefaultSource;
        [FieldOffset(14)]
        public short dmPrintQuality;
    }

}
