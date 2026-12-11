package com.remoteview.client

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.ImageDecoder
import android.os.Build
import java.io.DataInputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

class StreamReceiver {
    @Volatile
    private var socket: Socket? = null
    @Volatile
    private var stopping = false
    private val decoder = Executors.newSingleThreadExecutor()
    private val pendingFrame = AtomicReference<ByteArray?>()
    private val decoderRunning = AtomicBoolean()

    fun receive(
        host: HostInfo,
        onFrame: (Bitmap) -> Unit,
        onBytesReceived: (Int) -> Unit,
        onError: (Exception) -> Unit
    ) {
        if (stopping) {
            return
        }
        val currentSocket = Socket()
        socket = currentSocket
        try {
            if (stopping) {
                return
            }
            currentSocket.connect(InetSocketAddress(host.address, 5003), 5_000)
            currentSocket.soTimeout = 10_000
            currentSocket.tcpNoDelay = true
            currentSocket.receiveBufferSize = 131_072
            val input = DataInputStream(currentSocket.getInputStream())
            while (true) {
                val length = input.readInt()
                if (length == 0) {
                    continue
                }
                if (length !in 1..16_000_000) {
                    throw IllegalStateException("Frame stream không hợp lệ")
                }

                val jpeg = ByteArray(length)
                input.readFully(jpeg)
                onBytesReceived(jpeg.size)
                pendingFrame.set(jpeg)
                scheduleDecode(onFrame, onError)
            }
        } catch (ex: Exception) {
            if (!stopping) {
                onError(ex)
            }
        } finally {
            currentSocket.close()
            socket = null
        }
    }

    fun stop() {
        stopping = true
        socket?.close()
        pendingFrame.set(null)
        decoder.shutdownNow()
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
                        val bitmap = decodeFrame(jpeg)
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
        if (Build.VERSION.SDK_INT >= 28) {
            return ImageDecoder.decodeBitmap(
                ImageDecoder.createSource(ByteBuffer.wrap(jpeg))
            ) { decoder, _, _ ->
                decoder.setAllocator(ImageDecoder.ALLOCATOR_HARDWARE)
            }
        }

        val options = BitmapFactory.Options().apply {
            inPreferredConfig = Bitmap.Config.RGB_565
            inDither = false
        }
        return BitmapFactory.decodeByteArray(jpeg, 0, jpeg.size, options)
            ?: throw IllegalStateException("Không giải mã được frame")
    }
}
