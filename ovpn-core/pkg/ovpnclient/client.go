// Package ovpnclient contains the platform-independent glue around the
// OpenVPN protocol core: config parsing, SOCKS5 dialing through Tor, remote
// selection, tunnel information and DNS-over-Tor packet interception.
package ovpnclient

import (
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"sort"
	"time"

	"github.com/galang-rs/ovpn/pkg/config"
	"github.com/galang-rs/ovpn/pkg/tunnel"
)

// Dialer dials the OpenVPN remote through a local SOCKS5 proxy (Tor).
type Dialer struct {
	Addr string
}

func (d *Dialer) DialContext(ctx context.Context, network, endpoint string) (net.Conn, error) {
	var nd net.Dialer
	conn, err := nd.DialContext(ctx, "tcp", d.Addr)
	if err != nil {
		return nil, fmt.Errorf("socks5: dial proxy %s: %w", d.Addr, err)
	}

	if deadline, ok := ctx.Deadline(); ok {
		_ = conn.SetDeadline(deadline)
		defer func() { _ = conn.SetDeadline(time.Time{}) }()
	}

	host, portStr, err := net.SplitHostPort(endpoint)
	if err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("socks5: bad endpoint %q: %w", endpoint, err)
	}
	port, err := net.LookupPort("tcp", portStr)
	if err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("socks5: bad port %q: %w", portStr, err)
	}

	if _, err := conn.Write([]byte{0x05, 0x01, 0x00}); err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("socks5: greeting: %w", err)
	}
	var greet [2]byte
	if _, err := io.ReadFull(conn, greet[:]); err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("socks5: greeting reply: %w", err)
	}
	if greet[0] != 0x05 || greet[1] != 0x00 {
		_ = conn.Close()
		return nil, fmt.Errorf("socks5: proxy refused no-auth method (%x %x)", greet[0], greet[1])
	}

	req := []byte{0x05, 0x01, 0x00}
	ip := net.ParseIP(host)
	if v4 := ip.To4(); v4 != nil {
		req = append(req, 0x01)
		req = append(req, v4...)
	} else if v6 := ip.To16(); v6 != nil {
		req = append(req, 0x04)
		req = append(req, v6...)
	} else {
		if len(host) > 255 {
			_ = conn.Close()
			return nil, errors.New("socks5: hostname too long")
		}
		req = append(req, 0x03, byte(len(host)))
		req = append(req, host...)
	}
	req = append(req, byte(port>>8), byte(port))
	if _, err := conn.Write(req); err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("socks5: connect: %w", err)
	}

	var head [4]byte
	if _, err := io.ReadFull(conn, head[:]); err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("socks5: connect reply: %w", err)
	}
	if head[0] != 0x05 || head[1] != 0x00 {
		_ = conn.Close()
		return nil, fmt.Errorf("socks5: connect failed (reply %x)", head[1])
	}
	switch head[3] {
	case 0x01:
		_, err = io.ReadFull(conn, make([]byte, 4+2))
	case 0x04:
		_, err = io.ReadFull(conn, make([]byte, 16+2))
	case 0x03:
		var l [1]byte
		if _, err = io.ReadFull(conn, l[:]); err == nil {
			_, err = io.ReadFull(conn, make([]byte, int(l[0])+2))
		}
	default:
		err = fmt.Errorf("socks5: bad address type %d", head[3])
	}
	if err != nil {
		_ = conn.Close()
		return nil, fmt.Errorf("socks5: connect reply body: %w", err)
	}

	return conn, nil
}

// ParseConfig parses an .ovpn config text and validates that it has enough
// material to authenticate.
func ParseConfig(text string) (*config.OpenVPNOptions, error) {
	opts, err := config.ParseConfigText(text)
	if err != nil {
		return nil, err
	}
	if opts.Username == "" && len(opts.CA) == 0 && len(opts.Cert) == 0 {
		return nil, errors.New("ovpn: config has neither credentials nor certificates")
	}
	return opts, nil
}

// CandidateRemotes returns the config's remotes ordered so port 443 is tried
// first (ProtonVPN's TCP configs list 7770, 443 and 8443 for the same IP).
func CandidateRemotes(opts *config.OpenVPNOptions) []config.RemoteOption {
	seen := map[string]bool{}
	var out []config.RemoteOption
	add := func(r config.RemoteOption) {
		if r.Host == "" || r.Port == "" {
			return
		}
		key := r.Host + ":" + r.Port
		if seen[key] {
			return
		}
		seen[key] = true
		out = append(out, r)
	}
	for _, r := range opts.Remotes {
		add(r)
	}
	if len(out) == 0 && opts.Remote != "" && opts.Port != "" {
		add(config.RemoteOption{Host: opts.Remote, Port: opts.Port})
	}
	sort.SliceStable(out, func(i, j int) bool {
		return out[i].Port == "443" && out[j].Port != "443"
	})
	return out
}

// StartTunnel performs the OpenVPN handshake against one remote through the
// given SOCKS5 port and returns the running TUN data pipe.
func StartTunnel(ctx context.Context, opts *config.OpenVPNOptions, remote config.RemoteOption, socksPort int, logger config.Logger) (*tunnel.TUN, error) {
	o := *opts
	o.Remote = remote.Host
	o.Port = remote.Port
	cfg := config.NewConfig(config.WithOpenVPNOptions(&o), config.WithLogger(logger))
	dialer := &Dialer{Addr: fmt.Sprintf("127.0.0.1:%d", socksPort)}
	return tunnel.Start(ctx, dialer, cfg)
}

// FormatInfo renders the tunnel information for the platform bridge:
// ip|gateway|mtu|peer-id|netmask.
func FormatInfo(tun *tunnel.TUN) string {
	ti := tun.TunnelInfo()
	return fmt.Sprintf("%s|%s|%d|%d|%s", ti.IP, ti.GW, ti.MTU, ti.PeerID, ti.NetMask)
}

// ---------------------------------------------------------------- DNS helper

// ExtractDNSQuery returns the UDP payload of an IPv4 DNS query packet, if pkt is one.
func ExtractDNSQuery(pkt []byte) ([]byte, bool) {
	if len(pkt) < 28 || pkt[0]>>4 != 4 {
		return nil, false
	}
	ihl := int(pkt[0]&0x0f) * 4
	if ihl < 20 || len(pkt) < ihl+8 {
		return nil, false
	}
	if pkt[9] != 17 { // UDP
		return nil, false
	}
	if binary.BigEndian.Uint16(pkt[ihl+2:ihl+4]) != 53 {
		return nil, false
	}
	payload := pkt[ihl+8:]
	if len(payload) == 0 {
		return nil, false
	}
	return payload, true
}

// QueryDNS sends one raw DNS query to Tor's DNSPort on loopback.
func QueryDNS(dnsPort int, query []byte) ([]byte, error) {
	conn, err := net.DialTimeout("udp", fmt.Sprintf("127.0.0.1:%d", dnsPort), 5*time.Second)
	if err != nil {
		return nil, err
	}
	defer conn.Close()
	_ = conn.SetDeadline(time.Now().Add(10 * time.Second))
	if _, err := conn.Write(query); err != nil {
		return nil, err
	}
	buf := make([]byte, 65535)
	n, err := conn.Read(buf)
	if err != nil {
		return nil, err
	}
	if n <= 0 {
		return nil, errors.New("dns: empty reply")
	}
	return buf[:n], nil
}

// BuildDNSResponse wraps a DNS answer into an IPv4/UDP packet addressed back
// to the sender of the original query packet.
func BuildDNSResponse(original []byte, answer []byte) []byte {
	if len(original) < 28 || original[0]>>4 != 4 {
		return nil
	}
	ihl := int(original[0]&0x0f) * 4
	if ihl < 20 || len(original) < ihl+8 {
		return nil
	}
	udpLen := ihl + 8 + len(answer)
	if udpLen > 65535 {
		return nil
	}
	out := make([]byte, udpLen)
	copy(out[:ihl], original[:ihl])
	copy(out[12:16], original[16:20])
	copy(out[16:20], original[12:16])
	out[2] = byte(udpLen >> 8)
	out[3] = byte(udpLen)
	out[8] = 64
	out[10], out[11] = 0, 0
	binary.BigEndian.PutUint16(out[10:12], ipChecksum(out[:ihl]))

	copy(out[ihl:ihl+2], original[ihl+2:ihl+4])
	copy(out[ihl+2:ihl+4], original[ihl:ihl+2])
	binary.BigEndian.PutUint16(out[ihl+4:ihl+6], uint16(8+len(answer)))
	copy(out[ihl+8:], answer)

	checksum := udpChecksum(out[12:20], out[ihl:])
	binary.BigEndian.PutUint16(out[ihl+6:ihl+8], checksum)
	return out
}

func ipChecksum(header []byte) uint16 {
	var sum uint32
	for i := 0; i+1 < len(header); i += 2 {
		sum += uint32(binary.BigEndian.Uint16(header[i : i+2]))
	}
	for sum > 0xffff {
		sum = (sum & 0xffff) + (sum >> 16)
	}
	return ^uint16(sum)
}

func udpChecksum(pseudo []byte, udp []byte) uint16 {
	var sum uint32
	sum += uint32(binary.BigEndian.Uint16(pseudo[0:2]))
	sum += uint32(binary.BigEndian.Uint16(pseudo[2:4]))
	sum += uint32(binary.BigEndian.Uint16(pseudo[4:6]))
	sum += uint32(binary.BigEndian.Uint16(pseudo[6:8]))
	sum += 17
	sum += uint32(len(udp))
	for i := 0; i+1 < len(udp); i += 2 {
		sum += uint32(binary.BigEndian.Uint16(udp[i : i+2]))
	}
	if len(udp)%2 == 1 {
		sum += uint32(udp[len(udp)-1]) << 8
	}
	for sum > 0xffff {
		sum = (sum & 0xffff) + (sum >> 16)
	}
	cs := ^uint16(sum)
	if cs == 0 {
		cs = 0xffff
	}
	return cs
}
