package main

import (
	"crypto/ed25519"
	"crypto/rand"
	"testing"

	"golang.org/x/crypto/ssh"
)

func TestBoundAgent(t *testing.T) {
	makeKey := func() ssh.Signer {
		_, private, err := ed25519.GenerateKey(rand.Reader)
		if err != nil {
			t.Fatal(err)
		}
		key, err := ssh.NewSignerFromKey(private)
		if err != nil {
			t.Fatal(err)
		}
		return key
	}
	host, key := makeKey(), makeKey()
	a := sharedAgent{key, "demo", ssh.FingerprintSHA256(host.PublicKey()), make(map[uint32]*binding)}
	sid := make([]byte, 32)
	rand.Read(sid)
	bind := func(h ssh.Signer, forward bool, invalid bool) []byte {
		proof, _ := h.Sign(rand.Reader, sid)
		if invalid {
			proof.Blob[0] ^= 1
		}
		return append([]byte{27}, ssh.Marshal(struct {
			Name                 string
			Host, Session, Proof []byte
			Forward              bool
		}{
			"session-bind@openssh.com", h.PublicKey().Marshal(), sid, ssh.Marshal(proof), forward})...)
	}
	sign := func(user string, session []byte, method string) []byte {
		pub := key.PublicKey()
		payload := ssh.Marshal(struct {
			Session               []byte
			Type                  byte
			User, Service, Method string
			Signed                bool
			Algorithm             string
			Key                   []byte
		}{
			session, 50, user, "ssh-connection", method, true, pub.Type(), pub.Marshal()})
		return append([]byte{13}, ssh.Marshal(struct {
			Key, Data []byte
			Flags     uint32
		}{pub.Marshal(), payload, 0})...)
	}
	good := sign("demo", sid, "publickey")
	check := func(id uint32, packet []byte, expected byte) {
		t.Helper()
		if got := a.answer(id, packet)[0]; got != expected {
			t.Fatalf("expected %d, received %d", expected, got)
		}
	}
	check(1, good, 5)
	check(1, bind(host, true, false), 5)
	check(1, bind(host, false, true), 5)
	check(1, bind(makeKey(), false, false), 5)
	check(1, bind(host, false, false), 6)
	check(1, bind(host, false, false), 5)
	check(2, good, 5)
	check(1, sign("other", sid, "publickey"), 5)
	check(1, sign("demo", sid[1:], "publickey"), 5)
	check(1, sign("demo", sid, "bogus"), 5)
	check(1, good, 14)
	check(1, good, 5)
	check(1, nil, 5)
	check(1, good, 5)
}
