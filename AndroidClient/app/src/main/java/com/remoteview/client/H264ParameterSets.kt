package com.remoteview.client

internal object H264ParameterSets {
    fun find(accessUnit: ByteArray): Pair<ByteArray, ByteArray>? {
        var sequenceParameterSet: ByteArray? = null
        var pictureParameterSet: ByteArray? = null
        var start = findStartCode(accessUnit, 0) ?: return null
        while (true) {
            val nalStart = start.first + start.second
            val nextStart = findStartCode(accessUnit, nalStart + 1)
            val nalEnd = nextStart?.first ?: accessUnit.size
            if (nalStart < nalEnd) {
                when (accessUnit[nalStart].toInt() and 0x1f) {
                    7 -> sequenceParameterSet =
                        accessUnit.copyOfRange(start.first, nalEnd)
                    8 -> pictureParameterSet =
                        accessUnit.copyOfRange(start.first, nalEnd)
                }
            }
            if (nextStart == null) {
                break
            }
            start = nextStart
        }
        val sps = sequenceParameterSet ?: return null
        val pps = pictureParameterSet ?: return null
        return sps to pps
    }

    fun containsIdr(accessUnit: ByteArray): Boolean {
        var start = findStartCode(accessUnit, 0) ?: return false
        while (true) {
            val nalStart = start.first + start.second
            val nextStart = findStartCode(accessUnit, nalStart + 1)
            val nalEnd = nextStart?.first ?: accessUnit.size
            if (nalStart < nalEnd &&
                (accessUnit[nalStart].toInt() and 0x1f) == 5
            ) {
                return true
            }
            if (nextStart == null) {
                return false
            }
            start = nextStart
        }
    }

    private fun findStartCode(
        bytes: ByteArray,
        fromIndex: Int
    ): Pair<Int, Int>? {
        for (index in fromIndex until bytes.size - 2) {
            if (bytes[index] == 0.toByte() &&
                bytes[index + 1] == 0.toByte()
            ) {
                if (index + 3 < bytes.size &&
                    bytes[index + 2] == 0.toByte() &&
                    bytes[index + 3] == 1.toByte()
                ) {
                    return index to 4
                }
                if (bytes[index + 2] == 1.toByte()) {
                    return index to 3
                }
            }
        }
        return null
    }
}
