using System.Buffers.Binary;
using System.Collections.Concurrent;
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
    internal const int TargetStreamFps = 60;
    private const int MinimumEncodedDimension = 320;
    private const int MaximumEncodedDimension = 1920;
    private const int MinimumJpegQuality = 20;
    private readonly TcpListener _listener = new(IPAddress.Any, StreamPort);
    private readonly Action<string> _onStatus;
    private CancellationTokenSource? _cancellation;
    private Task? _task;
    private int _quality = 65;
    private int _bandwidthLimitMbps;
    private int _missingDisplayReported;
    private int _captureErrorReported;
    private Rectangle? _captureBounds;
    private Size? _captureSize;
    private CaptureBuffer[]? _captureBuffers;
    private Rectangle? _cachedBounds;
    private long _lastBoundsCheck;
    private static CursorMetrics? _cachedCursorMetrics;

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

    public void Configure()
    {
        Volatile.Write(ref _quality, 65);
        Volatile.Write(ref _bandwidthLimitMbps, 0);
    }

    public void ConfigureStream(int quality, int bandwidthLimitMbps)
    {
        Volatile.Write(ref _quality, Math.Clamp(quality, 0, 100));
        Volatile.Write(
            ref _bandwidthLimitMbps,
            bandwidthLimitMbps is 5 or 15 ? bandwidthLimitMbps : 0);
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

    private static void CaptureScaledScreen(
        Graphics destinationGraphics,
        Rectangle sourceBounds,
        Size destinationSize)
    {
        var sourceDc = GetDC(IntPtr.Zero);
        if (sourceDc == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        IntPtr destinationDc = IntPtr.Zero;
        try
        {
            destinationDc = destinationGraphics.GetHdc();
            var succeeded = destinationSize == sourceBounds.Size
                ? BitBlt(
                    destinationDc,
                    0,
                    0,
                    destinationSize.Width,
                    destinationSize.Height,
                    sourceDc,
                    sourceBounds.Left,
                    sourceBounds.Top,
                    SourceCopy)
                : CaptureScaledBitmap(
                    destinationDc,
                    sourceDc,
                    sourceBounds,
                    destinationSize);
            if (!succeeded)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            DrawCursor(destinationDc, sourceBounds, destinationSize);
        }
        finally
        {
            if (destinationDc != IntPtr.Zero)
            {
                destinationGraphics.ReleaseHdc(destinationDc);
            }
            ReleaseDC(IntPtr.Zero, sourceDc);
        }
    }

    private static void DrawCursor(
        IntPtr destinationDc,
        Rectangle sourceBounds,
        Size destinationSize)
    {
        var cursorInfo = new CURSORINFO
        {
            cbSize = Marshal.SizeOf<CURSORINFO>()
        };
        if (!GetCursorInfo(ref cursorInfo) ||
            (cursorInfo.flags & CursorShowing) == 0 ||
            cursorInfo.hCursor == IntPtr.Zero)
        {
            return;
        }

        var metrics = GetCursorMetrics(cursorInfo.hCursor);
        if (metrics is null)
        {
            return;
        }

        var scaleX = destinationSize.Width / (double)sourceBounds.Width;
        var scaleY = destinationSize.Height / (double)sourceBounds.Height;
        var sourceX = cursorInfo.ptScreenPos.X - sourceBounds.Left;
        var sourceY = cursorInfo.ptScreenPos.Y - sourceBounds.Top;
        var destinationX = (int)Math.Round(
            (sourceX - metrics.Value.HotspotX) * scaleX);
        var destinationY = (int)Math.Round(
            (sourceY - metrics.Value.HotspotY) * scaleY);
        var destinationWidth = Math.Max(1, (int)Math.Round(metrics.Value.Width * scaleX));
        var destinationHeight = Math.Max(1, (int)Math.Round(metrics.Value.Height * scaleY));

        DrawIconEx(
            destinationDc,
            destinationX,
            destinationY,
            cursorInfo.hCursor,
            destinationWidth,
            destinationHeight,
            0,
            IntPtr.Zero,
            DrawIconNormal);
    }

    private static CursorMetrics? GetCursorMetrics(IntPtr cursorHandle)
    {
        if (_cachedCursorMetrics is { } cached &&
            cached.Handle == cursorHandle)
        {
            return cached;
        }

        if (!GetIconInfo(cursorHandle, out var iconInfo))
        {
            return null;
        }

        try
        {
            var bitmapHandle = iconInfo.hbmColor != IntPtr.Zero
                ? iconInfo.hbmColor
                : iconInfo.hbmMask;
            if (bitmapHandle == IntPtr.Zero ||
                GetObject(bitmapHandle, Marshal.SizeOf<BITMAP>(), out var bitmap) == 0)
            {
                return null;
            }

            var height = iconInfo.hbmColor == IntPtr.Zero
                ? bitmap.bmHeight / 2
                : bitmap.bmHeight;
            if (bitmap.bmWidth <= 0 || height <= 0)
            {
                return null;
            }

            var metrics = new CursorMetrics(
                cursorHandle,
                bitmap.bmWidth,
                height,
                iconInfo.xHotspot,
                iconInfo.yHotspot);
            _cachedCursorMetrics = metrics;
            return metrics;
        }
        finally
        {
            if (iconInfo.hbmColor != IntPtr.Zero)
            {
                DeleteObject(iconInfo.hbmColor);
            }
            if (iconInfo.hbmMask != IntPtr.Zero)
            {
                DeleteObject(iconInfo.hbmMask);
            }
        }
    }

    private static bool CaptureScaledBitmap(
        IntPtr destinationDc,
        IntPtr sourceDc,
        Rectangle sourceBounds,
        Size destinationSize)
    {
        const int ColorOnColor = 3;
        if (SetStretchBltMode(destinationDc, ColorOnColor) == 0)
        {
            return false;
        }

        return StretchBlt(
            destinationDc,
            0,
            0,
            destinationSize.Width,
            destinationSize.Height,
            sourceDc,
            sourceBounds.Left,
            sourceBounds.Top,
            sourceBounds.Width,
            sourceBounds.Height,
            SourceCopy);
    }

    private async Task StreamLoopAsync(
        TcpClient client,
        CancellationToken cancellationToken)
    {
        Task<(CapturedFrame? Frame, double CaptureMilliseconds)>? captureTask = null;
        FfmpegNvencEncoder? h264Encoder = null;
        Task? h264OutputTask = null;
        try
        {
            using var stream = client.GetStream();
            client.NoDelay = true;
            client.SendBufferSize = 65_536;
            var clientSupportsH264 =
                await ReadH264HandshakeAsync(stream, cancellationToken);
            var ffmpegPath = clientSupportsH264
                ? FfmpegNvencEncoder.FindAvailableExecutable()
                : null;
            var useH264 = ffmpegPath is not null;
            if (useH264)
            {
                _onStatus("Đang dùng mã hóa H.264 bằng NVIDIA NVENC.");
            }
            else
            {
                _onStatus("Không tìm thấy FFmpeg/NVENC; đang dùng luồng JPEG.");
            }

            if (useH264)
            {
                try
                {
                    var virtualBounds = await WaitForVirtualDisplayBoundsAsync(
                        cancellationToken);
                    if (virtualBounds is { } bounds)
                    {
                        var outputIndex =
                            FfmpegNvencEncoder.FindDesktopDuplicationOutputIndex(
                                ffmpegPath!,
                                bounds.Size);
                        if (outputIndex is { } index)
                        {
                            _onStatus(
                                $"Đang dùng DXGI Desktop Duplication output {index} " +
                                "và NVIDIA NVENC.");
                            await StreamDesktopDuplicationAsync(
                                stream,
                                ffmpegPath!,
                                index,
                                bounds.Size,
                                cancellationToken);
                            return;
                        }
                    }

                    _onStatus(
                        "DXGI không hỗ trợ virtual display này; chuyển về GDI/NVENC.");
                }
                catch (Exception ex) when (
                    ex is InvalidOperationException or
                    InvalidDataException or
                    Win32Exception)
                {
                    _onStatus($"DXGI capture không dùng được; chuyển về GDI/NVENC: {ex.Message}");
                }
            }

            var performance = new StreamPerformanceWindow(useH264);
            var nextBufferIndex = 0;
            captureTask = CreateCaptureTask(nextBufferIndex, useH264);
            var activeQuality = -1;
            var activeBandwidthLimit = -1;
            var activeFrameSize = Size.Empty;
            var lastEncoderConfigurationAt = 0L;
            ConcurrentQueue<(double CaptureMilliseconds, long SubmittedAt)>?
                encoderCaptureTimes = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                if (h264OutputTask is { IsCompleted: true })
                {
                    await h264OutputTask;
                }

                var frameStart = Stopwatch.GetTimestamp();
                var (capturedFrame, captureMilliseconds) = await captureTask;
                if (capturedFrame is null)
                {
                    if (h264Encoder is null)
                    {
                        var keepAlive = new byte[sizeof(int)];
                        BinaryPrimitives.WriteInt32BigEndian(keepAlive, 0);
                        await stream.WriteAsync(keepAlive, cancellationToken);
                    }
                    await Task.Delay(500, cancellationToken);
                    nextBufferIndex = 0;
                    captureTask = CreateCaptureTask(nextBufferIndex, useH264);
                    continue;
                }

                nextBufferIndex = 1 - capturedFrame.BufferIndex;
                captureTask = CreateCaptureTask(nextBufferIndex, useH264);

                if (useH264)
                {
                    var quality = Volatile.Read(ref _quality);
                    var bandwidthLimit = Volatile.Read(ref _bandwidthLimitMbps);
                    var frameSize = capturedFrame.Buffer.Bitmap.Size;
                    var sizeChanged = frameSize != activeFrameSize;
                    var settingsChanged =
                        quality != activeQuality ||
                        bandwidthLimit != activeBandwidthLimit;
                    var settingsDebounced =
                        lastEncoderConfigurationAt == 0 ||
                        Stopwatch.GetElapsedTime(lastEncoderConfigurationAt)
                            .TotalMilliseconds >= 500;
                    if (h264Encoder is null ||
                        sizeChanged ||
                        (settingsChanged && settingsDebounced))
                    {
                        if (h264Encoder is not null)
                        {
                            h264Encoder.Dispose();
                            h264Encoder = null;
                            if (h264OutputTask is not null)
                            {
                                await h264OutputTask;
                                h264OutputTask = null;
                            }
                        }

                        try
                        {
                            h264Encoder = FfmpegNvencEncoder.Start(
                                ffmpegPath!,
                                capturedFrame.Buffer.Bitmap.Size,
                                quality,
                                bandwidthLimit);
                        }
                        catch (Exception ex) when (
                            ex is InvalidOperationException or Win32Exception or IOException)
                        {
                            if (activeQuality >= 0)
                            {
                                throw new InvalidOperationException(
                                    "Không thể khởi động lại NVENC khi đổi cấu hình stream.",
                                    ex);
                            }

                            _onStatus(
                                $"Không khởi động được NVENC, chuyển sang JPEG: {ex.Message}");
                            useH264 = false;
                            performance = new StreamPerformanceWindow(false);
                        }

                        if (h264Encoder is not null)
                        {
                            activeQuality = quality;
                            activeBandwidthLimit = bandwidthLimit;
                            activeFrameSize = frameSize;
                            lastEncoderConfigurationAt = Stopwatch.GetTimestamp();
                            encoderCaptureTimes =
                                new ConcurrentQueue<(double CaptureMilliseconds, long SubmittedAt)>();
                            var streamHeader = new byte[3 * sizeof(int)];
                            BinaryPrimitives.WriteInt32BigEndian(streamHeader, -1);
                            BinaryPrimitives.WriteInt32BigEndian(
                                streamHeader.AsSpan(sizeof(int)),
                                frameSize.Width);
                            BinaryPrimitives.WriteInt32BigEndian(
                                streamHeader.AsSpan(2 * sizeof(int)),
                                frameSize.Height);
                            await stream.WriteAsync(streamHeader, cancellationToken);
                            var encoderPerformance = new StreamPerformanceWindow(true);
                            performance = encoderPerformance;
                            var captureTimes = encoderCaptureTimes;
                            h264OutputTask = h264Encoder.PumpAccessUnitsAsync(
                                async accessUnit =>
                                {
                                    var frameCaptureMilliseconds = 0d;
                                    var encodePipelineMilliseconds = 0d;
                                    if (captureTimes!.TryDequeue(out var frameTiming))
                                    {
                                        frameCaptureMilliseconds =
                                            frameTiming.CaptureMilliseconds;
                                        encodePipelineMilliseconds =
                                            Stopwatch.GetElapsedTime(frameTiming.SubmittedAt)
                                                .TotalMilliseconds;
                                    }
                                    var sendStart = Stopwatch.GetTimestamp();
                                    var frameHeader = new byte[sizeof(int)];
                                    BinaryPrimitives.WriteInt32BigEndian(
                                        frameHeader,
                                        accessUnit.Length);
                                    await stream.WriteAsync(frameHeader, cancellationToken);
                                    await stream.WriteAsync(accessUnit, cancellationToken);
                                    var sendMilliseconds =
                                        Stopwatch.GetElapsedTime(sendStart).TotalMilliseconds;
                                    encoderPerformance.Record(
                                        frameCaptureMilliseconds,
                                        encodePipelineMilliseconds,
                                        sendMilliseconds,
                                        accessUnit.Length);
                                    var report = encoderPerformance.TakeReportIfDue();
                                    if (report is not null)
                                    {
                                        _onStatus(report);
                                    }
                                },
                                cancellationToken);
                        }
                    }

                    if (h264Encoder is not null)
                    {
                        encoderCaptureTimes!.Enqueue((
                            captureMilliseconds,
                            Stopwatch.GetTimestamp()));
                        try
                        {
                            await h264Encoder.WriteFrameAsync(
                                capturedFrame.Buffer.Bitmap,
                                cancellationToken);
                        }
                        finally
                        {
                            capturedFrame.Buffer.UseGate.Release();
                        }

                        if (h264OutputTask is { IsCompleted: true })
                        {
                            await h264OutputTask;
                        }
                    }
                    else
                    {
                        var encodeTask = Task.Run(() => EncodeJpeg(capturedFrame));
                        var encodedFrame = await encodeTask;
                        var sendMilliseconds = await SendJpegFrameAsync(
                            stream,
                            encodedFrame,
                            cancellationToken);
                        performance.Record(
                            captureMilliseconds,
                            encodedFrame.EncodeMilliseconds,
                            sendMilliseconds,
                            encodedFrame.Length);
                    }
                }
                else
                {
                    var encodeTask = Task.Run(() => EncodeJpeg(capturedFrame));
                    var encodedFrame = await encodeTask;
                    var sendMilliseconds = await SendJpegFrameAsync(
                        stream,
                        encodedFrame,
                        cancellationToken);
                    performance.Record(
                        captureMilliseconds,
                        encodedFrame.EncodeMilliseconds,
                        sendMilliseconds,
                        encodedFrame.Length);
                    var report = performance.TakeReportIfDue();
                    if (report is not null)
                    {
                        _onStatus(report);
                    }
                }

                var elapsed = Stopwatch.GetElapsedTime(frameStart);
                var remaining = 1_000d / TargetStreamFps - elapsed.TotalMilliseconds;
                if (remaining > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(remaining), cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidDataException ex)
        {
            _onStatus($"Luồng NVENC không hợp lệ: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _onStatus($"Lỗi mã hóa H.264 bằng NVENC: {ex.Message}");
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        finally
        {
            if (captureTask is not null)
            {
                var (pendingFrame, _) = await captureTask;
                pendingFrame?.Buffer.UseGate.Release();
            }

            h264Encoder?.Dispose();
            if (h264OutputTask is not null)
            {
                try
                {
                    await h264OutputTask;
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task<Rectangle?> WaitForVirtualDisplayBoundsAsync(
        CancellationToken cancellationToken)
    {
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bounds = FindVirtualDisplayBoundsNow();
            if (bounds is not null)
            {
                return bounds;
            }
            await Task.Delay(100, cancellationToken);
        }
        return null;
    }

    private async Task StreamDesktopDuplicationAsync(
        NetworkStream stream,
        string ffmpegPath,
        int outputIndex,
        Size frameSize,
        CancellationToken cancellationToken)
    {
        FfmpegNvencEncoder? encoder = null;
        Task? outputTask = null;
        var performance = new StreamPerformanceWindow(
            hardwareEncoder: true,
            directCapture: true);
        var activeQuality = -1;
        var activeBandwidthLimit = -1;
        var lastEncoderConfigurationAt = 0L;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (encoder is null)
                {
                    activeQuality = Volatile.Read(ref _quality);
                    activeBandwidthLimit = Volatile.Read(ref _bandwidthLimitMbps);
                    lastEncoderConfigurationAt = Stopwatch.GetTimestamp();
                    encoder = FfmpegNvencEncoder.StartDesktopDuplication(
                        ffmpegPath,
                        outputIndex,
                        frameSize,
                        activeQuality,
                        activeBandwidthLimit);

                    var firstAccessUnit = new TaskCompletionSource<byte[]>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    var streamHeaderSent = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    outputTask = encoder.PumpAccessUnitsAsync(
                        async accessUnit =>
                        {
                            if (firstAccessUnit.TrySetResult(accessUnit))
                            {
                                return;
                            }
                            await streamHeaderSent.Task.WaitAsync(cancellationToken);
                            await SendH264AccessUnitAsync(
                                stream,
                                accessUnit,
                                performance,
                                cancellationToken);
                        },
                        cancellationToken);

                    var firstFrameTimeout = Task.Delay(
                        TimeSpan.FromSeconds(3),
                        cancellationToken);
                    var firstFrameResult = await Task.WhenAny(
                        firstAccessUnit.Task,
                        outputTask,
                        firstFrameTimeout);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    if (!firstAccessUnit.Task.IsCompleted)
                    {
                        if (outputTask.IsCompleted)
                        {
                            await outputTask;
                        }
                        throw new InvalidOperationException(
                            "DXGI không phát được frame đầu trong 3 giây.");
                    }

                    await SendH264StreamHeaderAsync(stream, frameSize, cancellationToken);
                    try
                    {
                        await SendH264AccessUnitAsync(
                            stream,
                            await firstAccessUnit.Task,
                            performance,
                            cancellationToken);
                        streamHeaderSent.TrySetResult(true);
                    }
                    catch
                    {
                        streamHeaderSent.TrySetCanceled();
                        throw;
                    }
                    continue;
                }

                if (outputTask is { IsCompleted: true })
                {
                    await outputTask;
                    throw new InvalidOperationException(
                        "DXGI/NVENC dừng khi luồng vẫn đang kết nối.");
                }

                var quality = Volatile.Read(ref _quality);
                var bandwidthLimit = Volatile.Read(ref _bandwidthLimitMbps);
                var settingsChanged =
                    quality != activeQuality ||
                    bandwidthLimit != activeBandwidthLimit;
                var settingsDebounced =
                    Stopwatch.GetElapsedTime(lastEncoderConfigurationAt)
                        .TotalMilliseconds >= 500;
                if (settingsChanged && settingsDebounced)
                {
                    await StopDesktopDuplicationEncoderAsync(encoder, outputTask);
                    encoder = null;
                    outputTask = null;
                    continue;
                }

                await Task.Delay(50, cancellationToken);
            }
        }
        finally
        {
            if (encoder is not null)
            {
                await StopDesktopDuplicationEncoderAsync(encoder, outputTask);
            }
        }
    }

    private static async Task StopDesktopDuplicationEncoderAsync(
        FfmpegNvencEncoder encoder,
        Task? outputTask)
    {
        encoder.Dispose();
        if (outputTask is null)
        {
            return;
        }
        try
        {
            await outputTask;
        }
        catch (Exception ex) when (
            ex is OperationCanceledException or
            IOException or
            InvalidOperationException or
            ObjectDisposedException)
        {
        }
    }

    private static async Task SendH264StreamHeaderAsync(
        NetworkStream stream,
        Size frameSize,
        CancellationToken cancellationToken)
    {
        var streamHeader = new byte[3 * sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(streamHeader, -1);
        BinaryPrimitives.WriteInt32BigEndian(
            streamHeader.AsSpan(sizeof(int)),
            frameSize.Width);
        BinaryPrimitives.WriteInt32BigEndian(
            streamHeader.AsSpan(2 * sizeof(int)),
            frameSize.Height);
        await stream.WriteAsync(streamHeader, cancellationToken);
    }

    private async Task SendH264AccessUnitAsync(
        NetworkStream stream,
        byte[] accessUnit,
        StreamPerformanceWindow performance,
        CancellationToken cancellationToken)
    {
        var sendStart = Stopwatch.GetTimestamp();
        var frameHeader = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(frameHeader, accessUnit.Length);
        await stream.WriteAsync(frameHeader, cancellationToken);
        await stream.WriteAsync(accessUnit, cancellationToken);
        performance.Record(
            captureMilliseconds: 0,
            encodeMilliseconds: 0,
            sendMilliseconds: Stopwatch.GetElapsedTime(sendStart).TotalMilliseconds,
            frameLength: accessUnit.Length);
        var report = performance.TakeReportIfDue();
        if (report is not null)
        {
            _onStatus(report);
        }
    }

    private static async Task<double> SendJpegFrameAsync(
        NetworkStream stream,
        EncodedFrame encodedFrame,
        CancellationToken cancellationToken)
    {
        if (encodedFrame.Length == 0)
        {
            return 0;
        }

        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, encodedFrame.Length);
        var sendStart = Stopwatch.GetTimestamp();
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(
            encodedFrame.Data.AsMemory(0, encodedFrame.Length),
            cancellationToken);
        return Stopwatch.GetElapsedTime(sendStart).TotalMilliseconds;
    }

    private static async Task<bool> ReadH264HandshakeAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        using var handshakeTimeout =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeTimeout.CancelAfter(TimeSpan.FromMilliseconds(300));
        var buffer = new byte[1];
        try
        {
            var bytesRead = await stream.ReadAsync(buffer, handshakeTimeout.Token);
            return bytesRead == 1 && buffer[0] == H264Handshake;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private Task<(CapturedFrame? Frame, double CaptureMilliseconds)> CreateCaptureTask(
        int bufferIndex,
        bool fullResolution)
    {
        return Task.Run(() =>
        {
            var frame = CaptureFrame(bufferIndex, fullResolution, out var captureMilliseconds);
            return (frame, captureMilliseconds);
        });
    }

    private CapturedFrame? CaptureFrame(
        int bufferIndex,
        bool fullResolution,
        out double captureMilliseconds)
    {
        captureMilliseconds = 0;
        CaptureBuffer? captureBuffer = null;
        var bufferAcquired = false;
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
            var qualitySetting = Volatile.Read(ref _quality);
            var maxDimension = fullResolution
                ? Math.Max(bounds.Value.Width, bounds.Value.Height)
                : MinimumEncodedDimension +
                (MaximumEncodedDimension - MinimumEncodedDimension) * qualitySetting / 100;
            var bandwidthLimit = Volatile.Read(ref _bandwidthLimitMbps);
            if (!fullResolution && bandwidthLimit == 5)
            {
                maxDimension = Math.Min(maxDimension, 800);
            }
            else if (!fullResolution && bandwidthLimit == 15)
            {
                maxDimension = Math.Min(maxDimension, 1600);
            }

            var encodedSize = GetEncodedSize(bounds.Value.Size, maxDimension);
            if (_captureBuffers is null ||
                _captureBounds != bounds ||
                _captureSize != encodedSize)
            {
                ResetCaptureResources();
                _captureBounds = bounds;
                _captureSize = encodedSize;
                _captureBuffers =
                [
                    new CaptureBuffer(encodedSize),
                    new CaptureBuffer(encodedSize)
                ];
            }

            captureBuffer = _captureBuffers[bufferIndex];
            captureBuffer.UseGate.Wait();
            bufferAcquired = true;
            var captureStart = Stopwatch.GetTimestamp();
            CaptureScaledScreen(captureBuffer.Graphics, bounds.Value, encodedSize);
            captureMilliseconds = Stopwatch.GetElapsedTime(captureStart).TotalMilliseconds;
            return new CapturedFrame(
                captureBuffer,
                bufferIndex,
                qualitySetting,
                bandwidthLimit);
        }
        catch (Win32Exception ex)
        {
            if (bufferAcquired)
            {
                captureBuffer!.UseGate.Release();
            }
            ReportCaptureError(ex);
            return null;
        }
        catch (ExternalException ex)
        {
            if (bufferAcquired)
            {
                captureBuffer!.UseGate.Release();
            }
            ReportCaptureError(ex);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            if (bufferAcquired)
            {
                captureBuffer!.UseGate.Release();
            }
            ReportCaptureError(ex);
            return null;
        }
    }

    private EncodedFrame EncodeJpeg(CapturedFrame frame)
    {
        var encodeMilliseconds = 0d;
        Bitmap? resizedBitmap = null;
        Graphics? resizedGraphics = null;
        try
        {
            var jpegQuality = 35L + (55L * frame.QualitySetting / 100);
            if (frame.BandwidthLimitMbps == 5)
            {
                jpegQuality = Math.Min(jpegQuality, 55);
            }
            else if (frame.BandwidthLimitMbps == 15)
            {
                jpegQuality = Math.Min(jpegQuality, 70);
            }

            var maxFrameBytes = frame.BandwidthLimitMbps == 0
                ? int.MaxValue
                : (int)(frame.BandwidthLimitMbps * 1_000_000d / 8 / TargetStreamFps * 0.95);
            var maxDimension = Math.Max(
                frame.Buffer.Bitmap.Width,
                frame.Buffer.Bitmap.Height);
            for (var attempt = 0; attempt < 6; attempt++)
            {
                var encodedBitmap = frame.Buffer.Bitmap;
                var encodedSize = GetEncodedSize(frame.Buffer.Bitmap.Size, maxDimension);
                if (encodedSize != frame.Buffer.Bitmap.Size)
                {
                    if (resizedBitmap is null || resizedBitmap.Size != encodedSize)
                    {
                        resizedGraphics?.Dispose();
                        resizedBitmap?.Dispose();
                        resizedBitmap = new Bitmap(encodedSize.Width, encodedSize.Height);
                        resizedGraphics = Graphics.FromImage(resizedBitmap);
                        resizedGraphics.InterpolationMode =
                            System.Drawing.Drawing2D.InterpolationMode.Low;
                    }
                    resizedGraphics!.DrawImage(
                        frame.Buffer.Bitmap,
                        new Rectangle(Point.Empty, encodedSize),
                        new Rectangle(Point.Empty, frame.Buffer.Bitmap.Size),
                        GraphicsUnit.Pixel);
                    encodedBitmap = resizedBitmap;
                }

                frame.Buffer.Output.SetLength(0);
                frame.Buffer.Output.Position = 0;
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, jpegQuality);
                var encodeStart = Stopwatch.GetTimestamp();
                encodedBitmap.Save(frame.Buffer.Output, JpegEncoder, parameters);
                encodeMilliseconds += Stopwatch.GetElapsedTime(encodeStart).TotalMilliseconds;
                var frameLength = checked((int)frame.Buffer.Output.Length);
                if (frameLength <= maxFrameBytes)
                {
                    return new EncodedFrame(
                        frame.Buffer.Output.ToArray(),
                        frameLength,
                        encodeMilliseconds);
                }

                jpegQuality = Math.Max(MinimumJpegQuality, jpegQuality - 10);
                maxDimension = Math.Max(MinimumEncodedDimension, maxDimension * 3 / 4);
            }

            return new EncodedFrame(Array.Empty<byte>(), 0, encodeMilliseconds);
        }
        catch (ExternalException ex)
        {
            ReportCaptureError(ex);
            return new EncodedFrame(Array.Empty<byte>(), 0, encodeMilliseconds);
        }
        catch (InvalidOperationException ex)
        {
            ReportCaptureError(ex);
            return new EncodedFrame(Array.Empty<byte>(), 0, encodeMilliseconds);
        }
        finally
        {
            resizedGraphics?.Dispose();
            resizedBitmap?.Dispose();
            frame.Buffer.UseGate.Release();
        }
    }

    private sealed class StreamPerformanceWindow
    {
        private const double ReportIntervalSeconds = 5;
        private readonly bool _hardwareEncoder;
        private readonly bool _directCapture;
        private long _startedAt = Stopwatch.GetTimestamp();
        private int _frames;
        private int _droppedFrames;
        private long _bytesSent;
        private double _captureTotal;
        private double _captureMaximum;
        private double _encodeTotal;
        private double _encodeMaximum;
        private double _sendTotal;
        private double _sendMaximum;

        public StreamPerformanceWindow(
            bool hardwareEncoder,
            bool directCapture = false)
        {
            _hardwareEncoder = hardwareEncoder;
            _directCapture = directCapture;
        }

        public void Record(
            double captureMilliseconds,
            double encodeMilliseconds,
            double sendMilliseconds,
            int frameLength)
        {
            _frames++;
            if (frameLength == 0)
            {
                _droppedFrames++;
            }
            else
            {
                _bytesSent += frameLength;
            }

            _captureTotal += captureMilliseconds;
            _captureMaximum = Math.Max(_captureMaximum, captureMilliseconds);
            _encodeTotal += encodeMilliseconds;
            _encodeMaximum = Math.Max(_encodeMaximum, encodeMilliseconds);
            _sendTotal += sendMilliseconds;
            _sendMaximum = Math.Max(_sendMaximum, sendMilliseconds);
        }

        public string? TakeReportIfDue()
        {
            var elapsedSeconds = Stopwatch.GetElapsedTime(_startedAt).TotalSeconds;
            if (elapsedSeconds < ReportIntervalSeconds)
            {
                return null;
            }

            var frameCount = Math.Max(_frames, 1);
            if (_directCapture)
            {
                var directReport = string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "DXGI/NVENC direct: {0:F1} FPS, send {1:F1}/{2:F1} ms avg/max, " +
                    "{3:F2} Mbps",
                    _frames / elapsedSeconds,
                    _sendTotal / frameCount,
                    _sendMaximum,
                    _bytesSent * 8d / elapsedSeconds / 1_000_000d);
                _startedAt = Stopwatch.GetTimestamp();
                _frames = 0;
                _droppedFrames = 0;
                _bytesSent = 0;
                _captureTotal = 0;
                _captureMaximum = 0;
                _encodeTotal = 0;
                _encodeMaximum = 0;
                _sendTotal = 0;
                _sendMaximum = 0;
                return directReport;
            }

            var encoderStatistics = _hardwareEncoder
                ? string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "H.264/NVENC pipeline {0:F1}/{1:F1} ms avg/max, ",
                    _encodeTotal / frameCount,
                    _encodeMaximum)
                : string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "JPEG {0:F1}/{1:F1} ms avg/max, ",
                    _encodeTotal / frameCount,
                    _encodeMaximum);
            var report = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "Stream perf: {0:F1} FPS, capture+scale {1:F1}/{2:F1} ms avg/max, " +
                "{3}send {4:F1}/{5:F1} ms avg/max, {6:F2} Mbps, dropped {7}",
                _frames / elapsedSeconds,
                _captureTotal / frameCount,
                _captureMaximum,
                encoderStatistics,
                _sendTotal / frameCount,
                _sendMaximum,
                _bytesSent * 8d / elapsedSeconds / 1_000_000d,
                _droppedFrames);

            _startedAt = Stopwatch.GetTimestamp();
            _frames = 0;
            _droppedFrames = 0;
            _bytesSent = 0;
            _captureTotal = 0;
            _captureMaximum = 0;
            _encodeTotal = 0;
            _encodeMaximum = 0;
            _sendTotal = 0;
            _sendMaximum = 0;
            return report;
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
        if (_captureBuffers is not null)
        {
            foreach (var buffer in _captureBuffers)
            {
                buffer.UseGate.Wait();
                try
                {
                    buffer.Dispose();
                }
                finally
                {
                    buffer.UseGate.Release();
                }
            }
        }

        _captureBuffers = null;
        _captureBounds = null;
        _captureSize = null;
    }

    private static Size GetEncodedSize(Size captureSize, int maxDimension)
    {
        var scale = Math.Min(1d, (double)maxDimension /
            Math.Max(captureSize.Width, captureSize.Height));
        return new Size(
            Math.Max(1, (int)Math.Round(captureSize.Width * scale)),
            Math.Max(1, (int)Math.Round(captureSize.Height * scale)));
    }

    private sealed class CaptureBuffer : IDisposable
    {
        public CaptureBuffer(Size size)
        {
            Bitmap = new Bitmap(size.Width, size.Height);
            Graphics = Graphics.FromImage(Bitmap);
            Output = new MemoryStream();
        }

        public Bitmap Bitmap { get; }
        public Graphics Graphics { get; }
        public MemoryStream Output { get; }
        public SemaphoreSlim UseGate { get; } = new(1, 1);

        public void Dispose()
        {
            Graphics.Dispose();
            Bitmap.Dispose();
            Output.Dispose();
        }
    }

    private sealed record CapturedFrame(
        CaptureBuffer Buffer,
        int BufferIndex,
        int QualitySetting,
        int BandwidthLimitMbps);

    private sealed record EncodedFrame(
        byte[] Data,
        int Length,
        double EncodeMilliseconds);

    private readonly record struct CursorMetrics(
        IntPtr Handle,
        int Width,
        int Height,
        uint HotspotX,
        uint HotspotY);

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

    internal static string? FindVirtualDisplayDeviceName()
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
                    return adapter.DeviceName;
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

    private const uint SourceCopy = 0x00CC0020;
    private const byte H264Handshake = 0x48;
    private const int CursorShowing = 0x00000001;
    private const uint DrawIconNormal = 0x00000003;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr window, IntPtr deviceContext);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(
        IntPtr destination,
        int destinationX,
        int destinationY,
        int width,
        int height,
        IntPtr source,
        int sourceX,
        int sourceY,
        uint rasterOperation);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(
        IntPtr destination,
        int destinationX,
        int destinationY,
        int destinationWidth,
        int destinationHeight,
        IntPtr source,
        int sourceX,
        int sourceY,
        int sourceWidth,
        int sourceHeight,
        uint rasterOperation);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int SetStretchBltMode(IntPtr deviceContext, int mode);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CURSORINFO cursorInfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr icon, out ICONINFO iconInfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(
        IntPtr deviceContext,
        int x,
        int y,
        IntPtr icon,
        int width,
        int height,
        uint step,
        IntPtr brush,
        uint flags);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW", SetLastError = true)]
    private static extern int GetObject(
        IntPtr handle,
        int size,
        out BITMAP bitmap);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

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
