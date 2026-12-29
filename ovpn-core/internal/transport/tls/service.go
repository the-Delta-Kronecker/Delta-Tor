// Package tlssession implements the TLS handshake and key exchange
// over the OpenVPN control channel. Uses Go's standard crypto/tls.
package tlssession

import (
	"bytes"
	"crypto/tls"
	"crypto/x509"
	"encoding/binary"
	"fmt"
	"io"
	"net"
	"os"
	"strings"
	"sync"
	"time"

	"github.com/galang-rs/ovpn/internal/domain"
	"github.com/galang-rs/ovpn/internal/session"
	"github.com/galang-rs/ovpn/internal/worker"
	"github.com/galang-rs/ovpn/pkg/config"
)

// Service is the TLS session service.
type Service struct {
	// NotifyTLS receives notifications (e.g., reset).
	NotifyTLS chan *domain.Notification

	// TLSRecordUp moves TLS records up from the control channel.
	TLSRecordUp chan []byte

	// TLSRecordDown is set during wiring.
	TLSRecordDown *chan []byte

	// KeyUp sends the derived DataChannelKey to the data channel.
	KeyUp *chan *session.DataChannelKey
}

// StartWorkers starts the TLS session worker.
func (svc *Service) StartWorkers(cfg *config.Config, wm *worker.Manager, sm *session.Manager) {
	ws := &tlsWorkerState{
		logger:         cfg.Logger(),
		config:         cfg,
		notifyTLS:      svc.NotifyTLS,
		tlsRecordUp:    svc.TLSRecordUp,
		tlsRecordDown:  *svc.TLSRecordDown,
		keyUp:          *svc.KeyUp,
		session:        sm,
		workersManager: wm,
	}
	wm.StartWorker(ws.mainWorker)
}

type tlsWorkerState struct {
	logger         config.Logger
	config         *config.Config
	notifyTLS      <-chan *domain.Notification
	tlsRecordUp    <-chan []byte
	tlsRecordDown  chan<- []byte
	keyUp          chan<- *session.DataChannelKey
	session        *session.Manager
	workersManager *worker.Manager
}

func (ws *tlsWorkerState) mainWorker() {
	workerName := "tls: mainWorker"
	defer func() {
		ws.workersManager.OnWorkerDone(workerName)
		ws.workersManager.StartShutdown()
	}()
	ws.logger.Debugf("%s: started, waiting for notification", workerName)

	for {
		select {
		case <-ws.notifyTLS:
			ws.logger.Debugf("%s: got notification, starting TLS handshake", workerName)
			if err := ws.doHandshake(); err != nil {
				// During shutdown, handshake failures (EOF) are expected —
				// the underlying connection is being closed. Don't log as error.
				select {
				case <-ws.workersManager.ShouldShutdown():
					ws.logger.Debugf("%s: handshake interrupted by shutdown: %s", workerName, err)
				default:
					ws.logger.Errorf("%s: handshake failed: %s", workerName, err)
				}
				select {
				case ws.session.Failure <- fmt.Errorf("tls handshake: %w", err):
				default:
				}
				return
			}
		case <-ws.workersManager.ShouldShutdown():
			return
		}
	}
}

// controlConn is a synthetic net.Conn that reads/writes TLS records through channels.
type controlConn struct {
	readCh   <-chan []byte
	writeCh  chan<- []byte
	readBuf  []byte
	closed   chan struct{}
	shutdown <-chan any // closed when the worker manager is shutting down
	mu       sync.Mutex

	// Deadline support
	readDeadline time.Time
	deadlineMu   sync.Mutex
}

func newControlConn(readCh <-chan []byte, writeCh chan<- []byte, shutdown <-chan any) *controlConn {
	return &controlConn{
		readCh:   readCh,
		writeCh:  writeCh,
		closed:   make(chan struct{}),
		shutdown: shutdown,
	}
}

func (c *controlConn) Read(b []byte) (int, error) {
	if len(c.readBuf) > 0 {
		n := copy(b, c.readBuf)
		c.readBuf = c.readBuf[n:]
		return n, nil
	}

	// Build a deadline timer if set
	c.deadlineMu.Lock()
	deadline := c.readDeadline
	c.deadlineMu.Unlock()

	var timerCh <-chan time.Time
	if !deadline.IsZero() {
		remaining := time.Until(deadline)
		if remaining <= 0 {
			return 0, os.ErrDeadlineExceeded
		}
		timer := time.NewTimer(remaining)
		defer timer.Stop()
		timerCh = timer.C
	}

	select {
	case data := <-c.readCh:
		if len(data) == 0 {
			return 0, io.EOF
		}
		n := copy(b, data)
		if n < len(data) {
			c.readBuf = data[n:]
		}
		return n, nil
	case <-timerCh:
		return 0, os.ErrDeadlineExceeded
	case <-c.closed:
		return 0, io.EOF
	case <-c.shutdown:
		return 0, io.EOF
	}
}

func (c *controlConn) Write(b []byte) (int, error) {
	data := make([]byte, len(b))
	copy(data, b)
	select {
	case c.writeCh <- data:
		return len(b), nil
	case <-c.closed:
		return 0, io.ErrClosedPipe
	case <-c.shutdown:
		return 0, io.ErrClosedPipe
	}
}

func (c *controlConn) Close() error {
	c.mu.Lock()
	defer c.mu.Unlock()
	select {
	case <-c.closed:
	default:
		close(c.closed)
	}
	return nil
}

func (c *controlConn) LocalAddr() net.Addr  { return &net.TCPAddr{} }
func (c *controlConn) RemoteAddr() net.Addr { return &net.TCPAddr{} }
func (c *controlConn) SetDeadline(t time.Time) error {
	c.SetReadDeadline(t)
	return nil
}
func (c *controlConn) SetReadDeadline(t time.Time) error {
	c.deadlineMu.Lock()
	c.readDeadline = t
	c.deadlineMu.Unlock()
	return nil
}
func (c *controlConn) SetWriteDeadline(t time.Time) error { return nil }

func (ws *tlsWorkerState) doHandshake() error {
	opts := ws.config.OpenVPNOptions()

	// Build TLS config
	// OpenVPN servers use non-standard CN (e.g., "VPN Server") that won't match
	// the hostname, so we skip hostname verification but still verify the cert chain.
	tlsCfg := &tls.Config{
		InsecureSkipVerify: true, // chain and key usage are checked in VerifyPeerCertificate below
		MinVersion:         tls.VersionTLS12,
		MaxVersion:         tls.VersionTLS12,
	}

	// Load CA if available — used for chain verification via VerifyPeerCertificate
	var caPool *x509.CertPool
	if len(opts.CA) > 0 {
		caPool = x509.NewCertPool()
		caPool.AppendCertsFromPEM(opts.CA)
	} else if opts.CAPath != "" {
		caData, err := os.ReadFile(opts.CAPath)
		if err != nil {
			return fmt.Errorf("read CA: %w", err)
		}
		caPool = x509.NewCertPool()
		caPool.AppendCertsFromPEM(caData)
	}
	if caPool != nil {
		tlsCfg.RootCAs = caPool
		// The config carries the server CA, so enforce the chain and the
		// serverAuth extended key usage (the OpenVPN equivalent of
		// remote-cert-tls server). Hostname verification is deliberately not
		// done: the config connects to bare IPs.
		tlsCfg.VerifyPeerCertificate = func(rawCerts [][]byte, _ [][]*x509.Certificate) error {
			if len(rawCerts) == 0 {
				return fmt.Errorf("tls: no server certificate presented")
			}
			cert, err := x509.ParseCertificate(rawCerts[0])
			if err != nil {
				return fmt.Errorf("tls: parse server cert: %w", err)
			}
			intermediates := x509.NewCertPool()
			for _, raw := range rawCerts[1:] {
				if c, err := x509.ParseCertificate(raw); err == nil {
					intermediates.AddCert(c)
				}
			}
			_, err = cert.Verify(x509.VerifyOptions{
				Roots:         caPool,
				Intermediates: intermediates,
				KeyUsages:     []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth},
			})
			if err != nil {
				return fmt.Errorf("tls: CA verification: %w", err)
			}
			return nil
		}
	}

	// Load client cert/key if available
	if len(opts.Cert) > 0 && len(opts.Key) > 0 {
		cert, err := tls.X509KeyPair(opts.Cert, opts.Key)
		if err != nil {
			return fmt.Errorf("parse cert/key: %w", err)
		}
		tlsCfg.Certificates = []tls.Certificate{cert}
	} else if opts.CertPath != "" && opts.KeyPath != "" {
		cert, err := tls.LoadX509KeyPair(opts.CertPath, opts.KeyPath)
		if err != nil {
			return fmt.Errorf("load cert/key: %w", err)
		}
		tlsCfg.Certificates = []tls.Certificate{cert}
	}

	// Create the control channel net.Conn
	cc := newControlConn(ws.tlsRecordUp, ws.tlsRecordDown, ws.workersManager.ShouldShutdown())
	defer cc.Close()

	// TLS handshake
	tlsConn := tls.Client(cc, tlsCfg)
	if err := tlsConn.Handshake(); err != nil {
		return fmt.Errorf("tls handshake: %w", err)
	}
	ws.logger.Infof("TLS handshake completed (version: %s)", tlsVersionString(tlsConn.ConnectionState().Version))

	// Send key exchange (client key source)
	if err := ws.sendKeyExchange(tlsConn); err != nil {
		return fmt.Errorf("key exchange: %w", err)
	}
	ws.session.SetNegotiationState(domain.S_SENT_KEY)

	// Read server key response
	remoteKey, serverOptions, err := ws.readServerKeyResponse(tlsConn)
	if err != nil {
		return fmt.Errorf("server response: %w", err)
	}
	ws.logger.Debugf("Remote options: %s", serverOptions)

	// Init tunnel info from server options
	if err := ws.session.InitTunnelInfo(serverOptions); err != nil {
		ws.logger.Warnf("tls: parse server options: %s", err)
	}

	// Add remote key
	key, err := ws.session.ActiveKey()
	if err != nil {
		return err
	}
	key.AddRemoteKey(remoteKey)
	ws.session.SetNegotiationState(domain.S_GOT_KEY)

	// Send PUSH_REQUEST
	if err := ws.sendPushRequest(tlsConn); err != nil {
		return fmt.Errorf("push request: %w", err)
	}

	// Read PUSH_REPLY
	if err := ws.readPushReply(tlsConn); err != nil {
		ws.logger.Warnf("tls: push reply: %s", err)
	}

	// Progress to ACTIVE state
	ws.session.SetNegotiationState(domain.S_ACTIVE)

	// Generate data channel keys
	opts = ws.config.OpenVPNOptions()
	localSID := ws.session.LocalSessionID()
	remoteSID := ws.session.RemoteSessionID()
	if err := key.DeriveKeys(opts.Cipher, opts.Auth, localSID, remoteSID); err != nil {
		return fmt.Errorf("derive keys: %w", err)
	}

	// Send key to data channel
	select {
	case ws.keyUp <- key:
	case <-ws.workersManager.ShouldShutdown():
		return worker.ErrShutdown
	}

	ws.session.SetNegotiationState(domain.S_GENERATED_KEYS)
	return nil
}

// encodeOptionString encodes a string in OpenVPN format: uint16(len+1) + data + 0x00
func encodeOptionString(s string) []byte {
	data := make([]byte, 2)
	binary.BigEndian.PutUint16(data, uint16(len(s))+1)
	data = append(data, []byte(s)...)
	data = append(data, 0x00)
	return data
}

// decodeOptionString decodes an OpenVPN option string from bytes.
func decodeOptionString(b []byte) (string, int, error) {
	if len(b) < 2 {
		return "", 0, fmt.Errorf("option string too short")
	}
	length := int(binary.BigEndian.Uint16(b[:2]))
	if length == 0 {
		return "", 2, nil
	}
	total := 2 + length
	if len(b) < total {
		return "", 0, fmt.Errorf("option string truncated: need %d, have %d", total, len(b))
	}
	// strip trailing null
	s := string(b[2 : total-1])
	return s, total, nil
}

func (ws *tlsWorkerState) sendKeyExchange(conn *tls.Conn) error {
	opts := ws.config.OpenVPNOptions()

	key, err := ws.session.ActiveKey()
	if err != nil {
		return err
	}

	localKey := key.LocalKey()
	var out bytes.Buffer

	// Control message header: 4 zero bytes
	out.Write([]byte{0x00, 0x00, 0x00, 0x00})

	// Key method: 0x02
	out.WriteByte(0x02)

	// KeySource: PreMaster(48) + R1(32) + R2(32) = 112 bytes
	out.Write(localKey.PreMaster[:])
	out.Write(localKey.Random1[:])
	out.Write(localKey.Random2[:])

	// Options string (null-terminated, length-prefixed)
	out.Write(encodeOptionString(opts.ServerOptionsString()))

	// Username (empty string if not set)
	out.Write(encodeOptionString(opts.Username))

	// Password (empty string if not set)
	out.Write(encodeOptionString(opts.Password))

	// Peer info
	peerInfo := fmt.Sprintf("IV_VER=%s\nIV_PROTO=%s\n", "2.5.5", "2")
	out.Write(encodeOptionString(peerInfo))

	_, err = conn.Write(out.Bytes())
	return err
}

// readServerKeyResponse reads the server's control message containing the remote key.
func (ws *tlsWorkerState) readServerKeyResponse(conn *tls.Conn) (*session.KeySource, string, error) {
	buf := make([]byte, 1<<17)
	n, err := conn.Read(buf)
	if err != nil {
		return nil, "", fmt.Errorf("read server key: %w", err)
	}
	data := buf[:n]

	// Validate header (4 zero bytes)
	if len(data) < 4 {
		return nil, "", fmt.Errorf("server response too short: %d", len(data))
	}
	if !bytes.Equal(data[:4], []byte{0, 0, 0, 0}) {
		return nil, "", fmt.Errorf("invalid server response header")
	}

	// Check for AUTH_FAILED
	if bytes.Contains(data, []byte("AUTH_FAILED")) {
		return nil, "", fmt.Errorf("server says: authentication failed")
	}

	// key_method byte at offset 4
	if len(data) < 71 {
		return nil, "", fmt.Errorf("server response too short for key method 2: %d", len(data))
	}
	keyMethod := data[4]
	if keyMethod != 2 {
		return nil, "", fmt.Errorf("unsupported key method: %d", keyMethod)
	}

	// Server KeySource: R1(32) + R2(32) at offset 5..69, NO PreMaster
	var r1, r2 [32]byte
	copy(r1[:], data[5:37])
	copy(r2[:], data[37:69])

	// Parse options string at offset 69
	optStr, _, err := decodeOptionString(data[69:])
	if err != nil {
		ws.logger.Warnf("tls: decode server options: %s", err)
	}

	remoteKey := &session.KeySource{
		Random1: r1,
		Random2: r2,
		// Server does not send PreMaster — it stays zeroed
	}
	return remoteKey, optStr, nil
}

func (ws *tlsWorkerState) sendPushRequest(conn *tls.Conn) error {
	data := append([]byte("PUSH_REQUEST"), 0x00)
	_, err := conn.Write(data)
	return err
}

func (ws *tlsWorkerState) readPushReply(conn *tls.Conn) error {
	buf := make([]byte, 1<<17)
	// Use a generous deadline — servers may authenticate async before sending PUSH_REPLY.
	conn.SetReadDeadline(time.Now().Add(30 * time.Second))

	for {
		n, err := conn.Read(buf)
		if err != nil {
			return fmt.Errorf("read push reply: %w", err)
		}
		data := buf[:n]

		ws.logger.Debugf("tls: received %d bytes: %q", n, string(data[:min(n, 80)]))

		if bytes.HasPrefix(data, []byte("PUSH_REPLY")) {
			ws.logger.Debugf("tls: push reply: %s", string(data))
			ws.parsePushReply(data)
			return nil
		}
		if bytes.HasPrefix(data, []byte("AUTH_FAILED")) {
			return fmt.Errorf("server says: authentication failed")
		}
		// Skip any intermediate server message (e.g. auth confirmation,
		// NCP negotiation, soft-reset, etc.) and keep reading.
		ws.logger.Debugf("tls: skip non-push message: %q", string(data[:min(n, 60)]))
	}
}

func (ws *tlsWorkerState) parsePushReply(data []byte) {
	ti := &domain.TunnelInfo{PeerID: -1}

	// Strip trailing null if present
	reply := string(data)
	if len(reply) > 0 && reply[len(reply)-1] == 0 {
		reply = reply[:len(reply)-1]
	}

	// Track whether route-gateway was explicitly set (takes priority over
	// ifconfig's second arg, which may be a netmask in subnet topology).
	var ifconfigArg2 string
	routeGWSet := false

	parts := strings.Split(reply, ",")
	for _, part := range parts {
		fields := strings.Fields(strings.TrimSpace(part))
		if len(fields) < 1 {
			continue
		}
		switch fields[0] {
		case "ifconfig":
			if len(fields) >= 3 {
				ti.IP = fields[1]
				ifconfigArg2 = fields[2] // netmask (subnet topology) or gw (routed topology)
				ti.NetMask = fields[2]
			} else if len(fields) >= 2 {
				ti.IP = fields[1]
			}
		case "ifconfig-ipv6":
			if len(fields) >= 2 {
				ipv6Parts := strings.Split(fields[1], "/")
				ti.IPv6 = ipv6Parts[0]
				if len(ipv6Parts) > 1 {
					ti.IPv6NetMask = ipv6Parts[1]
				}
				if len(fields) >= 3 {
					ti.GW6 = fields[2]
				}
			}
		case "peer-id":
			if len(fields) >= 2 {
				var pid int
				fmt.Sscanf(fields[1], "%d", &pid)
				ti.PeerID = pid
			}
		case "route-gateway":
			if len(fields) >= 2 {
				ti.GW = fields[1]
				routeGWSet = true
			}
		case "route":
			if len(fields) >= 2 && !routeGWSet && ti.GW == "" {
				ti.GW = fields[1]
			}
		case "tun-mtu":
			if len(fields) >= 2 {
				var mtu int
				fmt.Sscanf(fields[1], "%d", &mtu)
				ti.MTU = mtu
			}
		case "comp-lzo":
			// "comp-lzo no" = LZO framing enabled but no actual compression (0xFA marker).
			// "comp-lzo" alone (no arg) also requires framing per spec.
			if len(fields) == 1 || fields[1] == "no" {
				ti.Compress = string(config.CompressionLZONo)
			}
		case "compress":
			if len(fields) == 1 {
				ti.Compress = string(config.CompressionEmpty)
			} else if fields[1] == "stub" {
				ti.Compress = string(config.CompressionStub)
			}
		}
	}

	// In routed topology ifconfig is <IP> <GW>; in subnet topology it's
	// <IP> <NETMASK>.  route-gateway always provides the correct GW in
	// subnet topology, so only fall back to ifconfigArg2 when no
	// route-gateway was seen.
	if !routeGWSet && ifconfigArg2 != "" {
		ti.GW = ifconfigArg2
	}

	if ti.IP != "" {
		ws.session.UpdateTunnelInfo(ti)
	}
}

func tlsVersionString(ver uint16) string {
	switch ver {
	case tls.VersionTLS10:
		return "TLS 1.0"
	case tls.VersionTLS11:
		return "TLS 1.1"
	case tls.VersionTLS12:
		return "TLS 1.2"
	case tls.VersionTLS13:
		return "TLS 1.3"
	default:
		return fmt.Sprintf("0x%04x", ver)
	}
}
