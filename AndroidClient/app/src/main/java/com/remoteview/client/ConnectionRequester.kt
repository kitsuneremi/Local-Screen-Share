package com.remoteview.client

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress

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
            val config = "RVCONFIG|$width|$height|$fps".toByteArray(Charsets.UTF_8)
            socket.send(DatagramPacket(config, config.size, address, host.controlPort))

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
}
