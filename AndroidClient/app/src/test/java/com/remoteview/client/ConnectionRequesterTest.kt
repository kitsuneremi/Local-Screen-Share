package com.remoteview.client

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class ConnectionRequesterTest {
    @Test
    fun waitsForHostAcknowledgementBeforeSendingStreamSettings() {
        val loopback = InetAddress.getByName("127.0.0.1")
        DatagramSocket(0, loopback).use { server ->
            server.soTimeout = 2_000
            val executor = Executors.newSingleThreadExecutor()
            try {
                val hostTask = executor.submit {
                    val configPacket = receivePacket(server)
                    val config = packetText(configPacket).split('|')
                    assertEquals("RVCONFIG", config[0])
                    assertEquals(5, config.size)
                    assertTrue(config[4].matches(Regex("[0-9a-f]{32}")))

                    val acknowledgement =
                        "RVCONFIGACK|${config[4]}".toByteArray(Charsets.UTF_8)
                    server.send(
                        DatagramPacket(
                            acknowledgement,
                            acknowledgement.size,
                            configPacket.address,
                            configPacket.port
                        )
                    )

                    assertEquals("RVSTREAM|72|15", packetText(receivePacket(server)))
                }

                ConnectionRequester.request(
                    HostInfo("test", loopback.hostAddress!!, server.localPort),
                    width = 2460,
                    height = 1080,
                    fps = 120,
                    quality = 72,
                    bandwidthLimitMbps = 15
                )
                hostTask.get(2, TimeUnit.SECONDS)
            } finally {
                executor.shutdownNow()
            }
        }
    }

    private fun receivePacket(socket: DatagramSocket): DatagramPacket {
        val data = ByteArray(256)
        return DatagramPacket(data, data.size).also(socket::receive)
    }

    private fun packetText(packet: DatagramPacket): String =
        String(packet.data, packet.offset, packet.length, Charsets.UTF_8)
}
