package io.alynt.app.network

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import java.net.Inet4Address
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.channels.awaitClose
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.callbackFlow
import kotlinx.coroutines.flow.conflate
import kotlinx.coroutines.flow.distinctUntilChanged

class LocalAddressProvider(context: Context) {
    private val connectivityManager = context.getSystemService(ConnectivityManager::class.java)

    fun observeIpv4Address(): Flow<String?> = callbackFlow {
        val candidates = ConcurrentHashMap<Network, NetworkAddressCandidate>()

        fun publishAddress() {
            trySend(candidates.values.minByOrNull(NetworkAddressCandidate::priority)?.address)
        }

        fun updateNetwork(
            network: Network,
            capabilities: NetworkCapabilities? = connectivityManager.getNetworkCapabilities(network),
            properties: LinkProperties? = connectivityManager.getLinkProperties(network),
        ) {
            val candidate = networkAddressCandidate(capabilities, properties)
            if (candidate == null) {
                candidates.remove(network)
            } else {
                candidates[network] = candidate
            }
            publishAddress()
        }

        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) = updateNetwork(network)

            override fun onLost(network: Network) {
                candidates.remove(network)
                publishAddress()
            }

            override fun onCapabilitiesChanged(
                network: Network,
                capabilities: NetworkCapabilities,
            ) = updateNetwork(network, capabilities = capabilities)

            override fun onLinkPropertiesChanged(
                network: Network,
                linkProperties: LinkProperties,
            ) = updateNetwork(network, properties = linkProperties)
        }

        val request = NetworkRequest.Builder()
            .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_RESTRICTED)
            .build()
        connectivityManager.registerNetworkCallback(request, callback)
        connectivityManager.activeNetwork?.let(::updateNetwork) ?: publishAddress()

        awaitClose { runCatching { connectivityManager.unregisterNetworkCallback(callback) } }
    }.conflate().distinctUntilChanged()

    private fun networkAddressCandidate(
        capabilities: NetworkCapabilities?,
        properties: LinkProperties?,
    ): NetworkAddressCandidate? {
        if (capabilities == null || properties == null) return null
        if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return null
        val priority = when {
            capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> 0
            capabilities.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> 1
            else -> return null
        }
        val address = properties.linkAddresses
            .asSequence()
            .map { it.address }
            .filterIsInstance<Inet4Address>()
            .firstOrNull { !it.isLoopbackAddress && !it.isLinkLocalAddress && it.isSiteLocalAddress }
            ?.hostAddress
            ?: return null

        return NetworkAddressCandidate(
            address = address,
            priority = priority,
        )
    }
}

private data class NetworkAddressCandidate(
    val address: String,
    val priority: Int,
)
