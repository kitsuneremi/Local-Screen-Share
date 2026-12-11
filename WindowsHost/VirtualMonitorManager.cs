using System.Diagnostics;
using System.IO.Pipes;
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

    public void Disconnect()
    {
        WriteConfig(0);
        try
        {
            ApplyLiveDisplayCount(0);
        }
        finally
        {
            DisableDriver();
        }
    }

    public void Stop()
    {
        DisableDriver();
    }

    private static void EnableDriver()
    {
        RunElevatedDriverScript("Enable-Driver.ps1");
    }

    private static void DisableDriver()
    {
        RunElevatedDriverScript("Disable-Driver.ps1");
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

}
