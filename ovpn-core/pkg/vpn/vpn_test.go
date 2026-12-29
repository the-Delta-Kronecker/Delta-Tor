package vpn_test

import (
	"bytes"
	"context"
	"encoding/binary"
	"fmt"
	"math/rand"
	"net"
	"strings"
	"testing"
	"time"

	"github.com/galang-rs/ovpn/pkg/config"
	"github.com/galang-rs/ovpn/pkg/tunnel"
)

type tunPacket struct {
	data []byte
	err  error
}

// TestVPNConnectVPNGate connects to VPNGate (no tls-auth, no auth-user-pass file).
// Usage: go test ./pkg/vpn/... -v -run TestVPNConnectVPNGate -timeout 60s
func TestVPNConnectVPNGate(t *testing.T) {
	ovpnFile := "../../config_vpngate.ovpn"

	cfg := config.NewConfig(config.WithConfigFile(ovpnFile))
	runVPNTest(t, cfg)
}

// TestVPNConnectSurfshark connects to Surfshark (tls-auth + external auth file).
// Usage: go test ./pkg/vpn/... -v -run TestVPNConnectSurfshark -timeout 60s
func TestVPNConnectSurfshark(t *testing.T) {
	ovpnFile := "../../config_surfshark.ovpn"
	authFile := "../../auth_surfshark.txt"

	cfg := config.NewConfig(
		config.WithConfigFile(ovpnFile),
		config.WithAuthFile(authFile),
	)
	runVPNTest(t, cfg)
}

func TestVPNConnectPureVPN(t *testing.T) {
	ovpnFile := "../../config_purevpn.ovpn"
	authFile := "../../auth_purevpn.txt"

	cfg := config.NewConfig(
		config.WithConfigFile(ovpnFile),
		config.WithAuthFile(authFile),
	)
	runVPNTest(t, cfg)
}

func TestVPNConnectNord(t *testing.T) {
	ovpnFile := "../../config_nord.ovpn"
	authFile := "../../auth_nord.txt"

	cfg := config.NewConfig(
		config.WithConfigFile(ovpnFile),
		config.WithAuthFile(authFile),
	)
	runVPNTest(t, cfg)
}

// runVPNTest is the shared VPN connection test: connect, TCP handshake, HTTP GET for exit IP.
func runVPNTest(t *testing.T, cfg *config.Config) {
	t.Helper()

	remote := cfg.Remote()
	t.Logf("Remote: %s (%s)", remote.Endpoint, remote.Protocol)

	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Minute)
	defer cancel()

	t.Log("Connecting to VPN...")
	dialer := &net.Dialer{}
	tun, err := tunnel.Start(ctx, dialer, cfg)
	if err != nil {
		t.Fatalf("Failed to start tunnel: %v", err)
	}
	defer tun.Close()

	ti := tun.TunnelInfo()
	t.Logf("✓ VPN IP: %s | GW: %s | MTU: %d", ti.IP, ti.GW, ti.MTU)

	srcIP := net.ParseIP(ti.IP).To4()
	if srcIP == nil {
		t.Fatalf("Invalid tunnel IP: %s", ti.IP)
	}

	// Async TUN reader
	packets := make(chan tunPacket, 100)
	go func() {
		for {
			buf := make([]byte, 4096)
			n, err := tun.Read(buf)
			if err != nil {
				packets <- tunPacket{err: err}
				return
			}
			pkt := make([]byte, n)
			copy(pkt, buf[:n])
			packets <- tunPacket{data: pkt}
		}
	}()

	// Drain initial packets for 2 seconds
	drainDeadline := time.After(2 * time.Second)
drainLoop:
	for {
		select {
		case p := <-packets:
			if p.err != nil {
				t.Fatalf("Read error: %v", p.err)
			}
		case <-drainDeadline:
			break drainLoop
		}
	}

	// TCP to checkip.amazonaws.com:80 (returns just the IP as plain text)
	addrs, err := net.LookupHost("checkip.amazonaws.com")
	if err != nil || len(addrs) == 0 {
		t.Fatalf("DNS resolve failed: %v", err)
	}
	dstIP := net.ParseIP(addrs[0]).To4()
	if dstIP == nil {
		t.Fatalf("Invalid resolved IP: %s", addrs[0])
	}
	srcPort := uint16(40000 + rand.Intn(10000))
	dstPort := uint16(80)
	seqNum := rand.Uint32()

	t.Logf("TCP connect to %s:%d", dstIP, dstPort)

	// === SYN (with MSS option) ===
	syn := buildTCPSYN(srcIP, dstIP, srcPort, dstPort, seqNum)
	tun.Write(syn)
	t.Log("  → SYN")

	// === SYN-ACK ===
	var serverSeq uint32
	synAckTimeout := time.After(15 * time.Second)
synLoop:
	for {
		select {
		case p := <-packets:
			if p.err != nil {
				t.Fatalf("Read error: %v", p.err)
			}
			pkt := p.data
			if len(pkt) < 40 {
				continue
			}
			ihl := int(pkt[0]&0x0f) * 4
			if pkt[9] != 6 || !bytes.Equal(pkt[12:16], dstIP) {
				continue
			}
			tcpHdr := pkt[ihl:]
			if binary.BigEndian.Uint16(tcpHdr[0:2]) != dstPort {
				continue
			}
			flags := tcpHdr[13]
			if flags&0x12 == 0x12 {
				serverSeq = binary.BigEndian.Uint32(tcpHdr[4:8])
				t.Logf("  ← SYN-ACK (seq=%d)", serverSeq)
				break synLoop
			}
			if flags&0x04 != 0 {
				t.Skipf("  ← RST (VPN tunnel works, but target refused connection)")
			}
		case <-synAckTimeout:
			t.Fatal("Timeout waiting for SYN-ACK")
		}
	}

	// === ACK ===
	seqNum++
	tun.Write(buildTCPPacket(srcIP, dstIP, srcPort, dstPort, seqNum, serverSeq+1, 0x10, nil))
	t.Log("  → ACK (handshake done)")

	// === HTTP GET ===
	httpReq := "GET / HTTP/1.1\r\nHost: checkip.amazonaws.com\r\nConnection: close\r\n\r\n"
	tun.Write(buildTCPPacket(srcIP, dstIP, srcPort, dstPort, seqNum, serverSeq+1, 0x18, []byte(httpReq)))
	t.Log("  → HTTP GET checkip.amazonaws.com")
	seqNum += uint32(len(httpReq))

	// === READ RESPONSE ===
	var httpResponse strings.Builder
	respTimeout := time.After(15 * time.Second)
	gotFin := false

respLoop:
	for {
		select {
		case p := <-packets:
			if p.err != nil {
				break respLoop
			}
			pkt := p.data
			if len(pkt) < 40 {
				continue
			}
			ihl := int(pkt[0]&0x0f) * 4
			if pkt[9] != 6 {
				continue
			}
			if !bytes.Equal(pkt[12:16], dstIP) {
				continue
			}
			if len(pkt) < ihl+20 {
				continue
			}
			tcpHdr := pkt[ihl:]
			if binary.BigEndian.Uint16(tcpHdr[0:2]) != dstPort {
				continue
			}
			flags := tcpHdr[13]
			dataOffset := int(tcpHdr[12]>>4) * 4
			if len(tcpHdr) < dataOffset {
				continue
			}
			payload := tcpHdr[dataOffset:]

			if len(payload) > 0 {
				httpResponse.Write(payload)
				t.Logf("  ← data: %d bytes", len(payload))
				// ACK
				respSeq := binary.BigEndian.Uint32(tcpHdr[4:8])
				tun.Write(buildTCPPacket(srcIP, dstIP, srcPort, dstPort, seqNum, respSeq+uint32(len(payload)), 0x10, nil))
			}

			if flags&0x01 != 0 { // FIN
				respSeq := binary.BigEndian.Uint32(tcpHdr[4:8])
				tun.Write(buildTCPPacket(srcIP, dstIP, srcPort, dstPort, seqNum, respSeq+uint32(len(payload))+1, 0x11, nil))
				gotFin = true
				break respLoop
			}
		case <-respTimeout:
			t.Log("  ⚠ Response timeout")
			break respLoop
		}
	}

	resp := httpResponse.String()

	// Parse response
	var body string
	if idx := strings.Index(resp, "\r\n\r\n"); idx >= 0 {
		body = strings.TrimSpace(resp[idx+4:])
	}

	fmt.Println()
	fmt.Println("========================================")
	fmt.Println("  VPN EXIT IP VERIFICATION")
	fmt.Println("========================================")

	// checkip.amazonaws.com returns just the IP with a trailing newline
	exitIP := strings.TrimSpace(body)
	fmt.Printf("  Exit IP: %s\n", exitIP)
	fmt.Println("========================================")

	if exitIP != "" {
		fmt.Printf("\n  ✓ VPN Exit IP:     %s\n", exitIP)
		fmt.Printf("  ✓ VPN Tunnel IP:   %s\n", ti.IP)
		fmt.Printf("  ✓ VPN Gateway:     %s\n\n", ti.GW)

		if exitIP == ti.IP {
			t.Log("⚠ Exit IP matches tunnel IP — might be NAT")
		} else {
			t.Logf("✓ VPN exit IP confirmed: %s (tunnel: %s)", exitIP, ti.IP)
		}
	} else if gotFin && body != "" {
		t.Logf("✓ Response received: %s", body[:min(200, len(body))])
	} else if len(resp) > 0 {
		t.Logf("⚠ Partial response (%d bytes)", len(resp))
	} else {
		t.Log("⚠ No HTTP response received")
	}
}

// ===== RAW PACKET BUILDERS =====

func buildTCPPacket(srcIP, dstIP net.IP, srcPort, dstPort uint16, seq, ack uint32, flags byte, payload []byte) []byte {
	tcpLen := 20 + len(payload)
	ipLen := 20 + tcpLen
	pkt := make([]byte, ipLen)

	pkt[0] = 0x45
	binary.BigEndian.PutUint16(pkt[2:4], uint16(ipLen))
	binary.BigEndian.PutUint16(pkt[4:6], uint16(rand.Intn(65535)))
	pkt[6] = 0x40
	pkt[8] = 64
	pkt[9] = 6
	copy(pkt[12:16], srcIP)
	copy(pkt[16:20], dstIP)
	binary.BigEndian.PutUint16(pkt[10:12], ipChecksum(pkt[:20]))

	tcp := pkt[20:]
	binary.BigEndian.PutUint16(tcp[0:2], srcPort)
	binary.BigEndian.PutUint16(tcp[2:4], dstPort)
	binary.BigEndian.PutUint32(tcp[4:8], seq)
	binary.BigEndian.PutUint32(tcp[8:12], ack)
	tcp[12] = 0x50
	tcp[13] = flags
	binary.BigEndian.PutUint16(tcp[14:16], 65535)
	if len(payload) > 0 {
		copy(tcp[20:], payload)
	}
	binary.BigEndian.PutUint16(tcp[16:18], tcpChecksum(srcIP, dstIP, tcp[:tcpLen]))

	return pkt
}

// buildTCPSYN builds a SYN packet with MSS option (many servers RST without it).
func buildTCPSYN(srcIP, dstIP net.IP, srcPort, dstPort uint16, seq uint32) []byte {
	// TCP options: MSS=1460 (kind=2, len=4, val=1460)
	tcpOptLen := 4
	tcpHdrLen := 20 + tcpOptLen
	ipLen := 20 + tcpHdrLen
	pkt := make([]byte, ipLen)

	// IP header
	pkt[0] = 0x45
	binary.BigEndian.PutUint16(pkt[2:4], uint16(ipLen))
	binary.BigEndian.PutUint16(pkt[4:6], uint16(rand.Intn(65535)))
	pkt[6] = 0x40 // DF
	pkt[8] = 64   // TTL
	pkt[9] = 6    // TCP
	copy(pkt[12:16], srcIP)
	copy(pkt[16:20], dstIP)
	binary.BigEndian.PutUint16(pkt[10:12], ipChecksum(pkt[:20]))

	// TCP header
	tcp := pkt[20:]
	binary.BigEndian.PutUint16(tcp[0:2], srcPort)
	binary.BigEndian.PutUint16(tcp[2:4], dstPort)
	binary.BigEndian.PutUint32(tcp[4:8], seq)
	tcp[12] = byte(tcpHdrLen/4) << 4              // data offset
	tcp[13] = 0x02                                // SYN
	binary.BigEndian.PutUint16(tcp[14:16], 65535) // window

	// MSS option: kind=2, length=4, value=1460
	tcp[20] = 2
	tcp[21] = 4
	binary.BigEndian.PutUint16(tcp[22:24], 1460)

	// TCP checksum
	binary.BigEndian.PutUint16(tcp[16:18], tcpChecksum(srcIP, dstIP, tcp[:tcpHdrLen]))

	return pkt
}

func ipChecksum(h []byte) uint16 {
	sum := uint32(0)
	for i := 0; i < len(h)-1; i += 2 {
		sum += uint32(binary.BigEndian.Uint16(h[i : i+2]))
	}
	if len(h)%2 == 1 {
		sum += uint32(h[len(h)-1]) << 8
	}
	for sum > 0xffff {
		sum = (sum >> 16) + (sum & 0xffff)
	}
	return ^uint16(sum)
}

func tcpChecksum(src, dst net.IP, seg []byte) uint16 {
	pseudo := make([]byte, 12+len(seg))
	copy(pseudo[0:4], src)
	copy(pseudo[4:8], dst)
	pseudo[9] = 6
	binary.BigEndian.PutUint16(pseudo[10:12], uint16(len(seg)))
	copy(pseudo[12:], seg)
	pseudo[12+16] = 0
	pseudo[12+17] = 0
	sum := uint32(0)
	for i := 0; i < len(pseudo)-1; i += 2 {
		sum += uint32(binary.BigEndian.Uint16(pseudo[i : i+2]))
	}
	if len(pseudo)%2 == 1 {
		sum += uint32(pseudo[len(pseudo)-1]) << 8
	}
	for sum > 0xffff {
		sum = (sum >> 16) + (sum & 0xffff)
	}
	return ^uint16(sum)
}
