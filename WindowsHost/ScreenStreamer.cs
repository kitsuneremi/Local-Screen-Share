using System.Buffers.Binary;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RemoteView.Host;

public sealed class ScreenStreamer : IDisposable
{
    private const int StreamPort = 5003;
    private readonly TcpListener _listener = new(IPAddress.Any, StreamPort);
    private readonly Action<string> _onStatus;
    private CancellationTokenSource? _cancellation;
    private Task? _task;
    private int _targetFps = 30;
    private int _missingDisplayReported;
    private int _captureErrorReported;
    private Rectangle? _captureBounds;
    private Bitmap? _captureBitmap;
    private Graphics? _captureGraphics;
    private MemoryStream? _captureOutput;
    private EncoderParameters? _encoderParameters;
    private Rectangle? _cachedBounds;
    private long _lastBoundsCheck;

    public ScreenStreamer(Action<string> onStatus)
    {
        _onStatus = onStatus;
    }

    public void Start()
    {
        if (_task is { IsCompleted: false })
        {
            return;
        }

        _listener.Start();
        _cancellation = new CancellationTokenSource();
        _task = Task.Run(() => AcceptLoopAsync(_cancellation.Token));
    }

    public void Configure(int fps)
    {
        Volatile.Write(ref _targetFps, Math.Clamp(fps, 15, 240));
    }

    public void Stop()
    {
        _cancellation?.Cancel();
        _listener.Stop();
        _task?.Wait(1_000);
        _task = null;
        _cancellation = null;
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
                await StreamLoopAsync(client, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private async Task StreamLoopAsync(
        TcpClient client,
        CancellationToken cancellationToken)
    {
        try
        {
            using var stream = client.GetStream();
            client.NoDelay = true;
            client.SendBufferSize = 1_048_576;
            while (!cancellationToken.IsCancellationRequested)
            {
                var frameStart = Stopwatch.GetTimestamp();
                var frame = CaptureJpeg(out var frameLength);
                if (frame is null)
                {
                    var keepAlive = new byte[sizeof(int)];
                    BinaryPrimitives.WriteInt32BigEndian(keepAlive, 0);
                    await stream.WriteAsync(keepAlive, cancellationToken);
                    await Task.Delay(500, cancellationToken);
                    continue;
                }

                var header = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32BigEndian(header, frameLength);
                await stream.WriteAsync(header, cancellationToken);
                await stream.WriteAsync(frame.AsMemory(0, frameLength), cancellationToken);

                var fps = Volatile.Read(ref _targetFps);
                var elapsed = Stopwatch.GetElapsedTime(frameStart);
                var remaining = 1_000d / fps - elapsed.TotalMilliseconds;
                if (remaining > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(remaining), cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private byte[]? CaptureJpeg(out int frameLength)
    {
        frameLength = 0;
        var bounds = FindVirtualDisplayBounds();
        if (bounds is null)
        {
            if (Interlocked.Exchange(ref _missingDisplayReported, 1) == 0)
            {
                _onStatus("Không tìm thấy virtual display để stream.");
            }
            return null;
        }

        try
        {
            if (_captureBitmap is null ||
                _captureGraphics is null ||
                _captureOutput is null ||
                _captureBounds != bounds)
            {
                ResetCaptureResources();
                _captureBounds = bounds;
                _captureBitmap = new Bitmap(bounds.Value.Width, bounds.Value.Height);
                _captureGraphics = Graphics.FromImage(_captureBitmap);
                _captureOutput = new MemoryStream();
                _encoderParameters = new EncoderParameters(1);
                _encoderParameters.Param[0] =
                    new EncoderParameter(Encoder.Quality, 65L);
            }

            _captureGraphics.CopyFromScreen(
                bounds.Value.Left,
                bounds.Value.Top,
                0,
                0,
                bounds.Value.Size);

            _captureOutput.SetLength(0);
            _captureOutput.Position = 0;
            _captureBitmap.Save(_captureOutput, JpegEncoder, _encoderParameters);
            frameLength = checked((int)_captureOutput.Length);
            return _captureOutput.GetBuffer();
        }
        catch (Win32Exception ex)
        {
            ReportCaptureError(ex);
            return null;
        }
        catch (ExternalException ex)
        {
            ReportCaptureError(ex);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            ReportCaptureError(ex);
            return null;
        }
    }

    private void ReportCaptureError(Exception exception)
    {
        if (Interlocked.Exchange(ref _captureErrorReported, 1) == 0)
        {
            _onStatus($"Không thể chụp virtual display: {exception.Message}");
        }
    }

    private Rectangle? FindVirtualDisplayBounds()
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastBoundsCheck != 0 &&
            Stopwatch.GetElapsedTime(_lastBoundsCheck).TotalMilliseconds < 250)
        {
            return _cachedBounds;
        }

        _lastBoundsCheck = now;
        _cachedBounds = FindVirtualDisplayBoundsNow();
        return _cachedBounds;
    }

    private static Rectangle? FindVirtualDisplayBoundsNow()
    {
        var deviceName = FindVirtualDisplayDeviceName();
        if (deviceName is null)
        {
            return null;
        }

        var matched = Screen.AllScreens.FirstOrDefault(screen =>
            IsSameDisplay(screen.DeviceName, deviceName));
        return matched?.Bounds;
    }

    private void ResetCaptureResources()
    {
        _captureGraphics?.Dispose();
        _captureBitmap?.Dispose();
        _captureOutput?.Dispose();
        _encoderParameters?.Dispose();
        _captureGraphics = null;
        _captureBitmap = null;
        _captureOutput = null;
        _encoderParameters = null;
        _captureBounds = null;
    }

    private static bool IsSameDisplay(string screenDeviceName, string displayDeviceName)
    {
        if (string.Equals(screenDeviceName, displayDeviceName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return displayDeviceName.StartsWith(
            screenDeviceName + "\\",
            StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindVirtualDisplayDeviceName()
    {
        for (uint adapterIndex = 0; ; adapterIndex++)
        {
            var adapter = CreateDisplayDevice();
            if (!EnumDisplayDevices(null, adapterIndex, ref adapter, 0))
            {
                break;
            }

            for (uint monitorIndex = 0; ; monitorIndex++)
            {
                var monitor = CreateDisplayDevice();
                if (!EnumDisplayDevices(adapter.DeviceName, monitorIndex, ref monitor, 0))
                {
                    break;
                }

                if (IsVirtualDisplayName(adapter.DeviceString) ||
                    IsVirtualDisplayName(monitor.DeviceString))
                {
                    return monitor.DeviceName;
                }
            }
        }

        return null;
    }

    private static bool IsVirtualDisplayName(string name)
    {
        return name.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("VDD", StringComparison.OrdinalIgnoreCase);
    }

    private static DISPLAY_DEVICE CreateDisplayDevice()
    {
        return new DISPLAY_DEVICE
        {
            cb = Marshal.SizeOf<DISPLAY_DEVICE>()
        };
    }

    private static readonly ImageCodecInfo JpegEncoder =
        ImageCodecInfo.GetImageEncoders()
            .First(encoder => encoder.FormatID == ImageFormat.Jpeg.Guid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(
        string? lpDevice,
        uint iDevNum,
        ref DISPLAY_DEVICE lpDisplayDevice,
        uint dwFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;

        public int StateFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    public void Dispose()
    {
        Stop();
        ResetCaptureResources();
    }
}
