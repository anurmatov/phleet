package creds

import (
	"encoding/base64"
	"fmt"
	"os"
	"path/filepath"
	"runtime"
	"testing"
	"time"
)

func fakeJWT(exp int64) string {
	hdr := base64.RawURLEncoding.EncodeToString([]byte(`{"alg":"RS256"}`))
	pay := base64.RawURLEncoding.EncodeToString([]byte(fmt.Sprintf(`{"exp":%d}`, exp)))
	return hdr + "." + pay + ".sig"
}

func TestInspectAllProviders(t *testing.T) {
	dir := t.TempDir()
	now := time.Date(2026, 6, 1, 12, 0, 0, 0, time.UTC)

	claudeJSON := fmt.Sprintf(`{"claudeAiOauth":{"accessToken":"a","refreshToken":"r","expiresAt":%d}}`, now.Add(2*time.Hour).UnixMilli())
	codexJSON := fmt.Sprintf(`{"tokens":{"access_token":%q,"refresh_token":"r"}}`, fakeJWT(now.Add(24*time.Hour).Unix()))
	geminiJSON := fmt.Sprintf(`{"token":{"access_token":"a","refresh_token":"r","expiry":%q}}`, now.Add(30*time.Minute).Format(time.RFC3339))

	if err := WriteCredentialFile(filepath.Join(dir, ClaudeFile), []byte(claudeJSON)); err != nil {
		t.Fatal(err)
	}
	if err := WriteCredentialFile(filepath.Join(dir, CodexFile), []byte(codexJSON)); err != nil {
		t.Fatal(err)
	}
	if err := WriteCredentialFile(filepath.Join(dir, GeminiFile), []byte(geminiJSON)); err != nil {
		t.Fatal(err)
	}

	got := InspectAll(dir, now)
	for _, st := range got {
		if !st.Connected || st.Expired || st.ExpiresAt == nil {
			t.Fatalf("unexpected status for %s: %+v", st.Provider, st)
		}
	}
}

func TestExpiredAccessOnlyWithoutRefresh(t *testing.T) {
	now := time.Date(2026, 6, 1, 12, 0, 0, 0, time.UTC)
	past := now.Add(-time.Hour)

	c := InspectBytes(Claude, []byte(fmt.Sprintf(`{"claudeAiOauth":{"accessToken":"a","expiresAt":%d}}`, past.UnixMilli())), now)
	if !c.Connected || !c.Expired {
		t.Fatalf("expected claude expired, got %+v", c)
	}
	x := InspectBytes(Codex, []byte(fmt.Sprintf(`{"tokens":{"access_token":%q}}`, fakeJWT(past.Unix()))), now)
	if !x.Connected || !x.Expired {
		t.Fatalf("expected codex expired, got %+v", x)
	}
	g := InspectBytes(Gemini, []byte(fmt.Sprintf(`{"token":{"access_token":"a","expiry":%q}}`, past.Format(time.RFC3339))), now)
	if !g.Connected || !g.Expired {
		t.Fatalf("expected gemini expired, got %+v", g)
	}
}

func TestEnsurePlaceholders(t *testing.T) {
	dir := t.TempDir()
	if err := EnsurePlaceholders(dir); err != nil {
		t.Fatal(err)
	}
	for _, p := range AllProviders {
		info, err := os.Stat(filepath.Join(dir, FileName(p)))
		if err != nil {
			t.Fatalf("missing placeholder for %s: %v", p, err)
		}
		if info.IsDir() {
			t.Fatalf("expected file, got dir for %s", p)
		}
	}
}

func TestExistingCredentialWriteKeepsInodeAndMakesFilePrivate(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Unix permissions")
	}
	path := filepath.Join(t.TempDir(), "fixture")
	if err := os.WriteFile(path, []byte("EXAMPLE=fixture\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.Chmod(path, 0o644); err != nil {
		t.Fatal(err)
	}
	before, err := os.Stat(path)
	if err != nil {
		t.Fatal(err)
	}
	err = WriteCredentialFile(path, []byte("updated"))
	if err != nil {
		t.Fatal(err)
	}
	after, err := os.Stat(path)
	if err != nil {
		t.Fatal(err)
	}
	if !os.SameFile(before, after) || after.Mode().Perm() != 0o600 {
		t.Fatalf("file replaced or too permissive: %v", after.Mode().Perm())
	}
}
