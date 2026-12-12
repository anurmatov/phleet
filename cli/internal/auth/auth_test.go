package auth

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"
	"time"

	"github.com/anurmatov/phleet/cli/internal/creds"
)

func TestSpecForAllProviders(t *testing.T) {
	for _, p := range creds.AllProviders {
		spec, err := SpecFor(p)
		if err != nil {
			t.Fatalf("SpecFor(%s): %v", p, err)
		}
		if spec.ContainerMount == "" || spec.RelCredFile == "" || len(spec.Command) == 0 {
			t.Fatalf("incomplete spec for %s: %+v", p, spec)
		}
	}
}

func TestCopyFromHostValidatesAndStores(t *testing.T) {
	home := t.TempDir()
	stateDir := t.TempDir()
	claudeDir := filepath.Join(home, ".claude")
	if err := os.MkdirAll(claudeDir, 0o700); err != nil {
		t.Fatal(err)
	}
	payload := `{"claudeAiOauth":{"refreshToken":"rt_test","expiresAt":4102444800000}}`
	if err := os.WriteFile(filepath.Join(claudeDir, ".credentials.json"), []byte(payload), 0o600); err != nil {
		t.Fatal(err)
	}

	if err := CopyFromHost(home, stateDir, creds.Claude); err != nil {
		t.Fatal(err)
	}
	st := creds.Inspect(stateDir, creds.Claude, time.Now().UTC())
	if !st.Connected || st.Expired {
		t.Fatalf("expected connected claude status, got %+v", st)
	}
}

func TestRegisterRefreshScheduleIdempotent(t *testing.T) {
	var gotAuth string
	var gotBody map[string]any
	calls := 0
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		calls++
		gotAuth = r.Header.Get("Authorization")
		_ = json.NewDecoder(r.Body).Decode(&gotBody)
		if calls == 1 {
			w.WriteHeader(http.StatusCreated)
			_, _ = w.Write([]byte(`{"ok":true}`))
			return
		}
		w.WriteHeader(http.StatusConflict)
		_, _ = w.Write([]byte(`{"error":"schedule already exists"}`))
	}))
	defer srv.Close()

	created, err := RegisterRefreshSchedule(srv.URL, "tok123", creds.Gemini)
	if err != nil || !created {
		t.Fatalf("first call: created=%v err=%v", created, err)
	}
	if gotAuth != "Bearer tok123" || gotBody["scheduleId"] != "auth-token-refresh-gemini-30m" {
		t.Fatalf("unexpected request auth=%q body=%v", gotAuth, gotBody)
	}
	created, err = RegisterRefreshSchedule(srv.URL, "tok123", creds.Gemini)
	if err != nil || created {
		t.Fatalf("second call should treat already exists as ok: created=%v err=%v", created, err)
	}
}
