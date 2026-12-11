package com.remoteview.client

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.ImageDecoder
import android.os.Build
import java.io.DataInputStream
import java.nio.ByteBuffer
import java.net.InetSocketAddress
import java.net.Socket

class StreamReceiver {
    @Volatile
    private var socket: Socket? = null
    @Volatile
    private var stopping = false

    fun receive(host: HostInfo, onFrame: (Bitmap, Int) -> Unit) {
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
            currentSocket.receiveBufferSize = 1_048_576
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
                val bitmap = decodeFrame(jpeg)
                onFrame(bitmap, jpeg.size)
            }
        } finally {
            currentSocket.close()
            socket = null
        }
    }

    fun stop() {
        stopping = true
        socket?.close()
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
