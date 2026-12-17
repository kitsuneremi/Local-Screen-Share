using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace RemoteView.Host;

internal sealed class FfmpegNvencEncoder : IDisposable
{
    private const int MaximumAccessUnitBytes = 16_000_000;
    private readonly Process _process;
    private readonly Stream? _input;
    private readonly byte[] _frameBuffer;
    private readonly ConcurrentQueue<string> _errors = new();
    private bool _disposed;

    private FfmpegNvencEncoder(
        string executable,
        Size frameSize,
        int quality,
        int bandwidthLimitMbps,
        int? desktopDuplicationOutputIndex = null)
    {
        _frameBuffer = desktopDuplicationOutputIndex is null
            ? new byte[checked(frameSize.Width * frameSize.Height * 4)]
            : Array.Empty<byte>();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = desktopDuplicationOutputIndex is null,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        AddArgument(startInfo, "-hide_banner");
        AddArgument(startInfo, "-loglevel");
        AddArgument(startInfo, "error");
        if (desktopDuplicationOutputIndex is { } outputIndex)
        {
            AddArgument(startInfo, "-f");
            AddArgument(startInfo, "lavfi");
            AddArgument(startInfo, "-i");
            AddArgument(
                startInfo,
                $"ddagrab=output_idx={outputIndex}:" +
                $"framerate={ScreenStreamer.TargetStreamFps}:" +
                "draw_mouse=1:output_fmt=bgra:dup_frames=1");
        }
        else
        {
            AddArgument(startInfo, "-f");
            AddArgument(startInfo, "rawvideo");
            AddArgument(startInfo, "-pixel_format");
            AddArgument(startInfo, "bgra");
            AddArgument(startInfo, "-video_size");
            AddArgument(startInfo, $"{frameSize.Width}x{frameSize.Height}");
            AddArgument(startInfo, "-framerate");
            AddArgument(startInfo, ScreenStreamer.TargetStreamFps.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            AddArgument(startInfo, "-i");
            AddArgument(startInfo, "pipe:0");
        }
        AddArgument(startInfo, "-an");
        if (desktopDuplicationOutputIndex is not null)
        {
            AddArgument(startInfo, "-vf");
            AddArgument(
                startInfo,
                $"setpts=N/({ScreenStreamer.TargetStreamFps}*TB)");
        }
        AddArgument(startInfo, "-c:v");
        AddArgument(startInfo, "h264_nvenc");
        AddArgument(startInfo, "-preset");
        AddArgument(startInfo, desktopDuplicationOutputIndex is null ? "p4" : "p1");
        AddArgument(startInfo, "-tune");
        AddArgument(startInfo, "ull");
        AddArgument(startInfo, "-delay");
        AddArgument(startInfo, "0");
        AddArgument(startInfo, "-rc-lookahead");
        AddArgument(startInfo, "0");
        AddArgument(startInfo, "-surfaces");
        AddArgument(startInfo, "1");
        AddArgument(startInfo, "-g");
        AddArgument(startInfo, ScreenStreamer.TargetStreamFps.ToString(
            System.Globalization.CultureInfo.InvariantCulture));
        AddArgument(startInfo, "-bf");
        AddArgument(startInfo, "0");
        AddArgument(startInfo, "-zerolatency");
        AddArgument(startInfo, "1");
        AddArgument(startInfo, "-aud");
        AddArgument(startInfo, "1");

        var quantizer = 32 - quality * 16 / 100;
        if (bandwidthLimitMbps == 0)
        {
            AddArgument(startInfo, "-rc");
            AddArgument(startInfo, "constqp");
            AddArgument(startInfo, "-qp");
            AddArgument(startInfo, quantizer.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            AddArgument(startInfo, "-rc");
            AddArgument(startInfo, "vbr");
            AddArgument(startInfo, "-cq");
            AddArgument(startInfo, quantizer.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            AddArgument(startInfo, "-b:v");
            AddArgument(startInfo, $"{bandwidthLimitMbps}M");
            AddArgument(startInfo, "-maxrate");
            AddArgument(startInfo, $"{bandwidthLimitMbps}M");
            AddArgument(startInfo, "-bufsize");
            AddArgument(startInfo, $"{bandwidthLimitMbps * 2}M");
        }

        AddArgument(startInfo, "-flush_packets");
        AddArgument(startInfo, "1");
        AddArgument(startInfo, "-f");
        AddArgument(startInfo, "h264");
        AddArgument(startInfo, "pipe:1");

        _process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        _process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (!string.IsNullOrWhiteSpace(eventArgs.Data))
            {
                _errors.Enqueue(eventArgs.Data);
                while (_errors.Count > 8)
                {
                    _errors.TryDequeue(out var discardedError);
                }
            }
        };
        if (!_process.Start())
        {
            throw new InvalidOperationException("Không thể khởi động FFmpeg NVENC.");
        }

        _process.BeginErrorReadLine();
        _input = desktopDuplicationOutputIndex is null
            ? _process.StandardInput.BaseStream
            : null;
    }

    public static string? FindAvailableExecutable()
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(directory.Trim().Trim('"'), "ffmpeg.exe");
            if (File.Exists(candidate) && ProbeNvenc(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static FfmpegNvencEncoder Start(
        string executable,
        Size frameSize,
        int quality,
        int bandwidthLimitMbps)
    {
        return new FfmpegNvencEncoder(
            executable,
            frameSize,
            quality,
            bandwidthLimitMbps);
    }

    public static FfmpegNvencEncoder StartDesktopDuplication(
        string executable,
        int outputIndex,
        Size frameSize,
        int quality,
        int bandwidthLimitMbps)
    {
        return new FfmpegNvencEncoder(
            executable,
            frameSize,
            quality,
            bandwidthLimitMbps,
            outputIndex);
    }

    public static int? FindDesktopDuplicationOutputIndex(
        string executable,
        Size expectedSize)
    {
        const int maximumOutputIndex = 16;
        for (var outputIndex = 0; outputIndex < maximumOutputIndex; outputIndex++)
        {
            using var process = new Process
            {
                StartInfo = CreateDesktopDuplicationProbe(executable, outputIndex)
            };
            try
            {
                if (!process.Start())
                {
                    continue;
                }

                var standardOutput = process.StandardOutput.ReadToEndAsync();
                var standardError = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(3_000))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1_000);
                    continue;
                }

                Task.WaitAll(standardOutput, standardError);
                if (process.ExitCode != 0)
                {
                    continue;
                }

                var streamLine = standardError.Result
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(line => line.Contains(
                        "Stream #0:0: Video:",
                        StringComparison.Ordinal));
                if (streamLine is null)
                {
                    continue;
                }

                var dimensions = Regex.Match(
                    streamLine,
                    @"\b(?<width>\d{2,5})x(?<height>\d{2,5})\b");
                if (dimensions.Success &&
                    int.TryParse(dimensions.Groups["width"].Value, out var width) &&
                    int.TryParse(dimensions.Groups["height"].Value, out var height) &&
                    new Size(width, height) == expectedSize)
                {
                    return outputIndex;
                }
            }
            catch (Exception ex) when (
                ex is InvalidOperationException or
                System.ComponentModel.Win32Exception or
                AggregateException)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1_000);
                }
            }
        }

        return null;
    }

    private static ProcessStartInfo CreateDesktopDuplicationProbe(
        string executable,
        int outputIndex)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        AddArgument(startInfo, "-hide_banner");
        AddArgument(startInfo, "-loglevel");
        AddArgument(startInfo, "info");
        AddArgument(startInfo, "-f");
        AddArgument(startInfo, "lavfi");
        AddArgument(startInfo, "-i");
        AddArgument(
            startInfo,
            $"ddagrab=output_idx={outputIndex}:" +
            $"framerate={ScreenStreamer.TargetStreamFps}:" +
            "draw_mouse=1:output_fmt=bgra");
        AddArgument(startInfo, "-frames:v");
        AddArgument(startInfo, "1");
        AddArgument(startInfo, "-an");
        AddArgument(startInfo, "-c:v");
        AddArgument(startInfo, "h264_nvenc");
        AddArgument(startInfo, "-preset");
        AddArgument(startInfo, "p1");
        AddArgument(startInfo, "-tune");
        AddArgument(startInfo, "ull");
        AddArgument(startInfo, "-delay");
        AddArgument(startInfo, "0");
        AddArgument(startInfo, "-rc-lookahead");
        AddArgument(startInfo, "0");
        AddArgument(startInfo, "-surfaces");
        AddArgument(startInfo, "1");
        AddArgument(startInfo, "-rc");
        AddArgument(startInfo, "constqp");
        AddArgument(startInfo, "-qp");
        AddArgument(startInfo, "30");
        AddArgument(startInfo, "-f");
        AddArgument(startInfo, "null");
        AddArgument(startInfo, "NUL");
        return startInfo;
    }

    public async Task WriteFrameAsync(Bitmap bitmap, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var input = _input ?? throw new InvalidOperationException(
            "Không thể gửi frame thủ công vào bộ mã hóa DXGI.");
        if (_process.HasExited)
        {
            throw new InvalidOperationException(
                $"FFmpeg NVENC đã dừng: {GetRecentError()}");
        }

        var rectangle = new Rectangle(Point.Empty, bitmap.Size);
        var bitmapData = bitmap.LockBits(
            rectangle,
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            var rowBytes = checked(bitmap.Width * 4);
            for (var row = 0; row < bitmap.Height; row++)
            {
                var sourceRow = bitmapData.Stride >= 0
                    ? row
                    : bitmap.Height - 1 - row;
                var source = IntPtr.Add(
                    bitmapData.Scan0,
                    sourceRow * Math.Abs(bitmapData.Stride));
                Marshal.Copy(source, _frameBuffer, row * rowBytes, rowBytes);
            }
        }
        finally
        {
            bitmap.UnlockBits(bitmapData);
        }

        await input.WriteAsync(_frameBuffer, cancellationToken);
    }

    public async Task PumpAccessUnitsAsync(
        Func<byte[], Task> onAccessUnit,
        CancellationToken cancellationToken)
    {
        var readBuffer = new byte[64 * 1024];
        var pending = new List<byte>(128 * 1024);
        var searchFrom = 0;
        var foundAccessUnitDelimiter = false;
        var output = _process.StandardOutput.BaseStream;

        while (true)
        {
            var bytesRead = await output.ReadAsync(readBuffer, cancellationToken);
            if (bytesRead == 0)
            {
                break;
            }

            for (var index = 0; index < bytesRead; index++)
            {
                pending.Add(readBuffer[index]);
            }

            while (TryFindAccessUnitDelimiter(pending, searchFrom, out var delimiterIndex, out var prefixLength))
            {
                if (!foundAccessUnitDelimiter)
                {
                    foundAccessUnitDelimiter = true;
                    searchFrom = delimiterIndex + prefixLength + 1;
                    continue;
                }

                if (delimiterIndex > 0)
                {
                    var accessUnit = pending.GetRange(0, delimiterIndex).ToArray();
                    pending.RemoveRange(0, delimiterIndex);
                    await onAccessUnit(accessUnit);
                }

                searchFrom = prefixLength + 1;
            }

            if (pending.Count > MaximumAccessUnitBytes)
            {
                throw new InvalidDataException(
                    "Kích thước frame H.264 vượt giới hạn cho phép.");
            }
        }

        if (pending.Count > 0 && foundAccessUnitDelimiter)
        {
            await onAccessUnit(pending.ToArray());
        }

        await _process.WaitForExitAsync(cancellationToken);
        if (_process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"FFmpeg NVENC kết thúc với mã {_process.ExitCode}: {GetRecentError()}");
        }
    }

    private static bool TryFindAccessUnitDelimiter(
        IReadOnlyList<byte> bytes,
        int searchFrom,
        out int delimiterIndex,
        out int prefixLength)
    {
        for (var index = Math.Max(searchFrom, 0); index + 4 < bytes.Count; index++)
        {
            var currentPrefixLength = bytes[index] == 0 &&
                bytes[index + 1] == 0 &&
                bytes[index + 2] == 0 &&
                bytes[index + 3] == 1
                ? 4
                : bytes[index] == 0 &&
                    bytes[index + 1] == 0 &&
                    bytes[index + 2] == 1
                    ? 3
                    : 0;
            if (currentPrefixLength == 0 ||
                (bytes[index + currentPrefixLength] & 0x1f) != 9)
            {
                continue;
            }

            delimiterIndex = index;
            prefixLength = currentPrefixLength;
            return true;
        }

        delimiterIndex = -1;
        prefixLength = 0;
        return false;
    }

    private string GetRecentError()
    {
        return string.Join(" | ", _errors.ToArray());
    }

    private static bool ProbeNvenc(string executable)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments =
                    "-hide_banner -loglevel error -f lavfi -i " +
                    "color=c=black:s=320x240:r=1 -frames:v 1 -an " +
                    "-c:v h264_nvenc -preset p4 -tune ll -rc constqp -qp 30 " +
                    "-f null NUL",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        try
        {
            if (!process.Start())
            {
                return false;
            }

            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5_000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(1_000);
                return false;
            }

            Task.WaitAll(standardOutput, standardError);
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void AddArgument(ProcessStartInfo startInfo, string argument)
    {
        startInfo.ArgumentList.Add(argument);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            _input?.Dispose();
        }
        catch (IOException)
        {
        }

        if (!_process.HasExited)
        {
            if (!_process.WaitForExit(1_000))
            {
                try
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(1_000);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        _process.Dispose();
    }
}
