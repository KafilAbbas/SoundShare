package com.soundshare.listener.domain

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class RelayUrlParserTest {

    @Test
    fun parse_privateLanFormats_produceMatchingAuthAndWsUrls() {
        val bare = RelayUrlParser.parse("192.168.1.42").getOrThrow()
        assertEquals("http://192.168.1.42:48200/auth", bare.authUrl)
        assertEquals("ws://192.168.1.42:48200/ws", bare.wsUrl)
        assertFalse(bare.isEncrypted)

        val withPort = RelayUrlParser.parse("10.0.0.15:49000", 48200).getOrThrow()
        assertEquals("http://10.0.0.15:49000/auth", withPort.authUrl)
        assertEquals("ws://10.0.0.15:49000/ws", withPort.wsUrl)

        val http = RelayUrlParser.parse("http://172.16.5.10:48500").getOrThrow()
        assertEquals("http://172.16.5.10:48500/auth", http.authUrl)
        assertEquals("ws://172.16.5.10:48500/ws", http.wsUrl)

        val ws = RelayUrlParser.parse("ws://livingroom-pc:48200/ws").getOrThrow()
        assertEquals("http://livingroom-pc:48200/auth", ws.authUrl)
        assertEquals("ws://livingroom-pc:48200/ws", ws.wsUrl)
    }

    @Test
    fun parse_publicHttpsAndWss_allowed() {
        val https = RelayUrlParser.parse("https://audio.example.com:8443").getOrThrow()
        assertEquals("https://audio.example.com:8443/auth", https.authUrl)
        assertEquals("wss://audio.example.com:8443/ws", https.wsUrl)
        assertTrue(https.isEncrypted)
    }

    @Test
    fun parse_publicCleartextHost_rejected() {
        assertTrue(RelayUrlParser.parse("http://audio.example.com:48200").isFailure)
        assertTrue(RelayUrlParser.parse("8.8.8.8").isFailure)
    }

    @Test
    fun parse_invalidSchemeOrEmpty_rejected() {
        assertTrue(RelayUrlParser.parse("").isFailure)
        assertTrue(RelayUrlParser.parse("ftp://192.168.1.10").isFailure)
        assertTrue(RelayUrlParser.parse("http://192.168.1.10:99999").isFailure)
    }

    @Test
    fun parse_ipv6LoopbackAndWss_supported() {
        val v6 = RelayUrlParser.parse("[::1]:48200").getOrThrow()
        assertEquals("http://[::1]:48200/auth", v6.authUrl)
        assertEquals("ws://[::1]:48200/ws", v6.wsUrl)

        val wss = RelayUrlParser.parse("wss://relay.example.com:9443/ws").getOrThrow()
        assertEquals("https://relay.example.com:9443/auth", wss.authUrl)
        assertEquals("wss://relay.example.com:9443/ws", wss.wsUrl)
        assertTrue(wss.isEncrypted)
    }
}
