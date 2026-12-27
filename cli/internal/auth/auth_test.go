package auth

import (
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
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

func TestLoginArgsKeepsLinuxCredentialsOwnedByInvokingUser(t *testing.T) {
	for _, provider := range creds.AllProviders {
		spec, err := SpecFor(provider)
		if err != nil {
			t.Fatal(err)
		}
		linux, rel := loginArgs(spec, "fleet:agent", "/fixture", "linux", 1234, 5678, false)
		args := strings.Join(linux, " ")
		if !strings.Contains(args, "--user 1234:5678 -e HOME=/tmp/phleet-auth --workdir /tmp/phleet-auth") ||
			!strings.Contains(args, "-v /fixture:/tmp/phleet-auth") || rel != spec.HostRelPath {
			t.Fatalf("%s has wrong Linux login arguments: %v (%s)", provider, linux, rel)
		}
		desktop, rel := loginArgs(spec, "fleet:agent", "/fixture", "darwin", 1234, 5678, false)
		args = strings.Join(desktop, " ")
		if strings.Contains(args, "--user") || !strings.Contains(args, "-v /fixture:"+spec.ContainerMount) || rel != spec.RelCredFile {
			t.Fatalf("%s changed its Desktop login mounts: %v (%s)", provider, desktop, rel)
		}
		rootless, rel := loginArgs(spec, "fleet:agent", "/fixture", "linux", 1234, 5678, true)
		if strings.Join(rootless, " ") != args || rel != spec.RelCredFile {
			t.Fatalf("%s rootless login should keep the daemon's UID mapping: %v (%s)", provider, rootless, rel)
		}
	}
}

func TestExpiredAccessOnlyImportLeavesPreviousCredentials(t *testing.T) {
	dir := t.TempDir()
	file := filepath.Join(dir, creds.FileName(creds.Claude))
	previous := []byte(`{"claudeAiOauth":{"refreshToken":"fixture"}}`)
	if err := os.WriteFile(file, previous, 0o600); err != nil {
		t.Fatal(err)
	}
	err := storeValidated(dir, creds.Claude, []byte(`{"claudeAiOauth":{"accessToken":"fixture","expiresAt":1}}`))
	if err == nil || !strings.Contains(err.Error(), "expired access token") {
		t.Fatalf("expired token accepted: %v", err)
	}
	actual, err := os.ReadFile(file)
	if err != nil || string(actual) != string(previous) {
		t.Fatal("previous credentials changed")
	}
}

func TestRequestBrowserSignInCode(t *testing.T) {
	var gotAuth, gotPath, gotMethod string
	status := http.StatusOK
	body := `{"code":"oneTimeSyntheticCode_1234567890","expiresInSeconds":120}`
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		gotAuth = r.Header.Get("Authorization")
		gotPath = r.URL.Path
		gotMethod = r.Method
		w.WriteHeader(status)
		_, _ = w.Write([]byte(body))
	}))
	defer srv.Close()

	code, err := RequestBrowserSignInCode(srv.URL, "svc-token")
	if err != nil || code != "oneTimeSyntheticCode_1234567890" {
		t.Fatalf("got code=%q err=%v", code, err)
	}
	if gotMethod != http.MethodPost || gotPath != "/api/auth/browser-codes" || gotAuth != "Bearer svc-token" {
		t.Fatalf("unexpected request: %s %s auth=%q", gotMethod, gotPath, gotAuth)
	}

	status = http.StatusNotFound
	body = `{"error":"not found"}`
	if _, err := RequestBrowserSignInCode(srv.URL, "svc-token"); !errors.Is(err, ErrBrowserCodesUnsupported) {
		t.Fatalf("expected ErrBrowserCodesUnsupported on 404, got %v", err)
	}

	status = http.StatusUnauthorized
	body = `{"error":"unauthorized"}`
	if _, err := RequestBrowserSignInCode(srv.URL, "bad-token"); err == nil || errors.Is(err, ErrBrowserCodesUnsupported) {
		t.Fatalf("expected generic error on 401, got %v", err)
	}
}

// #700: a fresh login is pushed to running agents through AuthTokenRefreshWorkflow with ForceRefresh.
func TestTriggerForceRefresh(t *testing.T) {
	var gotAuth, gotPath string
	var body map[string]any
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		gotAuth, gotPath = r.Header.Get("Authorization"), r.Method+" "+r.URL.Path
		_ = json.NewDecoder(r.Body).Decode(&body)
		_, _ = w.Write([]byte(`{"workflowId":"AuthTokenRefreshWorkflow-1","workflowNamespace":"fleet"}`))
	}))
	if err := TriggerForceRefresh(srv.URL, "tok123", creds.Codex); err != nil {
		t.Fatal(err)
	}
	if gotPath != "POST /api/workflows/start" || gotAuth != "Bearer tok123" {
		t.Fatalf("request %q auth %q", gotPath, gotAuth)
	}
	input, _ := body["input"].(map[string]any)
	if body["workflowType"] != "AuthTokenRefreshWorkflow" || body["namespace"] != "fleet" || body["taskQueue"] != "fleet" ||
		input["ForceRefresh"] != true || fmt.Sprint(input["Providers"]) != "[codex]" {
		t.Fatalf("unexpected body: %v", body)
	}
	srv.Close()

	// A stopped stack: an error for the caller to report, never a panic or a hang.
	if err := TriggerForceRefresh(srv.URL, "tok123", creds.Codex); err == nil {
		t.Fatal("expected an error for an unreachable orchestrator")
	}
	refusing := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusServiceUnavailable)
	}))
	defer refusing.Close()
	if err := TriggerForceRefresh(refusing.URL, "tok123", creds.Codex); err == nil || err.Error() != "HTTP 503" {
		t.Fatalf("expected HTTP 503, got %v", err)
	}
}

// #914: right after `phleet init` Temporal is still starting, so the first attempts can time out or fail.
func TestRegisterRefreshScheduleRetriesOnlyTransientFailures(t *testing.T) {
	oldTimeout, oldDelays := scheduleAttemptTimeout, scheduleRetryDelays
	defer func() { scheduleAttemptTimeout, scheduleRetryDelays = oldTimeout, oldDelays }()
	scheduleAttemptTimeout = 500 * time.Millisecond
	scheduleRetryDelays = []time.Duration{time.Millisecond, time.Millisecond}

	const duplicate = `{"error":"Failed to create schedule: Schedule already running"}`
	type reply struct {
		status int // 0 never answers, so the attempt times out
		body   string
	}
	for _, tt := range []struct {
		name        string
		replies     []reply
		wantCalls   int32
		wantCreated bool
		wantErr     string
	}{
		{"timeout then created", []reply{{}, {status: 201}}, 2, true, ""},
		{"5xx twice then created", []reply{{status: 500}, {status: 503}, {status: 201}}, 3, true, ""},
		{"timed-out attempt had created it", []reply{{}, {500, duplicate}}, 2, false, ""},
		{"existing schedule is not retried", []reply{{500, duplicate}}, 1, false, ""},
		{"5xx gives up after two retries", []reply{{500, "one"}, {500, "two"}, {503, "three"}}, 3, false, "HTTP 503: three"},
		{"4xx is final", []reply{{400, "bad cron"}}, 1, false, "HTTP 400: bad cron"},
		{"401 is final", []reply{{401, "no"}}, 1, false, "HTTP 401: no"},
	} {
		t.Run(tt.name, func(t *testing.T) {
			var calls atomic.Int32
			release := make(chan struct{})
			srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				n := int(calls.Add(1))
				var body map[string]any
				if err := json.NewDecoder(r.Body).Decode(&body); err != nil || body["scheduleId"] != "auth-token-refresh-claude-30m" {
					t.Errorf("attempt %d sent body %v (%v)", n, body, err)
				}
				if n > len(tt.replies) {
					w.WriteHeader(http.StatusTeapot)
					return
				}
				if tt.replies[n-1].status == 0 {
					<-release
					return
				}
				w.WriteHeader(tt.replies[n-1].status)
				_, _ = w.Write([]byte(tt.replies[n-1].body))
			}))
			defer srv.Close()
			defer close(release)

			created, err := RegisterRefreshSchedule(srv.URL, "tok123", creds.Claude)
			if calls.Load() != tt.wantCalls || created != tt.wantCreated {
				t.Fatalf("calls=%d created=%v err=%v", calls.Load(), created, err)
			}
			if (tt.wantErr == "") != (err == nil) || (err != nil && err.Error() != tt.wantErr) {
				t.Fatalf("err = %v, want %q", err, tt.wantErr)
			}
		})
	}
}
