package com.remoteview.client

import android.content.ContentValues
import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.media.MediaCodec
import android.media.MediaFormat
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.SystemClock
import android.provider.MediaStore
import android.util.Log
import android.view.Surface
import java.io.DataInputStream
import java.io.File
import java.io.IOException
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.time.Instant
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

class StreamReceiver(
    context: Context,
    private val performanceLogFile: File
) {
    private val appContext = context.applicationContext
    @Volatile
    private var socket: Socket? = null
    @Volatile
    private var stopping = false
    private val decoder = Executors.newSingleThreadExecutor()
    private val performanceLogWriter = Executors.newSingleThreadExecutor()
    private val heartbeatScheduler: ScheduledExecutorService =
        Executors.newSingleThreadScheduledExecutor()
    private val pendingFrame = AtomicReference<ByteArray?>()
    private val decoderRunning = AtomicBoolean()
    private val performanceLock = Any()
    private var performanceWindowStartedAt = SystemClock.elapsedRealtimeNanos()
    private var receivedFrames = 0
    private var receivedBytes = 0L
    private var totalReadNanos = 0L
    private var maximumReadNanos = 0L
    private var decodedFrames = 0
    private var totalDecodeNanos = 0L
    private var maximumDecodeNanos = 0L
    private var replacedFrames = 0
    private var publicPerformanceLogUri: Uri? = null

    init {
        performanceLogWriter.execute {
            val header =
                "Session started: ${Instant.now()}\nFile: ${performanceLogFile.absolutePath}\n"
            try {
                val parent = performanceLogFile.parentFile
                if (parent != null && !parent.exists() && !parent.mkdirs()) {
                    throw IOException("Không tạo được thư mục log: ${parent.absolutePath}")
                }
                performanceLogFile.writeText(header)
            } catch (ex: IOException) {
                Log.e(LOG_TAG, "Không ghi được file log hiệu năng", ex)
            } catch (ex: SecurityException) {
                Log.e(LOG_TAG, "Không có quyền ghi file log hiệu năng", ex)
            }
            try {
                createPublicPerformanceLog(header)
            } catch (ex: IOException) {
                Log.e(LOG_TAG, "Không thể tạo log hiệu năng trong thư mục Downloads", ex)
            } catch (ex: SecurityException) {
                Log.e(LOG_TAG, "Không có quyền tạo log hiệu năng trong Downloads", ex)
            }
        }
    }

    fun receive(
        host: HostInfo,
        videoSurfaceProvider: () -> Surface?,
        onFrame: (Bitmap) -> Unit,
        onVideoFrameRendered: () -> Unit,
        onVideoModeChanged: (Boolean) -> Unit,
        onBytesReceived: (Int) -> Unit,
        onError: (Exception) -> Unit
    ) {
        if (stopping) {
            return
        }
        val currentSocket = Socket()
        socket = currentSocket
        var videoDecoder: H264SurfaceDecoder? = null
        var videoWidth = 0
        var videoHeight = 0
        try {
            if (stopping) {
                return
            }
            currentSocket.connect(InetSocketAddress(host.address, 5003), 5_000)
            currentSocket.soTimeout = 10_000
            currentSocket.tcpNoDelay = true
            currentSocket.receiveBufferSize = 131_072
            val initialVideoSurface = awaitVideoSurface(
                videoSurfaceProvider,
                VIDEO_SURFACE_WAIT_TIMEOUT_MS
            )
            if (initialVideoSurface != null) {
                currentSocket.getOutputStream().write(H264_HANDSHAKE)
            } else {
                Log.w(LOG_TAG, "TextureView chưa sẵn sàng; dùng luồng JPEG")
            }
            heartbeatScheduler.scheduleAtFixedRate(
                {
                    try {
                        ConnectionRequester.heartbeat(host)
                    } catch (ex: Exception) {
                        Log.w(LOG_TAG, "Heartbeat host thất bại: ${ex.message}")
                    }
                },
                0,
                HEARTBEAT_INTERVAL_SECONDS,
                TimeUnit.SECONDS
            )
            val input = DataInputStream(currentSocket.getInputStream())
            while (true) {
                val length = input.readInt()
                if (length == H264_STREAM_HEADER) {
                    val width = input.readInt()
                    val height = input.readInt()
                    if (width !in 1..8192 || height !in 1..8192) {
                        throw IllegalStateException("Kích thước video H.264 không hợp lệ")
                    }
                    videoDecoder?.close()
                    videoDecoder = null
                    videoWidth = width
                    videoHeight = height
                    onVideoModeChanged(true)
                    continue
                }
                if (length == 0) {
                    continue
                }
                if (length !in 1..16_000_000) {
                    throw IllegalStateException("Frame stream không hợp lệ")
                }

                val readStartedAt = SystemClock.elapsedRealtimeNanos()
                val frame = ByteArray(length)
                input.readFully(frame)
                val readDurationNanos =
                    SystemClock.elapsedRealtimeNanos() - readStartedAt
                onBytesReceived(frame.size)
                if (videoWidth > 0) {
                    val decodeStartedAt = SystemClock.elapsedRealtimeNanos()
                    val decoder = videoDecoder ?: H264SurfaceDecoder.create(
                        awaitVideoSurface(
                            videoSurfaceProvider,
                            VIDEO_SURFACE_WAIT_TIMEOUT_MS
                        ) ?: throw IllegalStateException(
                            "TextureView không sẵn sàng để hiển thị H.264"
                        ),
                        videoWidth,
                        videoHeight,
                        frame
                    ).also { videoDecoder = it }
                    decoder.decode(frame, onVideoFrameRendered)
                    logPerformance(
                        receivedBytes = frame.size,
                        readDurationNanos = readDurationNanos,
                        decodeDurationNanos =
                            SystemClock.elapsedRealtimeNanos() - decodeStartedAt
                    )?.let(::writePerformanceLog)
                } else {
                    val wasReplaced = pendingFrame.getAndSet(frame) != null
                    logPerformance(
                        receivedBytes = frame.size,
                        readDurationNanos = readDurationNanos,
                        replacedFrame = wasReplaced
                    )?.let(::writePerformanceLog)
                    scheduleDecode(onFrame, onError)
                }
            }
        } catch (ex: Exception) {
            if (!stopping) {
                onError(ex)
            }
        } finally {
            videoDecoder?.close()
            if (videoWidth > 0) {
                onVideoModeChanged(false)
            }
            currentSocket.close()
            socket = null
        }
    }

    fun stop() {
        stopping = true
        socket?.close()
        pendingFrame.set(null)
        decoder.shutdownNow()
        heartbeatScheduler.shutdownNow()
        logPerformance(force = true)?.let(::writePerformanceLog)
        performanceLogWriter.shutdown()
    }

    private fun scheduleDecode(
        onFrame: (Bitmap) -> Unit,
        onError: (Exception) -> Unit
    ) {
        if (stopping || !decoderRunning.compareAndSet(false, true)) {
            return
        }

        try {
            decoder.execute {
                try {
                    while (!stopping) {
                        val jpeg = pendingFrame.getAndSet(null) ?: break
                        val decodeStartedAt = SystemClock.elapsedRealtimeNanos()
                        val bitmap = decodeFrame(jpeg)
                        logPerformance(
                            decodeDurationNanos =
                                SystemClock.elapsedRealtimeNanos() - decodeStartedAt
                        )?.let(::writePerformanceLog)
                        if (stopping) {
                            bitmap.recycle()
                            break
                        }
                        onFrame(bitmap)
                    }
                } catch (ex: Exception) {
                    if (!stopping) {
                        onError(ex)
                    }
                } finally {
                    decoderRunning.set(false)
                    if (pendingFrame.get() != null) {
                        scheduleDecode(onFrame, onError)
                    }
                }
            }
        } catch (ex: RejectedExecutionException) {
            decoderRunning.set(false)
        }
    }

    private fun decodeFrame(jpeg: ByteArray): Bitmap {
        val options = BitmapFactory.Options().apply {
            inPreferredConfig = Bitmap.Config.RGB_565
            inDither = false
        }
        return BitmapFactory.decodeByteArray(jpeg, 0, jpeg.size, options)
            ?: throw IllegalStateException("Không giải mã được frame")
    }

    private fun awaitVideoSurface(
        videoSurfaceProvider: () -> Surface?,
        timeoutMillis: Long
    ): Surface? {
        val deadline = SystemClock.elapsedRealtime() + timeoutMillis
        while (!stopping && SystemClock.elapsedRealtime() < deadline) {
            videoSurfaceProvider()?.takeIf { it.isValid }?.let { return it }
            Thread.sleep(VIDEO_SURFACE_POLL_INTERVAL_MS)
        }
        return videoSurfaceProvider()?.takeIf { it.isValid }
    }

    private fun logPerformance(
        receivedBytes: Int = 0,
        readDurationNanos: Long = 0,
        decodeDurationNanos: Long = 0,
        replacedFrame: Boolean = false,
        force: Boolean = false
    ): String? {
        synchronized(performanceLock) {
            if (readDurationNanos > 0) {
                this.receivedFrames++
                this.receivedBytes += receivedBytes
                totalReadNanos += readDurationNanos
                maximumReadNanos = maxOf(maximumReadNanos, readDurationNanos)
            }
            if (decodeDurationNanos > 0) {
                decodedFrames++
                totalDecodeNanos += decodeDurationNanos
                maximumDecodeNanos = maxOf(maximumDecodeNanos, decodeDurationNanos)
            }
            if (replacedFrame) {
                replacedFrames++
            }

            val now = SystemClock.elapsedRealtimeNanos()
            val elapsedNanos = now - performanceWindowStartedAt
            if (!force && elapsedNanos < PERFORMANCE_LOG_INTERVAL_NANOS) {
                return null
            }
            if (receivedFrames == 0 && decodedFrames == 0) {
                return null
            }

            val elapsedSeconds = elapsedNanos / 1_000_000_000.0
            val readCount = maxOf(receivedFrames, 1)
            val decodeCount = maxOf(decodedFrames, 1)
            val report = String.format(
                Locale.US,
                "Stream perf: recv %.1f FPS, read %.1f/%.1f ms avg/max, " +
                    "decode %.1f FPS %.1f/%.1f ms avg/max, %.2f Mbps, replaced %d",
                receivedFrames / elapsedSeconds,
                totalReadNanos / readCount / 1_000_000.0,
                maximumReadNanos / 1_000_000.0,
                decodedFrames / elapsedSeconds,
                totalDecodeNanos / decodeCount / 1_000_000.0,
                maximumDecodeNanos / 1_000_000.0,
                receivedBytes * 8.0 / elapsedSeconds / 1_000_000.0,
                replacedFrames
            )

            performanceWindowStartedAt = now
            this.receivedFrames = 0
            this.receivedBytes = 0
            totalReadNanos = 0
            maximumReadNanos = 0
            decodedFrames = 0
            totalDecodeNanos = 0
            maximumDecodeNanos = 0
            replacedFrames = 0
            return report
        }
    }

    private fun writePerformanceLog(report: String) {
        try {
            performanceLogWriter.execute {
                val line = "${Instant.now()} $report\n"
                try {
                    performanceLogFile.appendText(line)
                } catch (ex: IOException) {
                    Log.e(LOG_TAG, "Không ghi được file log hiệu năng", ex)
                } catch (ex: SecurityException) {
                    Log.e(LOG_TAG, "Không có quyền ghi file log hiệu năng", ex)
                }
                try {
                    publicPerformanceLogUri?.let { uri ->
                        appContext.contentResolver.openOutputStream(uri, "wa")
                            ?.use { output -> output.write(line.toByteArray(Charsets.UTF_8)) }
                            ?: throw IOException("Không mở được file log $uri")
                    }
                } catch (ex: IOException) {
                    Log.e(LOG_TAG, "Không thể cập nhật log hiệu năng trong Downloads", ex)
                } catch (ex: SecurityException) {
                    Log.e(LOG_TAG, "Không có quyền cập nhật log hiệu năng trong Downloads", ex)
                }
            }
        } catch (ex: RejectedExecutionException) {
            if (!stopping) {
                Log.e(LOG_TAG, "Không thể xếp hàng ghi file log hiệu năng", ex)
            }
        }
    }

    private fun createPublicPerformanceLog(header: String) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            return
        }

        val name = "RemoteView-stream-${
            SimpleDateFormat("yyyyMMdd-HHmmss", Locale.US).format(Date())
        }.log"
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, name)
            put(MediaStore.Downloads.MIME_TYPE, "text/plain")
            put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS)
        }
        val uri = appContext.contentResolver.insert(
            MediaStore.Downloads.EXTERNAL_CONTENT_URI,
            values
        ) ?: throw IOException("Không tạo được file log trong Downloads.")
        publicPerformanceLogUri = uri
        appContext.contentResolver.openOutputStream(uri, "w")
            ?.use { output -> output.write(header.toByteArray(Charsets.UTF_8)) }
            ?: throw IOException("Không mở được file log $uri")
    }

    private class H264SurfaceDecoder private constructor(
        private val codec: MediaCodec,
        private val frameRate: Int
    ) {
        private var nextPresentationTimeUs = 0L
        private var consecutiveDroppedAccessUnits = 0
        private var waitingForIdr = false

        fun decode(accessUnit: ByteArray, onFrameRendered: () -> Unit) {
            if (waitingForIdr && !H264ParameterSets.containsIdr(accessUnit)) {
                drainOutputBuffers(onFrameRendered)
                return
            }
            waitingForIdr = false
            val inputIndex = dequeueInputBuffer(onFrameRendered)
            if (inputIndex < 0) {
                waitingForIdr = true
                consecutiveDroppedAccessUnits++
                if (consecutiveDroppedAccessUnits == 1 ||
                    consecutiveDroppedAccessUnits % DROPPED_FRAME_LOG_INTERVAL == 0
                ) {
                    Log.w(
                        LOG_TAG,
                        "Bỏ frame H.264 vì decoder đang bận " +
                            "($consecutiveDroppedAccessUnits frame liên tiếp)"
                    )
                }
                return
            }
            consecutiveDroppedAccessUnits = 0
            val inputBuffer = codec.getInputBuffer(inputIndex)
                ?: throw IllegalStateException("Không lấy được input buffer H.264")
            inputBuffer.clear()
            if (accessUnit.size > inputBuffer.remaining()) {
                throw IllegalStateException("Frame H.264 lớn hơn input buffer của Android")
            }
            inputBuffer.put(accessUnit)
            codec.queueInputBuffer(
                inputIndex,
                0,
                accessUnit.size,
                nextPresentationTimeUs,
                0
            )
            nextPresentationTimeUs += 1_000_000L / frameRate

            drainOutputBuffers(onFrameRendered)
        }

        private fun dequeueInputBuffer(onFrameRendered: () -> Unit): Int {
            val deadline = SystemClock.elapsedRealtimeNanos() +
                INPUT_BUFFER_WAIT_NANOS
            while (true) {
                val inputIndex = codec.dequeueInputBuffer(INPUT_BUFFER_WAIT_US)
                if (inputIndex >= 0) {
                    return inputIndex
                }
                drainOutputBuffers(onFrameRendered)
                if (SystemClock.elapsedRealtimeNanos() >= deadline) {
                    return -1
                }
            }
        }

        private fun drainOutputBuffers(onFrameRendered: () -> Unit) {
            val bufferInfo = MediaCodec.BufferInfo()
            while (true) {
                when (val outputIndex = codec.dequeueOutputBuffer(bufferInfo, 0)) {
                    MediaCodec.INFO_TRY_AGAIN_LATER -> return
                    MediaCodec.INFO_OUTPUT_FORMAT_CHANGED,
                    MediaCodec.INFO_OUTPUT_BUFFERS_CHANGED -> Unit
                    else -> if (outputIndex >= 0) {
                        val render = bufferInfo.size > 0
                        codec.releaseOutputBuffer(outputIndex, render)
                        if (render) {
                            onFrameRendered()
                        }
                    }
                }
            }
        }

        fun close() {
            try {
                codec.stop()
            } catch (_: IllegalStateException) {
            }
            codec.release()
        }

        companion object {
            private const val INPUT_BUFFER_WAIT_US = 10_000L
            private const val INPUT_BUFFER_WAIT_NANOS = 30_000_000L
            private const val DROPPED_FRAME_LOG_INTERVAL = 60

            fun create(
                surface: Surface,
                width: Int,
                height: Int,
                firstAccessUnit: ByteArray
            ): H264SurfaceDecoder {
                val (sequenceParameterSet, pictureParameterSet) =
                    H264ParameterSets.find(firstAccessUnit)
                        ?: throw IllegalStateException(
                            "H.264 stream chưa có SPS/PPS để khởi tạo decoder"
                        )
                val format = MediaFormat.createVideoFormat(
                    MediaFormat.MIMETYPE_VIDEO_AVC,
                    width,
                    height
                ).apply {
                    setByteBuffer("csd-0", ByteBuffer.wrap(sequenceParameterSet))
                    setByteBuffer("csd-1", ByteBuffer.wrap(pictureParameterSet))
                    setInteger(MediaFormat.KEY_FRAME_RATE, FRAME_RATE)
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                        setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                    }
                }
                val codec = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
                try {
                    codec.configure(format, surface, null, 0)
                    codec.start()
                    Log.i(LOG_TAG, "H.264 decoder: ${codec.name}, ${width}x$height")
                } catch (ex: Exception) {
                    codec.release()
                    throw ex
                }
                return H264SurfaceDecoder(codec, FRAME_RATE)
            }
        }
    }

    private companion object {
        const val LOG_TAG = "RemoteView.Stream"
        val H264_HANDSHAKE = byteArrayOf(0x48)
        const val H264_STREAM_HEADER = -1
        const val FRAME_RATE = 60
        const val VIDEO_SURFACE_WAIT_TIMEOUT_MS = 5_000L
        const val VIDEO_SURFACE_POLL_INTERVAL_MS = 50L
        const val PERFORMANCE_LOG_INTERVAL_NANOS = 5_000_000_000L
        const val HEARTBEAT_INTERVAL_SECONDS = 2L
    }
}
