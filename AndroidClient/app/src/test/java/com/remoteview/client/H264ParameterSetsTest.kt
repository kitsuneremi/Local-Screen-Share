package com.remoteview.client

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class H264ParameterSetsTest {
    @Test
    fun extractsFourBytePrefixedSpsAndPps() {
        val sps = byteArrayOf(0, 0, 0, 1, 0x67, 0x42, 0x00, 0x1f)
        val pps = byteArrayOf(0, 0, 0, 1, 0x68, 0xce.toByte(), 0x06)
        val accessUnit = sps + pps + byteArrayOf(0, 0, 0, 1, 0x65, 0x11)

        val (actualSps, actualPps) = H264ParameterSets.find(accessUnit)!!

        assertArrayEquals(sps, actualSps)
        assertArrayEquals(pps, actualPps)
    }

    @Test
    fun returnsNullWithoutBothParameterSets() {
        val accessUnit = byteArrayOf(0, 0, 1, 0x67, 0x42, 0x00, 0x1f)

        assertNull(H264ParameterSets.find(accessUnit))
    }

    @Test
    fun acceptsThreeByteStartCodes() {
        val sps = byteArrayOf(0, 0, 1, 0x67, 0x42, 0x00, 0x1f)
        val pps = byteArrayOf(0, 0, 1, 0x68, 0xce.toByte(), 0x06)

        val (actualSps, actualPps) = H264ParameterSets.find(sps + pps)!!

        assertArrayEquals(sps, actualSps)
        assertArrayEquals(pps, actualPps)
    }

    @Test
    fun recognizesIdrAccessUnitsWithAnnexBStartCodes() {
        assertTrue(H264ParameterSets.containsIdr(byteArrayOf(0, 0, 1, 0x65, 0x11)))
        assertFalse(H264ParameterSets.containsIdr(byteArrayOf(0, 0, 0, 1, 0x41, 0x11)))
    }
}
