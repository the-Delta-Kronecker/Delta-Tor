// Package main builds the shared library (libovpn.so) that wraps the pure-Go
// OpenVPN client core for DeltaTor's Android app.
package main

/*
#include <stdint.h>
#include <stdlib.h>

typedef void (*ovpn_log_cb)(uintptr_t user, int level, const char* msg);
typedef void (*ovpn_packet_cb)(uintptr_t user, const uint8_t* data, int len);
typedef void (*ovpn_state_cb)(uintptr_t user, int state, const char* msg);

static void ovpn_call_log(ovpn_log_cb cb, uintptr_t user, int level, const char* msg) {
    if (cb) cb(user, level, msg);
}
static void ovpn_call_packet(ovpn_packet_cb cb, uintptr_t user, const uint8_t* data, int len) {
    if (cb) cb(user, data, len);
}
static void ovpn_call_state(ovpn_state_cb cb, uintptr_t user, int state, const char* msg) {
    if (cb) cb(user, state, msg);
}
*/
import "C"

import (
	"context"
	"errors"
	"fmt"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"github.com/galang-rs/ovpn/pkg/config"
	"github.com/galang-rs/ovpn/pkg/ovpnclient"
	"github.com/galang-rs/ovpn/pkg/tunnel"
)

// ---------------------------------------------------------------- logging

type cbLogger struct {
	user C.uintptr_t
	cb   C.ovpn_log_cb
}

func (l *cbLogger) emit(level int, format string, args ...any) {
	if l.cb == nil {
		return
	}
	msg := C.CString(fmt.Sprintf(format, args...))
	defer C.free(unsafe.Pointer(msg))
	C.ovpn_call_log(l.cb, l.user, C.int(level), msg)
}

func (l *cbLogger) Debugf(format string, args ...any) { /* too noisy across JNI */ }
func (l *cbLogger) Infof(format string, args ...any)  { l.emit(1, format, args...) }
func (l *cbLogger) Warnf(format string, args ...any)  { l.emit(2, format, args...) }
func (l *cbLogger) Errorf(format string, args ...any) { l.emit(3, format, args...) }

// ---------------------------------------------------------------- sessions

type session struct {
	handle   uintptr
	tun      *tunnel.TUN
	packetCb C.ovpn_packet_cb
	stateCb  C.ovpn_state_cb
	user     C.uintptr_t
	dnsPort  int
	closed   atomic.Bool
	done     chan struct{}
	writeMu  sync.Mutex
}

var (
	handlesMu sync.Mutex
	handles           = map[uintptr]*session{}
	nextID    uintptr = 1

	connectMu     sync.Mutex
	connectCancel context.CancelFunc
)

//export ovpn_cancel
func ovpn_cancel() {
	connectMu.Lock()
	cancel := connectCancel
	connectMu.Unlock()
	if cancel != nil {
		cancel()
	}
}

func registerCancel(cancel context.CancelFunc) func() {
	connectMu.Lock()
	connectCancel = cancel
	connectMu.Unlock()
	return func() {
		connectMu.Lock()
		connectCancel = nil
		connectMu.Unlock()
	}
}

//export ovpn_start
func ovpn_start(configText *C.char, socksPort C.int, dnsPort C.int, user C.uintptr_t, logCb C.ovpn_log_cb, packetCb C.ovpn_packet_cb, stateCb C.ovpn_state_cb, outHandle *C.uintptr_t) *C.char {
	if configText == nil || outHandle == nil {
		return C.CString("ovpn: invalid arguments")
	}
	text := C.GoString(configText)
	logger := &cbLogger{user: user, cb: logCb}

	opts, err := ovpnclient.ParseConfig(text)
	if err != nil {
		return C.CString(err.Error())
	}
	remotes := ovpnclient.CandidateRemotes(opts)
	if len(remotes) == 0 {
		return C.CString("ovpn: config has no remote lines")
	}

	var tun *tunnel.TUN
	var lastErr error
	for _, remote := range remotes {
		logger.Infof("ovpn: trying %s:%s via socks 127.0.0.1:%d", remote.Host, remote.Port, int(socksPort))
		ctx, cancel := context.WithTimeout(context.Background(), 35*time.Second)
		clear := registerCancel(cancel)
		t, err := ovpnclient.StartTunnel(ctx, opts, remote, int(socksPort), logger)
		clear()
		cancel()
		if err == nil {
			tun = t
			break
		}
		lastErr = err
		logger.Warnf("ovpn: %s:%s failed: %s", remote.Host, remote.Port, err)
	}
	if tun == nil {
		if lastErr == nil {
			lastErr = errors.New("ovpn: no remote succeeded")
		}
		return C.CString(lastErr.Error())
	}

	handlesMu.Lock()
	id := nextID
	nextID++
	s := &session{
		handle:   id,
		tun:      tun,
		packetCb: packetCb,
		stateCb:  stateCb,
		user:     user,
		dnsPort:  int(dnsPort),
		done:     make(chan struct{}),
	}
	handles[id] = s
	handlesMu.Unlock()

	*outHandle = C.uintptr_t(id)

	go func() {
		defer close(s.done)
		buf := make([]byte, 65535)
		for {
			n, err := tun.Read(buf)
			if err != nil {
				if !s.closed.Load() {
					s.emitState(0, err.Error())
				}
				return
			}
			if n > 0 && packetCb != nil {
				C.ovpn_call_packet(packetCb, user, (*C.uint8_t)(unsafe.Pointer(&buf[0])), C.int(n))
			}
		}
	}()

	info := tun.TunnelInfo()
	logger.Infof("ovpn: connected ip=%s gw=%s mtu=%d", info.IP, info.GW, info.MTU)
	return nil
}

func (s *session) emitState(state int, msg string) {
	if s.stateCb == nil {
		return
	}
	cmsg := C.CString(msg)
	defer C.free(unsafe.Pointer(cmsg))
	C.ovpn_call_state(s.stateCb, s.user, C.int(state), cmsg)
}

//export ovpn_info
func ovpn_info(handle C.uintptr_t) *C.char {
	handlesMu.Lock()
	s := handles[uintptr(handle)]
	handlesMu.Unlock()
	if s == nil {
		return C.CString("")
	}
	return C.CString(ovpnclient.FormatInfo(s.tun))
}

//export ovpn_write
func ovpn_write(handle C.uintptr_t, data *C.uint8_t, length C.int) C.int {
	if data == nil || length <= 0 {
		return -1
	}
	handlesMu.Lock()
	s := handles[uintptr(handle)]
	handlesMu.Unlock()
	if s == nil || s.closed.Load() {
		return -1
	}

	pkt := C.GoBytes(unsafe.Pointer(data), length)

	if s.dnsPort > 0 {
		if query, ok := ovpnclient.ExtractDNSQuery(pkt); ok {
			go s.resolveDNS(query, pkt)
			return 0
		}
	}

	s.writeMu.Lock()
	_, err := s.tun.Write(pkt)
	s.writeMu.Unlock()
	if err != nil {
		return -1
	}
	return 0
}

//export ovpn_stop
func ovpn_stop(handle C.uintptr_t) {
	handlesMu.Lock()
	s := handles[uintptr(handle)]
	if s != nil {
		delete(handles, uintptr(handle))
	}
	handlesMu.Unlock()
	if s == nil {
		return
	}
	s.closed.Store(true)
	_ = s.tun.Close()
	select {
	case <-s.done:
	case <-time.After(3 * time.Second):
	}
}

//export ovpn_probe
func ovpn_probe(configText *C.char, socksPort C.int, timeoutMs C.int, user C.uintptr_t, logCb C.ovpn_log_cb) C.int {
	if configText == nil {
		return -1
	}
	logger := &cbLogger{user: user, cb: logCb}
	opts, err := ovpnclient.ParseConfig(C.GoString(configText))
	if err != nil {
		logger.Warnf("ovpn probe: %s", err)
		return -1
	}
	remotes := ovpnclient.CandidateRemotes(opts)
	if len(remotes) == 0 {
		logger.Warnf("ovpn probe: no remote")
		return -1
	}
	timeout := time.Duration(timeoutMs) * time.Millisecond
	if timeout <= 0 {
		timeout = 45 * time.Second
	}
	ctx, cancel := context.WithTimeout(context.Background(), timeout)
	defer cancel()
	clear := registerCancel(cancel)
	defer clear()

	started := time.Now()
	tun, err := ovpnclient.StartTunnel(ctx, opts, remotes[0], int(socksPort), logger)
	if err != nil {
		logger.Warnf("ovpn probe %s:%s: %s", remotes[0].Host, remotes[0].Port, err)
		return -1
	}
	ms := time.Since(started).Milliseconds()
	_ = tun.Close()
	if ms <= 0 {
		ms = 1
	}
	if ms > 0x7fffffff {
		ms = 0x7fffffff
	}
	return C.int(ms)
}

//export ovpn_free_string
func ovpn_free_string(s *C.char) {
	if s != nil {
		C.free(unsafe.Pointer(s))
	}
}

func (s *session) resolveDNS(query []byte, original []byte) {
	answer, err := ovpnclient.QueryDNS(s.dnsPort, query)
	if err != nil {
		return
	}
	resp := ovpnclient.BuildDNSResponse(original, answer)
	if resp == nil || s.closed.Load() {
		return
	}
	if s.packetCb != nil {
		C.ovpn_call_packet(s.packetCb, s.user, (*C.uint8_t)(unsafe.Pointer(&resp[0])), C.int(len(resp)))
	}
}

var _ = config.ProtoTCP

func main() {}
