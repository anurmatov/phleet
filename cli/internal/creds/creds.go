package creds

import (
	"encoding/base64"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"
)

const (
	ClaudeFile = ".claude-credentials.json"
	CodexFile  = ".codex-credentials.json"
	GeminiFile = ".gemini-credentials.json"
)

// Provider is a supported subscription AI provider.
type Provider string

const (
	Claude Provider = "claude"
	Codex  Provider = "codex"
	Gemini Provider = "gemini"
)

// AllProviders in display order.
var AllProviders = []Provider{Claude, Codex, Gemini}

// Status reports non-sensitive credential metadata for one provider.
type Status struct {
	Provider  Provider
	Connected bool
	Expired   bool
	ExpiresAt *time.Time
}

// FileName returns the host credential filename inside the state directory.
func FileName(p Provider) string {
	switch p {
	case Claude:
		return ClaudeFile
	case Codex:
		return CodexFile
	case Gemini:
		return GeminiFile
	default:
		return ""
	}
}

// ParseProvider validates a provider argument.
func ParseProvider(raw string) (Provider, error) {
	switch strings.ToLower(strings.TrimSpace(raw)) {
	case "claude":
		return Claude, nil
	case "codex":
		return Codex, nil
	case "gemini":
		return Gemini, nil
	default:
		return "", fmt.Errorf("unknown provider %q (choose claude, codex, or gemini)", raw)
	}
}

// InspectAll inspects all three provider credential files in stateDir.
func InspectAll(stateDir string, now time.Time) []Status {
	out := make([]Status, 0, len(AllProviders))
	for _, p := range AllProviders {
		out = append(out, Inspect(stateDir, p, now))
	}
	return out
}

// Inspect reads one provider credential file and returns metadata only (never secrets).
func Inspect(stateDir string, p Provider, now time.Time) Status {
	path := filepath.Join(stateDir, FileName(p))
	raw, err := os.ReadFile(path)
	if err != nil || len(strings.TrimSpace(string(raw))) == 0 {
		return Status{Provider: p}
	}
	return InspectBytes(p, raw, now)
}

// InspectBytes parses raw credential JSON bytes for provider p without exposing secrets.
func InspectBytes(p Provider, raw []byte, now time.Time) Status {
	var root map[string]any
	if err := json.Unmarshal(raw, &root); err != nil || root == nil {
		return Status{Provider: p}
	}
	switch p {
	case Claude:
		return inspectClaude(root, now)
	case Codex:
		return inspectCodex(root, now)
	case Gemini:
		return inspectGemini(root, now)
	default:
		return Status{Provider: p}
	}
}

func inspectClaude(root map[string]any, now time.Time) Status {
	oauth, ok := root["claudeAiOauth"].(map[string]any)
	if !ok {
		return Status{Provider: Claude}
	}
	hasRefresh := nonEmptyString(oauth["refreshToken"])
	hasAccess := nonEmptyString(oauth["accessToken"])
	if !hasRefresh && !hasAccess {
		return Status{Provider: Claude}
	}
	var exp *time.Time
	switch v := oauth["expiresAt"].(type) {
	case float64:
		if v > 0 {
			t := time.UnixMilli(int64(v)).UTC()
			exp = &t
		}
	case string:
		if t, err := time.Parse(time.RFC3339, v); err == nil {
			u := t.UTC()
			exp = &u
		}
	}
	expired := !hasRefresh && exp != nil && !exp.After(now)
	return Status{Provider: Claude, Connected: true, Expired: expired, ExpiresAt: exp}
}

func inspectCodex(root map[string]any, now time.Time) Status {
	tokens, ok := root["tokens"].(map[string]any)
	if !ok {
		return Status{Provider: Codex}
	}
	hasRefresh := nonEmptyString(tokens["refresh_token"])
	hasAccess := nonEmptyString(tokens["access_token"])
	if !hasRefresh && !hasAccess {
		return Status{Provider: Codex}
	}
	exp := decodeJWTExpiry(asString(tokens["access_token"]))
	if exp == nil {
		exp = decodeJWTExpiry(asString(tokens["id_token"]))
	}
	expired := !hasRefresh && exp != nil && !exp.After(now)
	return Status{Provider: Codex, Connected: true, Expired: expired, ExpiresAt: exp}
}

func inspectGemini(root map[string]any, now time.Time) Status {
	tok, ok := root["token"].(map[string]any)
	if !ok {
		return Status{Provider: Gemini}
	}
	hasRefresh := nonEmptyString(tok["refresh_token"])
	hasAccess := nonEmptyString(tok["access_token"])
	if !hasRefresh && !hasAccess {
		return Status{Provider: Gemini}
	}
	var exp *time.Time
	if s := asString(tok["expiry"]); s != "" {
		if t, err := time.Parse(time.RFC3339Nano, s); err == nil {
			u := t.UTC()
			exp = &u
		}
	}
	expired := !hasRefresh && exp != nil && !exp.After(now)
	return Status{Provider: Gemini, Connected: true, Expired: expired, ExpiresAt: exp}
}

func nonEmptyString(v any) bool {
	return strings.TrimSpace(asString(v)) != ""
}

func asString(v any) string {
	s, _ := v.(string)
	return s
}

func decodeJWTExpiry(jwt string) *time.Time {
	parts := strings.Split(strings.TrimSpace(jwt), ".")
	if len(parts) < 2 {
		return nil
	}
	payload, err := base64.RawURLEncoding.DecodeString(parts[1])
	if err != nil {
		return nil
	}
	var claims map[string]any
	if err := json.Unmarshal(payload, &claims); err != nil {
		return nil
	}
	if expNum, ok := claims["exp"].(float64); ok && expNum > 0 {
		t := time.Unix(int64(expNum), 0).UTC()
		return &t
	}
	return nil
}

// WriteCredentialFile writes credential bytes with 0600 permissions, overwriting
// in place when the file already exists so single-file Docker bind mounts keep their inode.
func WriteCredentialFile(path string, data []byte) error {
	if _, err := os.Stat(path); err == nil {
		if err := os.Chmod(path, 0o600); err != nil {
			return err
		}
		fp, err := os.OpenFile(path, os.O_WRONLY|os.O_TRUNC, 0o600)
		if err != nil {
			return err
		}
		if _, err := fp.Write(data); err != nil {
			_ = fp.Close()
			return err
		}
		if err := fp.Sync(); err != nil {
			_ = fp.Close()
			return err
		}
		return fp.Close()
	}
	return os.WriteFile(path, data, 0o600)
}

// EnsurePlaceholders creates empty 0600 credential files if absent so Docker
// bind mounts on fleet-temporal-bridge never auto-create directories.
func EnsurePlaceholders(stateDir string) error {
	for _, p := range AllProviders {
		path := filepath.Join(stateDir, FileName(p))
		if _, err := os.Stat(path); err == nil {
			continue
		}
		if err := os.WriteFile(path, []byte{}, 0o600); err != nil {
			return err
		}
	}
	return nil
}
