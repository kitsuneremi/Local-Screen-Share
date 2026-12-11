package com.remoteview.client

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class HostDiscoveryReceiverTest {
    @Test
    fun parsesDiscoveryPacket() {
        val packet = "RVDISCOVERY|DESKTOP-PC|5002".toByteArray()
        val host = HostDiscoveryReceiver.parsePacket(
            packet,
            0,
            packet.size,
            "192.168.1.10"
        )

        assertEquals("DESKTOP-PC", host?.name)
        assertEquals("192.168.1.10", host?.address)
        assertEquals(5002, host?.controlPort)
    }

    @Test
    fun rejectsInvalidDiscoveryPacket() {
        val packet = "RVDISCOVERY|DESKTOP-PC|bad".toByteArray()
        assertNull(HostDiscoveryReceiver.parsePacket(packet, 0, packet.size, "192.168.1.10"))
    }
}
