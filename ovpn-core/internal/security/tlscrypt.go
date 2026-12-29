package security

import (
	"crypto/aes"
	"crypto/cipher"
	"crypto/hmac"
	"crypto/sha256"
	"encoding/binary"
	"errors"
	"sync"
	"time"
)

const (
	tlsCryptTagSize = 32
	tlsCryptIVSize  = 16
	tlsCryptHeader  = 9 // opcode/key-id + session id
	tlsCryptPIDSize = 8 // packet id (4) + net time (4)
	tlsCryptOffTag  = tlsCryptHeader + tlsCryptPIDSize
	tlsCryptOffCT   = tlsCryptOffTag + tlsCryptTagSize
	tlsCryptKeySize = 32
	tlsCryptCTRSize = 16
)

// TLSCrypt implements OpenVPN's --tls-crypt control channel wrapping
// (SIV-like construction: HMAC-SHA256 over header||packet-id||plaintext,
// AES-256-CTR encrypted with the first 16 bytes of the tag as IV).
//
// A client uses key-direction inverse (1), so the second half of the static
// key wraps outgoing packets and the first half unwraps incoming ones.
type TLSCrypt struct {
	encCipher cipher.Block
	decCipher cipher.Block
	writeHMAC []byte
	readHMAC  []byte

	mu       sync.Mutex
	sendPID  uint32
	lastTime uint32
	lastPID  uint32
	haveLast bool
}

// NewTLSCrypt builds a client-side tls-crypt context from a raw 256-byte
// OpenVPN static key (the bytes inside the PEM-like block).
func NewTLSCrypt(rawKey []byte) (*TLSCrypt, error) {
	if len(rawKey) < 256 {
		return nil, errors.New("tls-crypt: static key too short")
	}

	encKey, decKey, err := GetCipherKeys(rawKey, "1")
	if err != nil {
		return nil, err
	}
	writeKey, readKey, err := GetHMACKeys(rawKey, "1")
	if err != nil {
		return nil, err
	}

	encBlock, err := aes.NewCipher(encKey[:tlsCryptKeySize])
	if err != nil {
		return nil, err
	}
	decBlock, err := aes.NewCipher(decKey[:tlsCryptKeySize])
	if err != nil {
		return nil, err
	}

	return &TLSCrypt{
		encCipher: encBlock,
		decCipher: decBlock,
		writeHMAC: append([]byte(nil), writeKey[:tlsCryptKeySize]...),
		readHMAC:  append([]byte(nil), readKey[:tlsCryptKeySize]...),
		sendPID:   1,
	}, nil
}

// Wrap encrypts and authenticates a complete serialized control packet:
// [opcode|keyid(1)][session_id(8)][acks...] -> on-wire tls-crypt packet.
func (c *TLSCrypt) Wrap(packet []byte) []byte {
	if len(packet) < tlsCryptHeader {
		return packet
	}

	c.mu.Lock()
	pid := c.sendPID
	c.sendPID++
	c.mu.Unlock()

	now := uint32(time.Now().Unix())
	header := packet[:tlsCryptHeader]
	msg := packet[tlsCryptHeader:]

	out := make([]byte, 0, tlsCryptHeader+tlsCryptPIDSize+tlsCryptTagSize+len(msg))
	out = append(out, header...)
	var pidBuf [8]byte
	binary.BigEndian.PutUint32(pidBuf[0:4], pid)
	binary.BigEndian.PutUint32(pidBuf[4:8], now)
	out = append(out, pidBuf[:]...)

	mac := hmac.New(sha256.New, c.writeHMAC)
	mac.Write(out)
	mac.Write(msg)
	tag := mac.Sum(nil)

	out = append(out, tag...)

	ct := make([]byte, len(msg))
	iv := tag[:tlsCryptIVSize]
	cipher.NewCTR(c.encCipher, iv).XORKeyStream(ct, msg)
	out = append(out, ct...)
	return out
}

// Unwrap verifies and decrypts an on-wire tls-crypt packet back into the
// serialized control packet the rest of the stack expects.
func (c *TLSCrypt) Unwrap(raw []byte) ([]byte, error) {
	if len(raw) < tlsCryptOffCT {
		return nil, errors.New("tls-crypt: packet too short")
	}

	header := raw[:tlsCryptHeader]
	pidBuf := raw[tlsCryptHeader:tlsCryptOffTag]
	tag := raw[tlsCryptOffTag:tlsCryptOffCT]
	ct := raw[tlsCryptOffCT:]

	plain := make([]byte, len(ct))
	iv := tag[:tlsCryptIVSize]
	cipher.NewCTR(c.decCipher, iv).XORKeyStream(plain, ct)

	mac := hmac.New(sha256.New, c.readHMAC)
	mac.Write(raw[:tlsCryptOffTag])
	mac.Write(plain)
	expected := mac.Sum(nil)
	if !hmac.Equal(tag, expected) {
		return nil, errors.New("tls-crypt: authentication failed")
	}

	pid := binary.BigEndian.Uint32(pidBuf[0:4])
	ts := binary.BigEndian.Uint32(pidBuf[4:8])

	c.mu.Lock()
	if c.haveLast {
		if ts < c.lastTime || (ts == c.lastTime && pid <= c.lastPID) {
			c.mu.Unlock()
			return nil, errors.New("tls-crypt: replayed packet")
		}
	}
	c.lastTime = ts
	c.lastPID = pid
	c.haveLast = true
	c.mu.Unlock()

	out := make([]byte, 0, len(header)+len(plain))
	out = append(out, header...)
	out = append(out, plain...)
	return out, nil
}
