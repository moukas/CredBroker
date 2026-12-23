// cb-age has no file or network interface. Keys and data arrive on inherited
// pipes only. Never include request data or library errors in diagnostics.
package main

import (
	"bufio"
	"bytes"
	"encoding/json"
	"errors"
	"filippo.io/age"
	"io"
	"os"
	"strings"
)

type header struct {
	Action     string
	Password   string
	Key        []byte
	Recipients []string
}

func decrypt(data []byte, identity age.Identity) ([]byte, error) {
	r, err := age.Decrypt(bytes.NewReader(data), identity)
	if err != nil {
		return nil, err
	}
	return io.ReadAll(r)
}

func run() error {
	bad := errors.New("invalid request")
	in := bufio.NewReaderSize(os.Stdin, 65536)
	line, err := in.ReadSlice('\n')
	var h header
	if err != nil || json.Unmarshal(line, &h) != nil {
		return bad
	}
	password := func() (*age.ScryptIdentity, error) {
		id, err := age.NewScryptIdentity(h.Password)
		if err == nil {
			id.SetMaxWorkFactor(18)
		}
		return id, err
	}
	if h.Action == "generate" {
		if len(h.Password) < 16 {
			return bad
		}
		key, err := age.GenerateX25519Identity()
		if err != nil {
			return err
		}
		recipient, err := age.NewScryptRecipient(h.Password)
		if err != nil {
			return err
		}
		w, err := age.Encrypt(os.Stdout, recipient)
		if err != nil {
			return err
		}
		if _, err = io.WriteString(w, key.String()+"\n"); err != nil {
			return err
		}
		return w.Close()
	}
	if h.Action == "encrypt" {
		var recipients []age.Recipient
		if len(h.Recipients) == 0 {
			if len(h.Password) < 16 {
				return bad
			}
			r, err := age.NewScryptRecipient(h.Password)
			if err != nil {
				return err
			}
			recipients = append(recipients, r)
		} else {
			if h.Password != "" {
				return bad
			}
			for _, s := range h.Recipients {
				r, err := age.ParseX25519Recipient(s)
				if err != nil || r.String() != s {
					return bad
				}
				recipients = append(recipients, r)
			}
		}
		w, err := age.Encrypt(os.Stdout, recipients...)
		if err != nil {
			return err
		}
		if _, err = io.Copy(w, in); err != nil {
			return err
		}
		return w.Close()
	}
	var id age.Identity
	if len(h.Key) > 0 {
		key := h.Key
		if h.Password != "" {
			p, err := password()
			if err != nil {
				return err
			}
			key, err = decrypt(key, p)
			if err != nil {
				return err
			}
		}
		ids, err := age.ParseIdentities(bytes.NewReader(key))
		if err != nil || len(ids) != 1 {
			return bad
		}
		k, ok := ids[0].(*age.X25519Identity)
		if !ok {
			return bad
		}
		if h.Action == "verify" {
			// Prove the recovery file can actually decrypt an age message.
			r := k.Recipient()
			var buf bytes.Buffer
			w, err := age.Encrypt(&buf, r)
			if err != nil {
				return err
			}
			if _, err = io.WriteString(w, "CredBroker recovery check"); err != nil {
				return err
			}
			if err = w.Close(); err != nil {
				return err
			}
			check, err := decrypt(buf.Bytes(), k)
			if err != nil || string(check) != "CredBroker recovery check" {
				return bad
			}
			_, err = io.Copy(os.Stdout, strings.NewReader(r.String()))
			return err
		}
		id = k
	} else {
		p, err := password()
		if err != nil {
			return err
		}
		id = p
	}
	if h.Action != "decrypt" {
		return bad
	}
	r, err := age.Decrypt(in, id)
	if err != nil {
		return err
	}
	_, err = io.Copy(os.Stdout, r)
	return err
}
func main() {
	if run() != nil {
		os.Exit(1)
	}
}
