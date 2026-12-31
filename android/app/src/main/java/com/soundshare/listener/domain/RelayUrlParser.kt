package com.soundshare.listener.domain

import java.net.URI

/**
 * Validates and normalizes SoundShare Relay Server addresses.
 * Rejects unexpected schemes and blocks plaintext http:// / ws:// connections to
 * public internet hosts so passwords are never transmitted unencrypted off the LAN.
 */
object RelayUrlParser {
    const val DEFAULT_PORT = 48200
    const val MIN_PASSWORD_LENGTH = 4
    const val MAX_PASSWORD_LENGTH = 64

    fun parse(hostOrUrl: String, defaultPort: Int = DEFAULT_PORT): Result<RelayEndpoint> {
        val raw = hostOrUrl.trim()
        if (raw.isEmpty()) {
            return Result.failure(IllegalArgumentException("Enter the host server IP or URL."))
        }

        val fallbackPort = if (defaultPort in 1..65535) defaultPort else DEFAULT_PORT

        val withScheme = if (raw.contains("://")) raw else "http://$raw"
        val uri = try {
            URI(withScheme)
        } catch (ex: Exception) {
            return Result.failure(IllegalArgumentException("Invalid server address: '$raw'."))
        }

        val scheme = uri.scheme?.lowercase() ?: ""
        val encrypted = when (scheme) {
            "http", "ws" -> false
            "https", "wss" -> true
            else -> return Result.failure(IllegalArgumentException("Unsupported protocol '$scheme://'. Use http://, https://, ws://, or wss://."))
        }

        val host = uri.host?.trim()?.takeIf { it.isNotEmpty() }
            ?: return Result.failure(IllegalArgumentException("Could not determine host from '$raw'."))

        if (!encrypted && !isPrivateOrLocalHost(host)) {
            return Result.failure(
                IllegalArgumentException(
                    "Refusing unencrypted connection to public host '$host'. Use https:// or wss:// outside your local Wi-Fi."
                )
            )
        }

        val port = when {
            uri.port in 1..65535 -> uri.port
            uri.port == -1 -> fallbackPort
            else -> return Result.failure(IllegalArgumentException("Invalid port ${uri.port}. Must be 1–65535."))
        }

        val hostForUrl = if (host.contains(':') && !host.startsWith("[")) "[$host]" else host
        val httpScheme = if (encrypted) "https" else "http"
        val wsScheme = if (encrypted) "wss" else "ws"

        return Result.success(
            RelayEndpoint(
                authUrl = "$httpScheme://$hostForUrl:$port/auth",
                wsUrl = "$wsScheme://$hostForUrl:$port/ws",
                displayLabel = "$hostForUrl:$port",
                isEncrypted = encrypted
            )
        )
    }

    fun isPrivateOrLocalHost(rawHost: String): Boolean {
        val host = rawHost.trim().lowercase().removePrefix("[").removeSuffix("]")
        if (host.isEmpty()) return false
        if (host == "localhost" || host == "::1" || host.endsWith(".local")) return true

        // IPv6 link-local / unique-local addresses
        if (host.contains(':')) {
            return host.startsWith("fe80:") || host.startsWith("fc") || host.startsWith("fd")
        }

        // Single-label LAN hostnames (e.g., "livingroom-pc")
        if (!host.contains('.')) return true

        // IPv4 RFC 1918 + loopback + link-local check
        val parts = host.split('.')
        if (parts.size == 4 && parts.all { it.toIntOrNull() in 0..255 }) {
            val a = parts[0].toInt()
            val b = parts[1].toInt()
            return a == 127 ||
                a == 10 ||
                (a == 192 && b == 168) ||
                (a == 172 && b in 16..31) ||
                (a == 169 && b == 254)
        }

        return false
    }
}
