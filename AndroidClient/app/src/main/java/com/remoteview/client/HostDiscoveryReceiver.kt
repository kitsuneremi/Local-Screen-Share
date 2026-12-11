package com.remoteview.client

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiManager
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.MulticastSocket
import java.net.NetworkInterface
import java.net.SocketAddress
import java.net.SocketException

data class HostInfo(
    val name: String,
    val address: String,
    val controlPort: Int
) {
    override fun toString(): String = "$name ($address)"
}

class HostDiscoveryReceiver(
    context: Context,
    private val onHostFound: (HostInfo) -> Unit,
    private val onError: (Exception) -> Unit
) {
    private val multicastLock = (context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager)
        .createMulticastLock("RemoteView-Discovery")
    private val connectivityManager =
        context.applicationContext.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
    @Volatile
    private var running = false
    private var multicastSocket: MulticastSocket? = null
    private var probeSocket: DatagramSocket? = null
    private var multicastThread: Thread? = null
    private var probeThread: Thread? = null

    fun start() {
        if (running) {
            return
        }

        running = true
        multicastLock.setReferenceCounted(true)
        multicastLock.acquire()
        multicastThread = Thread(::discoveryLoop, "RemoteView-Discovery").apply { start() }
        probeThread = Thread(::probeLoop, "RemoteView-Probe").apply { start() }
    }

    fun stop() {
        running = false
        multicastSocket?.close()
        probeSocket?.close()
        multicastThread?.join(1_000)
        probeThread?.join(1_000)
        multicastThread = null
        probeThread = null
        if (multicastLock.isHeld) {
            multicastLock.release()
        }
    }

    // MỘT socket duy nhất, bind vào 0.0.0.0:5001 để nhận cả multicast, broadcast lẫn unicast
    // (phản hồi RVDISCOVERY của host khi Android probe subnet).
    // Lưu ý: DatagramSocket()/MulticastSocket() không đối số đã tự bind sẵn vào cổng ngẫu nhiên,
    // nên phải dùng constructor (null) rồi mới bind(). Và không được bind vào IP Wi-Fi cụ thể,
    // vì Linux sẽ lọc bỏ gói multicast/broadcast có địa chỉ đích khác IP đó.
    private fun discoveryLoop() {
        try {
            val localSocket = MulticastSocket(null as SocketAddress?)
            localSocket.reuseAddress = true
            localSocket.broadcast = true
            localSocket.bind(InetSocketAddress(5001))
            multicastSocket = localSocket

            try {
                val group = InetAddress.getByName("239.255.255.250")
                val networkInterface = wifiAddress()?.let(NetworkInterface::getByInetAddress)
                if (networkInterface == null) {
                    localSocket.joinGroup(group)
                } else {
                    localSocket.joinGroup(InetSocketAddress(group, 5001), networkInterface)
                }
            } catch (ex: Exception) {
                // Multicast là tùy chọn: broadcast và probe subnet vẫn hoạt động.
            }

            receiveLoop(localSocket)
        } catch (ex: SocketException) {
            if (running) {
                onError(ex)
            }
        } catch (ex: Exception) {
            onError(ex)
        } finally {
            multicastSocket = null
        }
    }

    private fun receiveLoop(socket: DatagramSocket) {
        val buffer = ByteArray(1500)
        while (running) {
            val packet = DatagramPacket(buffer, buffer.size)
            socket.receive(packet)
            parsePacket(packet.data, packet.offset, packet.length, packet.address.hostAddress)
                ?.let(onHostFound)
        }
    }

    private fun probeLoop() {
        try {
            val linkAddress = wifiLinkAddress() ?: return
            val socket = DatagramSocket(null as SocketAddress?)
            socket.reuseAddress = true
            socket.broadcast = true
            socket.bind(InetSocketAddress(linkAddress.first, 0))
            probeSocket = socket

            val payload = "RVDISCOVER|5001".toByteArray(Charsets.UTF_8)
            val addressBytes = linkAddress.first.address
            val ip = ((addressBytes[0].toInt() and 0xFF) shl 24) or
                ((addressBytes[1].toInt() and 0xFF) shl 16) or
                ((addressBytes[2].toInt() and 0xFF) shl 8) or
                (addressBytes[3].toInt() and 0xFF)
            val hostBits = 32 - linkAddress.second
            val hostCount = (1 shl hostBits) - 2
            if (hostCount <= 0 || hostCount > 2048) {
                return
            }

            val mask = if (hostBits == 32) 0 else (-1 shl hostBits)
            val network = ip and mask
            for (host in 1..hostCount) {
                if (!running) {
                    break
                }

                val target = network or host
                if (target == ip) {
                    continue
                }

                val targetBytes = byteArrayOf(
                    (target ushr 24).toByte(),
                    (target ushr 16).toByte(),
                    (target ushr 8).toByte(),
                    target.toByte()
                )
                val packet = DatagramPacket(
                    payload,
                    payload.size,
                    InetAddress.getByAddress(targetBytes),
                    5002
                )
                socket.send(packet)
                Thread.sleep(2)
            }
        } catch (ex: SocketException) {
            if (running) {
                onError(ex)
            }
        } catch (ex: Exception) {
            onError(ex)
        } finally {
            probeSocket = null
        }
    }

    private fun wifiAddress(): InetAddress? {
        return wifiLinkAddress()?.first
    }

    private fun wifiLinkAddress(): Pair<InetAddress, Int>? {
        val network = connectivityManager.activeNetwork ?: return null
        val capabilities = connectivityManager.getNetworkCapabilities(network) ?: return null
        if (!capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) {
            return null
        }

        val linkAddress = connectivityManager.getLinkProperties(network)
            ?.linkAddresses
            ?.firstOrNull { it.address is Inet4Address }
            ?: return null
        return Pair(linkAddress.address, linkAddress.prefixLength)
    }

    companion object {
        fun parsePacket(
            data: ByteArray,
            offset: Int,
            length: Int,
            sourceAddress: String?
        ): HostInfo? {
            val message = String(data, offset, length, Charsets.UTF_8)
            val parts = message.split('|')
            if (parts.size != 3 ||
                parts[0] != "RVDISCOVERY" ||
                parts[1].isBlank() ||
                sourceAddress.isNullOrBlank()
            ) {
                return null
            }

            val controlPort = parts[2].toIntOrNull() ?: return null
            if (controlPort !in 1024..65535) {
                return null
            }

            return HostInfo(parts[1], sourceAddress, controlPort)
        }
    }
}
