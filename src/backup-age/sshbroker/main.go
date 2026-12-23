// cb-ssh serves exactly one registered operation. The agent transport is
// private to this process. No agent forwarding, shared socket or key files.
package main

import (
	"bytes"
	"crypto/subtle"
	"encoding/json"
	"errors"
	"io"
	"net"
	"os"
	"time"

	"golang.org/x/crypto/ssh"
	"golang.org/x/crypto/ssh/agent"
)

type request struct {
	Address, User, Fingerprint, Command, PrivateKey, Passphrase string
}
type result struct {
	ExitCode       int
	Stdout, Stderr string
}

type capture struct{ buf bytes.Buffer }

func (b *capture) Write(p []byte) (int, error) {
	n := min(len(p), 16384-b.buf.Len())
	b.buf.Write(p[:n])
	return len(p), nil
}

func execute(r request) (result, error) {
	var key any
	var err error
	if r.Passphrase == "" {
		key, err = ssh.ParseRawPrivateKey([]byte(r.PrivateKey))
	} else {
		key, err = ssh.ParseRawPrivateKeyWithPassphrase([]byte(r.PrivateKey), []byte(r.Passphrase))
	}
	if err != nil {
		return result{}, err
	}
	ring := agent.NewKeyring()
	defer ring.RemoveAll()
	if err = ring.Add(agent.AddedKey{PrivateKey: key, LifetimeSecs: 60}); err != nil {
		return result{}, err
	}
	server, client := net.Pipe()
	defer server.Close()
	defer client.Close()
	go agent.ServeAgent(ring, server)
	signer := agent.NewClient(client)
	cfg := &ssh.ClientConfig{
		User: r.User,
		Auth: []ssh.AuthMethod{ssh.PublicKeysCallback(signer.Signers)},
		HostKeyCallback: func(_ string, _ net.Addr, pub ssh.PublicKey) error {
			if subtle.ConstantTimeCompare([]byte(ssh.FingerprintSHA256(pub)), []byte(r.Fingerprint)) != 1 {
				return errors.New("host key mismatch")
			}
			return nil
		},
		Timeout: 10 * time.Second,
	}
	c, err := ssh.Dial("tcp", r.Address, cfg)
	if err != nil {
		return result{}, err
	}
	defer c.Close()
	ring.RemoveAll()
	session, err := c.NewSession()
	if err != nil {
		return result{}, err
	}
	defer session.Close()
	var out, stderr capture
	session.Stdout, session.Stderr = &out, &stderr
	code := 0
	if err = session.Run(r.Command); err != nil {
		var exit *ssh.ExitError
		if !errors.As(err, &exit) {
			return result{}, err
		}
		code = exit.ExitStatus()
	}
	return result{code, out.buf.String(), stderr.buf.String()}, nil
}

func main() {
	if len(os.Args) == 2 && os.Args[1] == "--agent" {
		if shared() != nil {
			os.Exit(1)
		}
		return
	}
	var r request
	if json.NewDecoder(io.LimitReader(os.Stdin, 196608)).Decode(&r) != nil {
		os.Exit(1)
	}
	// The supervisor keeps stdin open. Stop on broker exit even during a blocked handshake.
	go func() { io.Copy(io.Discard, os.Stdin); os.Exit(1) }()
	time.AfterFunc(65*time.Second, func() { os.Exit(1) })
	answer, err := execute(r)
	if err != nil || json.NewEncoder(os.Stdout).Encode(answer) != nil {
		os.Exit(1)
	}
}
