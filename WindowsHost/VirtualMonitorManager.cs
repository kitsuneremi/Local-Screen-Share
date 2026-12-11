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
        ApplyLiveDisplayCount(1);
    }

    public void Disconnect(bool updateLiveDriver = true)
    {
        WriteConfig(0);
        if (updateLiveDriver)
        {
            ApplyLiveDisplayCount(0);
        }
    }

    public void Stop() { }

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
