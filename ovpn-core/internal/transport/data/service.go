// Package data implements the OpenVPN data channel (encrypt/decrypt).
package data

import (
	"crypto/aes"
	"crypto/cipher"
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha1"
	"crypto/sha256"
	"crypto/sha512"
	"encoding/binary"
	"errors"
	"fmt"
	"hash"
	"strings"
	"time"

	"github.com/galang-rs/ovpn/internal/domain"
	"github.com/galang-rs/ovpn/internal/session"
	"github.com/galang-rs/ovpn/internal/worker"
	"github.com/galang-rs/ovpn/pkg/config"
)

var (
	ErrDecrypt     = errors.New("data: decryption failed")
	ErrUnsupported = errors.New("data: unsupported cipher/auth")
)

// Service is the data channel service.
type Service struct {
	// MuxerToData moves data packets from muxer to us.
	MuxerToData chan *domain.Packet

	// KeyReady receives the DataChannelKey when TLS completes.
	KeyReady chan *session.DataChannelKey

	// TUNToData moves raw IP packets from TUN to us (outbound).
	TUNToData <-chan []byte

	// DataToTUN moves decrypted IP packets from us to TUN (inbound).
	DataToTUN chan<- []byte

	// DataOrControlToMuxer is set during wiring.
	DataOrControlToMuxer *chan *domain.Packet
}

// StartWorkers starts the data channel workers.
func (svc *Service) StartWorkers(cfg *config.Config, wm *worker.Manager, sm *session.Manager) {
	ws := &dataWorkerState{
		logger:               cfg.Logger(),
		config:               cfg,
		muxerToData:          svc.MuxerToData,
		keyReady:             svc.KeyReady,
		tunToData:            svc.TUNToData,
		dataToTun:            svc.DataToTUN,
		dataOrControlToMuxer: *svc.DataOrControlToMuxer,
		session:              sm,
		workersManager:       wm,
	}
	wm.StartWorker(ws.decryptWorker)
	wm.StartWorker(ws.encryptWorker)
}

type dataWorkerState struct {
	logger               config.Logger
	config               *config.Config
	muxerToData          <-chan *domain.Packet
	keyReady             <-chan *session.DataChannelKey
	tunToData            <-chan []byte
	dataToTun            chan<- []byte
	dataOrControlToMuxer chan<- *domain.Packet
	session              *session.Manager
	workersManager       *worker.Manager

	encCipher dataCipher
	decCipher dataCipher
	isGCM     bool
}

// effectiveCompress returns the negotiated compression for the data channel.
//
// Priority:
//  1. If PUSH_REPLY has been fully received (indicated by tunnelInfo.IP being set),
//     use ONLY what the server negotiated. If the server's PUSH_REPLY contained no
//     "compress" or "comp-lzo" directive then Compress == "" and we return "" — no
//     framing byte, even when the client config says "compress". This is correct
//     OpenVPN behaviour: "compress" in the client config is a negotiation capability
//     flag, not an unconditional instruction to add 0xFA framing.
//  2. Before PUSH_REPLY arrives (handshake phase) fall back to the static config so
//     that legacy non-push flows still work.
func effectiveCompress(cfg *config.Config, sm *session.Manager) config.Compression {
	ti := sm.TunnelInfo()
	if ti.Compress != "" {
		return config.Compression(ti.Compress)
	}
	// tunnelInfo.IP is set by UpdateTunnelInfo which is called exclusively from
	// parsePushReply. By the time the data-channel workers execute (after the key
	// is delivered, which is after readPushReply returns) the IP is always set.
	// An empty Compress with a non-empty IP therefore means: server received our
	// capability announcement but chose NOT to enable compression framing.
	if ti.IP != "" {
		return ""
	}
	return cfg.OpenVPNOptions().Compress
}

// needsCompressByte reports whether this compression mode requires a 1-byte
// framing prefix (0xFA = no actual compression applied).
func needsCompressByte(c config.Compression) bool {
	return c == config.CompressionStub ||
		c == config.CompressionEmpty ||
		c == config.CompressionLZONo
}
// dataCipher abstracts GCM vs CBC encryption.
type dataCipher interface {
	encrypt(plaintext []byte, packetID uint32, ad []byte) ([]byte, error)
	decrypt(ciphertext []byte, ad []byte) ([]byte, error)
}

func (ws *dataWorkerState) decryptWorker() {
	workerName := "data: decryptWorker"
	defer func() {
		ws.workersManager.OnWorkerDone(workerName)
		ws.workersManager.StartShutdown()
	}()
	ws.logger.Debugf("%s: waiting for key", workerName)

	// Wait for key
	var key *session.DataChannelKey
	select {
	case key = <-ws.keyReady:
		ws.logger.Debugf("%s: got key, initializing ciphers", workerName)
	case <-ws.workersManager.ShouldShutdown():
		return
	}

	cipher := ws.config.OpenVPNOptions().Cipher
	auth := ws.config.OpenVPNOptions().Auth
	ws.isGCM = strings.Contains(cipher, "GCM")

	var err error
	ws.decCipher, err = newDataCipher(cipher, auth, key.DecryptKey, key.DecryptIV, key.DecryptHMACKey, key.DecryptImplicitIV)
	if err != nil {
		ws.logger.Errorf("%s: init cipher: %s", workerName, err)
		return
	}
	ws.encCipher, err = newDataCipher(cipher, auth, key.EncryptKey, key.EncryptIV, key.EncryptHMACKey, key.EncryptImplicitIV)
	if err != nil {
		ws.logger.Errorf("%s: init cipher: %s", workerName, err)
		return
	}
	if ws.isGCM {
		ws.logger.Debugf("%s: GCM keys: enc_key[0:8]=%x dec_key[0:8]=%x enc_iv=%x dec_iv=%x",
			workerName,
			key.EncryptKey[:8], key.DecryptKey[:8],
			key.EncryptImplicitIV, key.DecryptImplicitIV)
	}

	// Start processing
	for {
		select {
		case packet := <-ws.muxerToData:
			// Build AAD for P_DATA_V2: [opcode|keyID(1)][peer-id(3)][packet_id(4)]
			// For AEAD, the AAD includes the header AND the packet_id.
			var ad []byte
			if packet.Opcode == domain.P_DATA_V2 && ws.isGCM && len(packet.Payload) >= 4 {
				ad = make([]byte, 8)
				ad[0] = byte(packet.Opcode<<3) | byte(packet.KeyID&0x07)
				copy(ad[1:4], packet.PeerID[:])
				copy(ad[4:8], packet.Payload[:4]) // packet_id is part of AAD
				ws.logger.Debugf("%s: GCM decrypt: ad=%x payload[0:4]=%x payloadLen=%d",
					workerName, ad, packet.Payload[:4], len(packet.Payload))
			} else if packet.Opcode == domain.P_DATA_V2 {
				ad = make([]byte, 4)
				ad[0] = byte(packet.Opcode<<3) | byte(packet.KeyID&0x07)
				copy(ad[1:4], packet.PeerID[:])
			}
			plaintext, err := ws.decCipher.decrypt(packet.Payload, ad)
			if err != nil {
				ws.logger.Warnf("%s: decrypt: %s", workerName, err)
				continue
			}

			// For CBC: packet ID is inside the encrypted data (first 4 bytes).
			// For GCM: packet ID is on the wire BEFORE ciphertext, already stripped by decrypt().
			if !ws.isGCM {
				if len(plaintext) < 4 {
					ws.logger.Warnf("%s: decrypted too short", workerName)
					continue
				}
				plaintext = plaintext[4:]
			}

			// Check for OpenVPN ping (16-byte marker) AFTER decrypt
			if packet.IsPing() || isPingPayload(plaintext) {
				ws.logger.Debugf("%s: got ping", workerName)
				continue
			}

			// Strip compression byte if present
			if needsCompressByte(effectiveCompress(ws.config, ws.session)) {
				if len(plaintext) > 1 {
					plaintext = plaintext[1:]
				}
			}
			select {
			case ws.dataToTun <- plaintext:
			case <-ws.workersManager.ShouldShutdown():
				return
			}
		case <-ws.workersManager.ShouldShutdown():
			return
		}
	}
}

func (ws *dataWorkerState) encryptWorker() {
	workerName := "data: encryptWorker"
	defer func() {
		ws.workersManager.OnWorkerDone(workerName)
		ws.workersManager.StartShutdown()
	}()
	ws.logger.Debugf("%s: started", workerName)

	// Wait until decrypt worker has initialized ciphers
	for ws.encCipher == nil {
		select {
		case <-ws.workersManager.ShouldShutdown():
			return
		default:
			// small yield
			select {
			case <-ws.workersManager.ShouldShutdown():
				return
			case <-func() <-chan struct{} { ch := make(chan struct{}); close(ch); return ch }():
				// continue checking
			}
		}
	}

	pingTicker := time.NewTicker(10 * time.Second)
	defer pingTicker.Stop()

	for {
		select {
		case ipPacket := <-ws.tunToData:
			pid, err := ws.session.LocalDataPacketID()
			if err != nil {
				ws.logger.Errorf("%s: packet ID: %s", workerName, err)
				return
			}

			// Add compression stub if needed
			compress := effectiveCompress(ws.config, ws.session)
			var payload []byte
			if needsCompressByte(compress) {
				payload = make([]byte, 1+len(ipPacket))
				payload[0] = 0xFA // No compression marker
				copy(payload[1:], ipPacket)
				ws.logger.Debugf("%s: adding 0xFA compression byte (compress=%s) payload len=%d", workerName, compress, len(payload))
			} else {
				payload = ipPacket
				ws.logger.Debugf("%s: no compression byte (compress=%q) payload[0]=0x%02x len=%d", workerName, compress, ipPacket[0], len(payload))
			}

			// Build P_DATA_V2 if server sent peer-id, otherwise V1
			var ad []byte
			opcode := domain.P_DATA_V1
			peerID := ws.session.PeerID()
			if peerID != nil && ws.isGCM {
				// For AEAD, AAD = header(4) + packet_id(4)
				opcode = domain.P_DATA_V2
				keyID := ws.session.CurrentKeyID()
				ad = make([]byte, 8)
				ad[0] = byte(opcode<<3) | byte(keyID&0x07)
				copy(ad[1:4], peerID)
				binary.BigEndian.PutUint32(ad[4:8], uint32(pid))
			} else if peerID != nil {
				opcode = domain.P_DATA_V2
				keyID := ws.session.CurrentKeyID()
				ad = make([]byte, 4)
				ad[0] = byte(opcode<<3) | byte(keyID&0x07)
				copy(ad[1:4], peerID)
			}

			ciphertext, err := ws.encCipher.encrypt(payload, uint32(pid), ad)
			if err != nil {
				ws.logger.Warnf("%s: encrypt: %s", workerName, err)
				continue
			}
			ws.logger.Debugf("%s: encrypted %d bytes -> %d bytes (pid=%d)", workerName, len(ipPacket), len(ciphertext), pid)

			packet := &domain.Packet{
				Opcode:  opcode,
				KeyID:   ws.session.CurrentKeyID(),
				Payload: ciphertext,
			}
			if peerID != nil {
				copy(packet.PeerID[:], peerID)
			}

			select {
			case ws.dataOrControlToMuxer <- packet:
			case <-ws.workersManager.ShouldShutdown():
				return
			}

		case <-pingTicker.C:
			// Send keepalive ping to keep VPN alive
			pid, err := ws.session.LocalDataPacketID()
			if err != nil {
				continue
			}

			var ad []byte
			opcode := domain.P_DATA_V1
			peerID := ws.session.PeerID()
			if peerID != nil {
				opcode = domain.P_DATA_V2
				keyID := ws.session.CurrentKeyID()
				ad = make([]byte, 4)
				ad[0] = byte(opcode<<3) | byte(keyID&0x07)
				copy(ad[1:4], peerID)
			}

			ciphertext, err := ws.encCipher.encrypt(pingMarker, uint32(pid), ad)
			if err != nil {
				continue
			}
			packet := &domain.Packet{
				Opcode:  opcode,
				KeyID:   ws.session.CurrentKeyID(),
				Payload: ciphertext,
			}
			if peerID != nil {
				copy(packet.PeerID[:], peerID)
			}
			select {
			case ws.dataOrControlToMuxer <- packet:
				ws.logger.Debugf("%s: sent keepalive ping", workerName)
			case <-ws.workersManager.ShouldShutdown():
				return
			}

		case <-ws.workersManager.ShouldShutdown():
			return
		}
	}
}

// isPingPayload checks if the decrypted payload matches the OpenVPN ping marker.
var pingMarker = []byte{0x2A, 0x18, 0x7B, 0xF3, 0x64, 0x1E, 0xB4, 0xCB, 0x07, 0xED, 0x2D, 0x0A, 0x98, 0x1F, 0xC7, 0x48}

func isPingPayload(data []byte) bool {
	if len(data) != 16 {
		return false
	}
	for i := 0; i < 16; i++ {
		if data[i] != pingMarker[i] {
			return false
		}
	}
	return true
}

// --- cipher implementations ---

func newDataCipher(cipherName, authName string, key, iv, hmacKey, implicitIV []byte) (dataCipher, error) {
	if strings.Contains(cipherName, "GCM") {
		return newGCMCipher(key, implicitIV)
	}
	if strings.Contains(cipherName, "CBC") {
		hashFn := getHashFunc(authName)
		return newCBCCipher(key, hmacKey, hashFn)
	}
	return nil, fmt.Errorf("%w: %s", ErrUnsupported, cipherName)
}

// gcmCipher implements AES-GCM encryption per the OpenVPN protocol.
//
// Wire format: [packet_id(4)] [encrypted_payload + auth_tag(16)]
// GCM nonce:   packet_id_padded(12) XOR implicit_iv(12)  (12 bytes total)
type gcmCipher struct {
	aead       cipher.AEAD
	implicitIV []byte // 12 bytes from key derivation (HMAC key slot)
}

func newGCMCipher(key, implicitIV []byte) (*gcmCipher, error) {
	block, err := aes.NewCipher(key)
	if err != nil {
		return nil, err
	}
	aead, err := cipher.NewGCM(block)
	if err != nil {
		return nil, err
	}
	// Store 8-byte implicit IV (the packet_id provides the remaining 4 bytes)
	iv := make([]byte, 8)
	if len(implicitIV) >= 8 {
		copy(iv, implicitIV[:8])
	} else if len(implicitIV) > 0 {
		copy(iv, implicitIV)
	}
	return &gcmCipher{aead: aead, implicitIV: iv}, nil
}

// buildNonce constructs the GCM nonce by concatenating the 4-byte packet ID
// with the 8-byte implicit IV: nonce = PID(4) || implicit_IV(8).
// This matches OpenVPN's crypto.c AEAD encrypt/decrypt behavior.
func (c *gcmCipher) buildNonce(packetID uint32) []byte {
	nonce := make([]byte, c.aead.NonceSize()) // 12 bytes
	binary.BigEndian.PutUint32(nonce[:4], packetID)
	copy(nonce[4:], c.implicitIV)
	return nonce
}

// encrypt produces OpenVPN AEAD wire format (after header):
// [packet_id(4)] [GCM_tag(16)] [encrypted_payload(N)]
// Go's aead.Seal produces [ciphertext][tag], so we rearrange.
func (c *gcmCipher) encrypt(plaintext []byte, packetID uint32, ad []byte) ([]byte, error) {
	nonce := c.buildNonce(packetID)
	tagSize := c.aead.Overhead() // 16

	// Go Seal output: [ciphertext(N)][tag(16)]
	sealed := c.aead.Seal(nil, nonce, plaintext, ad)
	ciphertextLen := len(sealed) - tagSize
	ciphertextPart := sealed[:ciphertextLen]
	tagPart := sealed[ciphertextLen:]

	// Wire: [pid(4)][tag(16)][ciphertext(N)]
	pidBuf := make([]byte, 4)
	binary.BigEndian.PutUint32(pidBuf, packetID)

	result := make([]byte, 0, 4+len(sealed))
	result = append(result, pidBuf...)
	result = append(result, tagPart...)
	result = append(result, ciphertextPart...)
	return result, nil
}

// decrypt expects OpenVPN AEAD wire format (after header):
// [packet_id(4)] [GCM_tag(16)] [encrypted_payload(N)]
// Go's aead.Open expects [ciphertext][tag], so we rearrange.
func (c *gcmCipher) decrypt(ciphertext []byte, ad []byte) ([]byte, error) {
	tagSize := c.aead.Overhead() // 16
	if len(ciphertext) < 4+tagSize {
		return nil, ErrDecrypt
	}
	packetID := binary.BigEndian.Uint32(ciphertext[:4])
	tag := ciphertext[4 : 4+tagSize]         // 16 bytes
	encData := ciphertext[4+tagSize:]          // encrypted payload
	nonce := c.buildNonce(packetID)

	// Rearrange: Go wants [ciphertext][tag]
	combined := make([]byte, len(encData)+tagSize)
	copy(combined, encData)
	copy(combined[len(encData):], tag)

	return c.aead.Open(nil, nonce, combined, ad)
}

// cbcCipher implements AES-CBC encryption with HMAC.
type cbcCipher struct {
	block   cipher.Block
	hmacKey []byte
	hashFn  func() hash.Hash
}

func newCBCCipher(key, hmacKey []byte, hashFn func() hash.Hash) (*cbcCipher, error) {
	block, err := aes.NewCipher(key)
	if err != nil {
		return nil, err
	}
	return &cbcCipher{block: block, hmacKey: hmacKey, hashFn: hashFn}, nil
}

func (c *cbcCipher) encrypt(plaintext []byte, packetID uint32, ad []byte) ([]byte, error) {
	blockSize := c.block.BlockSize()

	// Prepend packet ID to plaintext (it's part of the encrypted data)
	pidBuf := make([]byte, 4)
	binary.BigEndian.PutUint32(pidBuf, packetID)
	plainWithPID := append(pidBuf, plaintext...)

	// PKCS7 padding
	padding := blockSize - len(plainWithPID)%blockSize
	padded := make([]byte, len(plainWithPID)+padding)
	copy(padded, plainWithPID)
	for i := len(plainWithPID); i < len(padded); i++ {
		padded[i] = byte(padding)
	}

	// Generate random IV
	iv := make([]byte, blockSize)
	if _, err := rand.Read(iv); err != nil {
		return nil, err
	}

	// Encrypt
	mode := cipher.NewCBCEncrypter(c.block, iv)
	encrypted := make([]byte, len(padded))
	mode.CryptBlocks(encrypted, padded)

	// Wire format: [HMAC] [IV] [encrypted]
	// HMAC is computed over: IV + ciphertext
	ivAndCiphertext := make([]byte, 0, blockSize+len(encrypted))
	ivAndCiphertext = append(ivAndCiphertext, iv...)
	ivAndCiphertext = append(ivAndCiphertext, encrypted...)

	mac := hmac.New(c.hashFn, c.hmacKey)
	mac.Write(ivAndCiphertext)
	sig := mac.Sum(nil)

	result := make([]byte, 0, len(sig)+len(ivAndCiphertext))
	result = append(result, sig...)
	result = append(result, ivAndCiphertext...)
	return result, nil
}

func (c *cbcCipher) decrypt(ciphertext []byte, ad []byte) ([]byte, error) {
	mac := hmac.New(c.hashFn, c.hmacKey)
	macSize := mac.Size()
	blockSize := c.block.BlockSize()

	// Wire format: [HMAC(macSize)] [IV(blockSize)] [encrypted]
	if len(ciphertext) < macSize+blockSize {
		return nil, ErrDecrypt
	}

	sig := ciphertext[:macSize]
	ivAndCiphertext := ciphertext[macSize:]

	// Verify HMAC over IV + ciphertext
	mac.Write(ivAndCiphertext)
	expectedSig := mac.Sum(nil)
	if !hmac.Equal(sig, expectedSig) {
		return nil, ErrDecrypt
	}

	// Parse: [IV(blockSize)] [encrypted]
	iv := ivAndCiphertext[:blockSize]
	encrypted := ivAndCiphertext[blockSize:]

	if len(encrypted) == 0 || len(encrypted)%blockSize != 0 {
		return nil, ErrDecrypt
	}

	// Decrypt
	mode := cipher.NewCBCDecrypter(c.block, iv)
	decrypted := make([]byte, len(encrypted))
	mode.CryptBlocks(decrypted, encrypted)

	// Remove PKCS7 padding
	if len(decrypted) == 0 {
		return nil, ErrDecrypt
	}
	padByte := int(decrypted[len(decrypted)-1])
	if padByte > blockSize || padByte == 0 {
		return nil, ErrDecrypt
	}
	return decrypted[:len(decrypted)-padByte], nil
}

func getHashFunc(name string) func() hash.Hash {
	switch name {
	case "SHA256":
		return sha256.New
	case "SHA512":
		return sha512.New
	default:
		return sha1.New
	}
}
