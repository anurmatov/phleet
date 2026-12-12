package envfile

import (
	"bufio"
	"crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
	"regexp"
	"strings"
)

var validKeyRe = regexp.MustCompile(`^[A-Z][A-Z0-9_]*$`)

// WeakDefaults are placeholder values from .env.example that count as unconfigured.
var WeakDefaults = map[string]bool{
	"":                                true,
	"changeme":                        true,
	"your-secret-token-here":          true,
	"your-config-token-here":          true,
	"0":                               true,
	"false":                           true,
	"minioadmin":                      true,
	"fleetroot":                       true,
	"fleetpass":                       true,
	"123456":                          true,
	"base64-encoded-private-key-here": true,
	"change_me":                       true,
}

// File represents an in-memory .env file that preserves comments, blank lines,
// and existing key ordering on round-trip saves.
type File struct {
	lines []string
	vals  map[string]string
}

// Load reads a .env file from disk. A missing file returns an empty File and nil error.
func Load(path string) (*File, error) {
	f := &File{vals: make(map[string]string)}
	raw, err := os.ReadFile(path)
	if err != nil {
		if errors.Is(err, os.ErrNotExist) {
			return f, nil
		}
		return nil, err
	}
	sc := bufio.NewScanner(strings.NewReader(string(raw)))
	// Support large values like base64 PEMs.
	sc.Buffer(make([]byte, 0, 64*1024), 1024*1024)
	for sc.Scan() {
		line := strings.TrimRight(sc.Text(), "\r")
		f.lines = append(f.lines, line)
		if key, val, ok := parseAssignment(line); ok {
			f.vals[key] = val
		}
	}
	if err := sc.Err(); err != nil {
		return nil, err
	}
	return f, nil
}

func parseAssignment(line string) (string, string, bool) {
	trimmed := strings.TrimSpace(line)
	if trimmed == "" || strings.HasPrefix(trimmed, "#") {
		return "", "", false
	}
	if strings.HasPrefix(trimmed, "export ") {
		trimmed = strings.TrimSpace(strings.TrimPrefix(trimmed, "export "))
	}
	eq := strings.IndexByte(trimmed, '=')
	if eq <= 0 {
		return "", "", false
	}
	key := strings.TrimSpace(trimmed[:eq])
	if !validKeyRe.MatchString(key) {
		return "", "", false
	}
	return key, trimmed[eq+1:], true
}

// Get returns the raw value of key (empty string if missing).
func (f *File) Get(key string) string {
	return f.vals[key]
}

// Has reports whether key is explicitly assigned in the file (even if empty).
func (f *File) Has(key string) bool {
	_, ok := f.vals[key]
	return ok
}

// Unquoted returns Get(key) with surrounding whitespace and one matching pair
// of single or double quotes stripped, matching Docker Compose's .env parsing.
func (f *File) Unquoted(key string) string {
	return Unquote(f.vals[key])
}

// Unquote strips surrounding blanks and one matching pair of quotes.
func Unquote(raw string) string {
	v := strings.TrimSpace(strings.TrimRight(raw, "\r"))
	if len(v) >= 2 && ((v[0] == '"' && v[len(v)-1] == '"') || (v[0] == '\'' && v[len(v)-1] == '\'')) {
		v = strings.TrimSpace(v[1 : len(v)-1])
	}
	return v
}

// IsConfigured reports whether key has a non-placeholder value.
func (f *File) IsConfigured(key string) bool {
	v := strings.ToLower(strings.TrimSpace(f.Unquoted(key)))
	return !WeakDefaults[v]
}

// Set sets key=value in place (or appends it if not present). Rejects invalid keys or newlines.
func (f *File) Set(key, value string) error {
	if !validKeyRe.MatchString(key) {
		return fmt.Errorf("invalid env key %q", key)
	}
	if strings.ContainsAny(value, "\r\n") {
		return fmt.Errorf("env value for %q must not contain newlines", key)
	}
	prefix := key + "="
	replaced := false
	out := make([]string, 0, len(f.lines)+1)
	for _, line := range f.lines {
		if k, _, ok := parseAssignment(line); ok && k == key {
			if !replaced {
				out = append(out, prefix+value)
				replaced = true
			}
			continue
		}
		out = append(out, line)
	}
	if !replaced {
		out = append(out, prefix+value)
	}
	f.lines = out
	f.vals[key] = value
	return nil
}

// SetIfMissing sets key=value only when key is absent or empty.
func (f *File) SetIfMissing(key, value string) (bool, error) {
	if f.Has(key) && strings.TrimSpace(f.Unquoted(key)) != "" {
		return false, nil
	}
	return true, f.Set(key, value)
}

// SetIfAbsent sets key=value only when key is not present at all (preserves explicit empty values).
func (f *File) SetIfAbsent(key, value string) (bool, error) {
	if f.Has(key) {
		return false, nil
	}
	return true, f.Set(key, value)
}

// SetIfWeak sets key=value when key is missing or holds a known placeholder value.
func (f *File) SetIfWeak(key, value string) (bool, error) {
	if f.IsConfigured(key) {
		return false, nil
	}
	return true, f.Set(key, value)
}

// Remove deletes all assignments for key from the file.
func (f *File) Remove(key string) bool {
	removed := false
	out := make([]string, 0, len(f.lines))
	for _, line := range f.lines {
		if k, _, ok := parseAssignment(line); ok && k == key {
			removed = true
			continue
		}
		out = append(out, line)
	}
	f.lines = out
	delete(f.vals, key)
	return removed
}

// Save writes the file to path with 0600 permissions. If path already exists,
// writes in place so any running container bind-mounting the file keeps its inode.
func (f *File) Save(path string) error {
	content := strings.Join(f.lines, "\n")
	if len(f.lines) > 0 {
		content += "\n"
	}
	_, statErr := os.Stat(path)
	if statErr == nil {
		// Truncate & overwrite in place to preserve existing inode for bind mounts.
		if err := os.Chmod(path, 0o600); err != nil {
			return err
		}
		fp, err := os.OpenFile(path, os.O_WRONLY|os.O_TRUNC, 0o600)
		if err != nil {
			return err
		}
		if _, err := fp.WriteString(content); err != nil {
			_ = fp.Close()
			return err
		}
		if err := fp.Sync(); err != nil {
			_ = fp.Close()
			return err
		}
		return fp.Close()
	}
	return os.WriteFile(path, []byte(content), 0o600)
}

// ParseBoolStrict mirrors SecretProxySettings / fleet_secrets_enabled:
// empty or false -> false; true -> true (case-insensitive, optional single/double quotes);
// anything else returns an error (fail closed).
func ParseBoolStrict(raw string) (bool, error) {
	v := strings.ToLower(Unquote(raw))
	switch v {
	case "", "false":
		return false, nil
	case "true":
		return true, nil
	default:
		return false, fmt.Errorf("invalid boolean value %q; expected true or false", strings.TrimSpace(raw))
	}
}

// RandomHex generates n random bytes encoded as lowercase hex.
func RandomHex(n int) (string, error) {
	buf := make([]byte, n)
	if _, err := rand.Read(buf); err != nil {
		return "", err
	}
	return hex.EncodeToString(buf), nil
}

// RandomBase64URL generates n random bytes encoded as unpadded URL-safe base64.
func RandomBase64URL(n int) (string, error) {
	buf := make([]byte, n)
	if _, err := rand.Read(buf); err != nil {
		return "", err
	}
	return base64.RawURLEncoding.EncodeToString(buf), nil
}
