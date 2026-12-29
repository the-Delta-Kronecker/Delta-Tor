package io.deltator.tunnel

import io.deltator.util.AppLog as Log

/**
 * Kotlin surface of the Go OpenVPN core (ovpn-core, built as libovpn.so and
 * bridged by ovpn_jni.c). The native side owns the OpenVPN protocol, dials the
 * remote through Tor's SOCKS5 port, intercepts UDP/53 and answers it via Tor's
 * DNSPort, and drives the VpnService tun fd: inbound packets are written to the
 * fd directly and a native reader feeds outbound packets back in.
 */
object OvpnNative {
    private const val TAG = "OvpnNative"

    interface Listener {
        fun onLog(level: Int, line: String)
        fun onState(handle: Long, state: Int, message: String)
    }

    @Volatile
    var listener: Listener? = null

    private val loaded: Boolean = try {
        System.loadLibrary("ovpn-jni")
        true
    } catch (e: Throwable) {
        Log.e(TAG, "native library not loaded", e)
        false
    }

    fun isAvailable(): Boolean = loaded

    /** Blocking handshake + session start; returns the native handle. */
    external fun nativeConnect(config: String, socksPort: Int, dnsPort: Int): Long

    external fun nativeInfo(handle: Long): String

    external fun nativeAttachTun(handle: Long, tunFd: Int)

    external fun nativeStop(handle: Long)

    external fun nativeProbe(config: String, socksPort: Int, timeoutMs: Int): Int

    external fun nativeCancelConnect()

    fun connect(config: String, socksPort: Int, dnsPort: Int): Long {
        if (!loaded) throw IllegalStateException("OpenVPN engine is not available")
        return nativeConnect(config, socksPort, dnsPort)
    }

    fun info(handle: Long): String = if (loaded) nativeInfo(handle) else ""

    fun attachTun(handle: Long, tunFd: Int) {
        if (loaded) nativeAttachTun(handle, tunFd)
    }

    fun stop(handle: Long) {
        if (loaded && handle != 0L) nativeStop(handle)
    }

    fun probe(config: String, socksPort: Int, timeoutMs: Int): Int {
        if (!loaded) return -1
        return nativeProbe(config, socksPort, timeoutMs)
    }

    fun cancelConnect() {
        if (loaded) nativeCancelConnect()
    }

    @JvmStatic
    fun onNativeLog(level: Int, line: String) {
        if (level >= 2) Log.w(TAG, line) else Log.i(TAG, line)
        listener?.onLog(level, line)
    }

    @JvmStatic
    fun onNativeState(handle: Long, state: Int, message: String) {
        listener?.onState(handle, state, message)
    }
}
