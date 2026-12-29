package config

import (
	"errors"
	"fmt"
	"strings"
)

// Compression describes a Compression type.
type Compression string

const (
	CompressionStub  = Compression("stub")
	CompressionEmpty = Compression("empty")
	CompressionLZONo = Compression("lzo-no")
)

// Proto is the main vpn mode (TCP or UDP).
type Proto string

func (p Proto) String() string { return string(p) }

const (
	ProtoTCP = Proto("tcp")
	ProtoUDP = Proto("udp")
)

// ErrBadConfig is the error returned for invalid config files.
var ErrBadConfig = errors.New("openvpn: bad config")

// SupportedCiphers defines supported ciphers.
var SupportedCiphers = []string{
	"AES-128-CBC", "AES-192-CBC", "AES-256-CBC",
	"AES-128-GCM", "AES-192-GCM", "AES-256-GCM",
}

// SupportedAuth defines supported authentication methods.
var SupportedAuth = []string{
	"SHA1", "SHA256", "SHA512",
}

// RemoteOption is one `remote host port` line from an .ovpn file.
type RemoteOption struct {
	Host string
	Port string
}

// OpenVPNOptions contains all relevant openvpn configuration options.
type OpenVPNOptions struct {
	Remote       string
	Port         string
	Remotes      []RemoteOption
	Proto        Proto
	Username     string
	Password     string
	CAPath       string
	CertPath     string
	KeyPath      string
	CA           []byte
	Cert         []byte
	Key          []byte
	Cipher       string
	Auth         string
	TLSMaxVer    string
	TLSAuthPath  string
	TLSCryptPath string
	TLSAuth      []byte
	TLSCrypt     []byte
	Compress     Compression
	ProxyOBFS4   string
	KeyDirection string
}

// ShouldLoadCertsFromPath returns true when certs should be loaded from file paths.
func (o *OpenVPNOptions) ShouldLoadCertsFromPath() bool {
	return o.CertPath != "" && o.KeyPath != "" && o.CAPath != ""
}

// HasAuthInfo returns true if authentication info is available.
func (o *OpenVPNOptions) HasAuthInfo() bool {
	if o.CertPath != "" && o.KeyPath != "" && o.CAPath != "" {
		return true
	}
	if len(o.Cert) != 0 && len(o.Key) != 0 && len(o.CA) != 0 {
		return true
	}
	if o.Username != "" && o.Password != "" {
		return true
	}
	if len(o.TLSAuth) != 0 || len(o.TLSCrypt) != 0 {
		return true
	}
	return false
}

// clientOptions is the options line we pass to the OpenVPN server.
const clientOptions = "V4,dev-type tun,link-mtu %d,tun-mtu 1500,proto %sv4,%scipher %s,auth %s,keysize %s,key-method 2,tls-client"

// ServerOptionsString produces the comma-separated options string for the server.
func (o *OpenVPNOptions) ServerOptionsString() string {
	if o.Cipher == "" {
		return ""
	}
	keysize := strings.Split(o.Cipher, "-")[1]
	proto := strings.ToUpper(ProtoUDP.String())
	if o.Proto == ProtoTCP {
		proto = strings.ToUpper(ProtoTCP.String())
	}

	// For AEAD ciphers (GCM, CHACHA20-POLY1305), auth is [null-digest] in the
	// options string because AEAD provides its own authentication.
	authStr := o.Auth
	if strings.Contains(o.Cipher, "GCM") || strings.Contains(o.Cipher, "CHACHA20") {
		authStr = "[null-digest]"
	}

	// link-mtu depends on cipher overhead
	linkMTU := 1549
	if strings.Contains(o.Cipher, "GCM") {
		linkMTU = 1522
	}

	// Extra options for compatibility: comp-lzo is only added for configs
	// that explicitly disable LZO compression (comp-lzo no).
	// Do NOT add it for tls-auth configs that use compress/compress stub.
	extra := ""
	if o.Compress == CompressionLZONo {
		extra = "comp-lzo,"
	}

	s := fmt.Sprintf(clientOptions, linkMTU, proto, extra, o.Cipher, authStr, keysize)

	// Add tls-auth indicator if applicable
	if len(o.TLSAuth) > 0 {
		s += ",tls-auth"
	}

	switch o.Compress {
	case CompressionStub:
		s += ",compress stub"
	case CompressionLZONo:
		s += ",lzo-comp no"
	case CompressionEmpty:
		s += ",compress"
	}
	return s
}

// hasElement checks if a string is present in a slice.
func hasElement(el string, arr []string) bool {
	for _, v := range arr {
		if v == el {
			return true
		}
	}
	return false
}
