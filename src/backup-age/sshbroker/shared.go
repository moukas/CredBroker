package main

import (
	"bytes"
	"crypto/rand"
	"encoding/binary"
	"encoding/json"
	"errors"
	"io"
	"os"
	"time"

	"golang.org/x/crypto/ssh"
	"golang.org/x/crypto/ssh/agent"
)

// Only the broker assigns connection IDs. Never pass a client's packet to
// a general-purpose keyring: only list, session-bind and userauth are allowed.
type binding struct {
	host, session []byte
	used          bool
}
type sharedAgent struct {
	signer            ssh.Signer
	user, fingerprint string
	bound             map[uint32]*binding
}

func newShared(r request) (*sharedAgent, error) {
	var key ssh.Signer
	var err error
	if r.Passphrase == "" {
		key, err = ssh.ParsePrivateKey([]byte(r.PrivateKey))
	} else {
		key, err = ssh.ParsePrivateKeyWithPassphrase([]byte(r.PrivateKey), []byte(r.Passphrase))
	}
	if err != nil {
		return nil, err
	}
	return &sharedAgent{key, r.User, r.Fingerprint, make(map[uint32]*binding)}, nil
}

func (a *sharedAgent) answer(id uint32, packet []byte) []byte {
	fail := []byte{5}
	if len(packet) == 0 {
		delete(a.bound, id)
		return fail
	}
	key := a.signer.PublicKey()
	switch packet[0] {
	case 11:
		if len(packet) != 1 {
			return fail
		}
		return append([]byte{12}, ssh.Marshal(struct {
			Count   uint32
			Key     []byte
			Comment string
		}{1, key.Marshal(), "CredBroker"})...)
	case 27:
		var m struct {
			Name                     string
			Host, Session, Signature []byte
			Forward                  bool
		}
		if a.bound[id] != nil || ssh.Unmarshal(packet[1:], &m) != nil || m.Name != "session-bind@openssh.com" || m.Forward || len(m.Session) < 16 || len(m.Session) > 128 {
			return fail
		}
		host, err := ssh.ParsePublicKey(m.Host)
		var sig ssh.Signature
		if err != nil || ssh.FingerprintSHA256(host) != a.fingerprint || ssh.Unmarshal(m.Signature, &sig) != nil || host.Verify(m.Session, &sig) != nil {
			return fail
		}
		a.bound[id] = &binding{m.Host, m.Session, false}
		return []byte{6}
	case 13:
		b := a.bound[id]
		if b == nil || b.used {
			return fail
		}
		var m struct {
			Key, Data []byte
			Flags     uint32
		}
		if ssh.Unmarshal(packet[1:], &m) != nil || !bytes.Equal(m.Key, key.Marshal()) {
			return fail
		}
		var auth struct {
			Session               []byte
			Type                  byte
			User, Service, Method string
			Signed                bool
			Algorithm             string
			Key                   []byte
			Extra                 []byte `ssh:"rest"`
		}
		if ssh.Unmarshal(m.Data, &auth) != nil || !bytes.Equal(auth.Session, b.session) || auth.Type != 50 || auth.User != a.user || auth.Service != "ssh-connection" || !auth.Signed || !bytes.Equal(auth.Key, m.Key) {
			return fail
		}
		switch auth.Method {
		case "publickey":
			if len(auth.Extra) != 0 {
				return fail
			}
		case "publickey-hostbound-v00@openssh.com":
			var extra struct{ Host []byte }
			if ssh.Unmarshal(auth.Extra, &extra) != nil || !bytes.Equal(extra.Host, b.host) {
				return fail
			}
		default:
			return fail
		}
		algorithm := key.Type()
		if algorithm == ssh.KeyAlgoRSA {
			switch agent.SignatureFlags(m.Flags) {
			case agent.SignatureFlagRsaSha256:
				algorithm = ssh.KeyAlgoRSASHA256
			case agent.SignatureFlagRsaSha512:
				algorithm = ssh.KeyAlgoRSASHA512
			default:
				return fail
			}
		} else if m.Flags != 0 || algorithm == ssh.KeyAlgoDSA {
			return fail
		}
		if auth.Algorithm != algorithm {
			return fail
		}
		b.used = true
		var sig *ssh.Signature
		var err error
		if signer, ok := a.signer.(ssh.AlgorithmSigner); ok {
			sig, err = signer.SignWithAlgorithm(rand.Reader, m.Data, algorithm)
		} else {
			sig, err = a.signer.Sign(rand.Reader, m.Data)
		}
		if err != nil || sig.Format != algorithm {
			return fail
		}
		return append([]byte{14}, ssh.Marshal(struct{ Signature []byte }{ssh.Marshal(sig)})...)
	}
	return fail
}

// Inherited pipes only. The supervisor serializes complete frames across clients.
func shared() error {
	time.AfterFunc(310*time.Second, func() { os.Exit(1) })
	read := func(max uint32) ([]byte, error) {
		var n uint32
		if err := binary.Read(os.Stdin, binary.BigEndian, &n); err != nil || n > max {
			return nil, errors.New("invalid frame")
		}
		data := make([]byte, n)
		_, err := io.ReadFull(os.Stdin, data)
		return data, err
	}
	data, err := read(196608)
	var r request
	if err != nil || json.Unmarshal(data, &r) != nil {
		return errors.New("invalid header")
	}
	a, err := newShared(r)
	if err != nil {
		return err
	}
	if _, err = os.Stdout.Write([]byte{6}); err != nil {
		return err
	}
	for {
		var id uint32
		if err = binary.Read(os.Stdin, binary.BigEndian, &id); err != nil {
			return err
		}
		packet, err := read(65536)
		if err != nil {
			return err
		}
		reply := a.answer(id, packet)
		if err = binary.Write(os.Stdout, binary.BigEndian, uint32(len(reply))); err != nil {
			return err
		}
		if _, err = os.Stdout.Write(reply); err != nil {
			return err
		}
	}
}
