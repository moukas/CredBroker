package main

import (
	"crypto/ed25519"
	"crypto/rand"
	"encoding/pem"
	"errors"
	"net"
	"strings"
	"testing"
	"time"

	"golang.org/x/crypto/ssh"
)

func TestPinnedCommand(t *testing.T) {
	_, host, _ := ed25519.GenerateKey(rand.Reader)
	_, client, _ := ed25519.GenerateKey(rand.Reader)
	hostSigner, _ := ssh.NewSignerFromKey(host)
	clientSigner, _ := ssh.NewSignerFromKey(client)
	block, _ := ssh.MarshalPrivateKey(client, "test")
	cfg := &ssh.ServerConfig{PublicKeyCallback: func(c ssh.ConnMetadata, k ssh.PublicKey) (*ssh.Permissions, error) {
		if c.User() != "demo" || ssh.FingerprintSHA256(k) != ssh.FingerprintSHA256(clientSigner.PublicKey()) {
			return nil, errors.New("unexpected client")
		}
		return nil, nil
	}}
	cfg.AddHostKey(hostSigner)
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer l.Close()
	go func() {
		for {
			conn, err := l.Accept()
			if err != nil {
				return
			}
			go func() {
				defer conn.Close()
				conn.SetDeadline(time.Now().Add(5 * time.Second))
				_, channels, reqs, err := ssh.NewServerConn(conn, cfg)
				if err != nil {
					return
				}
				go ssh.DiscardRequests(reqs)
				ch, requests, err := (<-channels).Accept()
				if err != nil {
					return
				}
				defer ch.Close()
				req := <-requests
				var command struct{ Value string }
				if req.Type != "exec" || ssh.Unmarshal(req.Payload, &command) != nil || command.Value != "hostname" {
					return
				}
				req.Reply(true, nil)
				ch.Write([]byte(strings.Repeat("x", 20000)))
				ch.SendRequest("exit-status", false, ssh.Marshal(struct{ Code uint32 }{0}))
				ch.Close()
				for range requests {
				}
			}()
		}
	}()
	r := request{Address: l.Addr().String(), User: "demo", PrivateKey: string(pem.EncodeToMemory(block)), Command: "hostname"}
	if _, err := execute(r); err == nil {
		t.Fatal("untrusted host accepted")
	}
	r.Fingerprint = ssh.FingerprintSHA256(hostSigner.PublicKey())
	result, err := execute(r)
	if err != nil || result.ExitCode != 0 || len(result.Stdout) != 16384 {
		t.Fatalf("SSH failed: %v, %d", err, len(result.Stdout))
	}
}
