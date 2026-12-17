package com.remoteview.client

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.SocketTimeoutException
import java.io.IOException
import java.util.UUID

object ConnectionRequester {
    fun request(
        host: HostInfo,
        width: Int,
        height: Int,
        fps: Int,
        quality: Int,
        bandwidthLimitMbps: Int
    ) {
        val address = InetAddress.getByName(host.address)
        DatagramSocket().use { socket ->
            val requestId = UUID.randomUUID().toString().replace("-", "")
            val config =
                "RVCONFIG|$width|$height|$fps|$requestId".toByteArray(Charsets.UTF_8)
            val destination = DatagramPacket(config, config.size, address, host.controlPort)
            socket.soTimeout = CONFIG_ACK_TIMEOUT_MS
            var acknowledged = false
            for (attempt in 0 until CONFIG_ATTEMPTS) {
                socket.send(destination)
                try {
                    val responseBuffer = ByteArray(128)
                    val response = DatagramPacket(responseBuffer, responseBuffer.size)
                    socket.receive(response)
                    val message = String(
                        response.data,
                        response.offset,
                        response.length,
                        Charsets.UTF_8
                    )
                    if (response.address == address &&
                        message == "RVCONFIGACK|$requestId"
                    ) {
                        acknowledged = true
                        break
                    }
                } catch (_: SocketTimeoutException) {
                    // Retry the same request ID so the host can safely deduplicate it.
                }
            }
            if (!acknowledged) {
                throw IOException("Host không xác nhận yêu cầu tạo màn hình ảo.")
            }

            val streamSettings =
                "RVSTREAM|$quality|$bandwidthLimitMbps".toByteArray(Charsets.UTF_8)
            socket.send(DatagramPacket(streamSettings, streamSettings.size, address, host.controlPort))
        }
    }

    fun configureStream(host: HostInfo, quality: Int, bandwidthLimitMbps: Int) {
        val payload = "RVSTREAM|$quality|$bandwidthLimitMbps".toByteArray(Charsets.UTF_8)
        val address = InetAddress.getByName(host.address)
        DatagramSocket().use { socket ->
            socket.send(DatagramPacket(payload, payload.size, address, host.controlPort))
        }
    }

    fun disconnect(host: HostInfo) {
        val payload = "RVDISCONNECT".toByteArray(Charsets.UTF_8)
        val address = InetAddress.getByName(host.address)
        DatagramSocket().use { socket ->
            socket.send(DatagramPacket(payload, payload.size, address, host.controlPort))
        }
    }

    fun heartbeat(host: HostInfo) {
        val payload = "RVHEARTBEAT".toByteArray(Charsets.UTF_8)
        val address = InetAddress.getByName(host.address)
        DatagramSocket().use { socket ->
            socket.send(DatagramPacket(payload, payload.size, address, host.controlPort))
        }
    }

    private const val CONFIG_ACK_TIMEOUT_MS = 700
    private const val CONFIG_ATTEMPTS = 4
}
