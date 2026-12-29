// ovpn-helper runs the OpenVPN protocol core for the Windows app over a
// length-prefixed pipe protocol on stdin/stdout.
//
// Framing (big-endian lengths):
//
//	host -> helper first message: [len:4][config UTF-8]
//	host -> helper afterwards:    [type:1][len:4][payload]   ('P' packet, 'Q' quit)
//	helper -> host:               [type:1][len:4][payload]
//	   'L' log line (UTF-8)
//	   'I' tunnel info "ip|gw|mtu|peer-id|netmask"
//	   'E' fatal error message
//	   'R' probe result (decimal milliseconds, probe mode only)
//	   'P' inbound IP packet (raw bytes)
//	   'S' session ended (reason text)
//
// The config (which embeds ProtonVPN credentials) travels only through the
// stdin pipe and is never written to disk or command line.
package main

import (
	"context"
	"encoding/binary"
	"errors"
	"flag"
	"fmt"
	"io"
	"os"
	"sync"
	"sync/atomic"
	"time"

	"github.com/galang-rs/ovpn/pkg/config"
	"github.com/galang-rs/ovpn/pkg/ovpnclient"
	"github.com/galang-rs/ovpn/pkg/tunnel"
)

const maxFrame = 16 * 1024 * 1024

type framer struct {
	mu sync.Mutex
	w  io.Writer
}

func (f *framer) write(typ byte, payload []byte) error {
	if len(payload) > maxFrame {
		return errors.New("frame too large")
	}
	var head [5]byte
	head[0] = typ
	binary.BigEndian.PutUint32(head[1:], uint32(len(payload)))
	f.mu.Lock()
	defer f.mu.Unlock()
	if _, err := f.w.Write(head[:]); err != nil {
		return err
	}
	_, err := f.w.Write(payload)
	return err
}

func readConfig(r io.Reader) (string, error) {
	var lenBuf [4]byte
	if _, err := io.ReadFull(r, lenBuf[:]); err != nil {
		return "", err
	}
	n := binary.BigEndian.Uint32(lenBuf[:])
	if n == 0 || n > maxFrame {
		return "", errors.New("bad config length")
	}
	buf := make([]byte, n)
	if _, err := io.ReadFull(r, buf); err != nil {
		return "", err
	}
	return string(buf), nil
}

func readFrame(r io.Reader) (byte, []byte, error) {
	var head [5]byte
	if _, err := io.ReadFull(r, head[:]); err != nil {
		return 0, nil, err
	}
	n := binary.BigEndian.Uint32(head[1:])
	if n > maxFrame {
		return 0, nil, errors.New("frame too large")
	}
	buf := make([]byte, n)
	if _, err := io.ReadFull(r, buf); err != nil {
		return 0, nil, err
	}
	return head[0], buf, nil
}

type pipeLogger struct {
	f *framer
}

func (l *pipeLogger) logf(format string, args ...any) {
	msg := fmt.Sprintf(format, args...)
	_ = l.f.write('L', []byte(msg))
}
func (l *pipeLogger) Debugf(format string, args ...any) {}
func (l *pipeLogger) Infof(format string, args ...any)  { l.logf(format, args...) }
func (l *pipeLogger) Warnf(format string, args ...any)  { l.logf(format, args...) }
func (l *pipeLogger) Errorf(format string, args ...any) { l.logf(format, args...) }

func main() {
	socksPort := flag.Int("socks-port", 9050, "local Tor SOCKS5 port")
	dnsPort := flag.Int("dns-port", 0, "local Tor DNSPort")
	probe := flag.Bool("probe", false, "handshake probe only")
	timeoutMs := flag.Int("timeout-ms", 45000, "handshake timeout")
	flag.Parse()

	out := &framer{w: os.Stdout}
	logger := &pipeLogger{f: out}

	text, err := readConfig(os.Stdin)
	if err != nil {
		_ = out.write('E', []byte("read config: "+err.Error()))
		os.Exit(1)
	}
	opts, err := ovpnclient.ParseConfig(text)
	if err != nil {
		_ = out.write('E', []byte(err.Error()))
		os.Exit(1)
	}
	remotes := ovpnclient.CandidateRemotes(opts)
	if len(remotes) == 0 {
		_ = out.write('E', []byte("config has no remote lines"))
		os.Exit(1)
	}

	if *probe {
		timeout := time.Duration(*timeoutMs) * time.Millisecond
		if timeout <= 0 {
			timeout = 45 * time.Second
		}
		ctx, cancel := context.WithTimeout(context.Background(), timeout)
		defer cancel()
		started := time.Now()
		tun, err := ovpnclient.StartTunnel(ctx, opts, remotes[0], *socksPort, logger)
		if err != nil {
			_ = out.write('E', []byte(err.Error()))
			os.Exit(1)
		}
		ms := time.Since(started).Milliseconds()
		_ = tun.Close()
		if ms <= 0 {
			ms = 1
		}
		_ = out.write('R', []byte(fmt.Sprintf("%d", ms)))
		return
	}

	// Connect: try each remote until one completes the handshake.
	var tun *tunnel.TUN
	var lastErr error
	for _, remote := range remotes {
		logger.Infof("ovpn: trying %s:%s via socks 127.0.0.1:%d", remote.Host, remote.Port, *socksPort)
		ctx, cancel := context.WithTimeout(context.Background(), 35*time.Second)
		t, err := ovpnclient.StartTunnel(ctx, opts, remote, *socksPort, logger)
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
			lastErr = errors.New("no remote succeeded")
		}
		_ = out.write('E', []byte(lastErr.Error()))
		os.Exit(1)
	}

	_ = out.write('I', []byte(ovpnclient.FormatInfo(tun)))

	closed := atomic.Bool{}

	// Tunnel -> host.
	go func() {
		buf := make([]byte, 65535)
		for {
			n, err := tun.Read(buf)
			if err != nil {
				if !closed.Load() {
					_ = out.write('S', []byte(err.Error()))
				}
				os.Exit(0)
			}
			if n > 0 {
				_ = out.write('P', buf[:n])
			}
		}
	}()

	// DNS queries are answered by Tor's DNSPort.
	resolveDNS := func(query []byte, original []byte) {
		answer, err := ovpnclient.QueryDNS(*dnsPort, query)
		if err != nil {
			return
		}
		resp := ovpnclient.BuildDNSResponse(original, answer)
		if resp == nil || closed.Load() {
			return
		}
		_ = out.write('P', resp)
	}

	// Host -> tunnel.
	for {
		typ, payload, err := readFrame(os.Stdin)
		if err != nil {
			closed.Store(true)
			_ = tun.Close()
			return
		}
		switch typ {
		case 'Q':
			closed.Store(true)
			_ = tun.Close()
			return
		case 'P':
			if *dnsPort > 0 {
				if query, ok := ovpnclient.ExtractDNSQuery(payload); ok {
					pkt := append([]byte(nil), payload...)
					go resolveDNS(query, pkt)
					continue
				}
			}
			if _, err := tun.Write(payload); err != nil {
				closed.Store(true)
				_ = out.write('S', []byte(err.Error()))
				return
			}
		}
	}
}

var _ config.Logger = (*pipeLogger)(nil)
var _ = sync.Mutex{}
