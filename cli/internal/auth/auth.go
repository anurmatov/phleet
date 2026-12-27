package auth

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"time"

	"github.com/anurmatov/phleet/cli/internal/creds"
	"github.com/anurmatov/phleet/cli/internal/docker"
)

// ErrBrowserCodesUnsupported is returned when the running orchestrator does not implement
// POST /api/auth/browser-codes (HTTP 404), allowing the CLI to fall back to the plain URL.
var ErrBrowserCodesUnsupported = errors.New("orchestrator does not support one-time browser sign-in codes")

// LoginSpec describes the containerized login invocation for one provider.
type LoginSpec struct {
	ContainerMount string
	RelCredFile    string
	Command        []string
	HostRelPath    string
}

// SpecFor returns the verified headless login contract for provider p.
func SpecFor(p creds.Provider) (LoginSpec, error) {
	switch p {
	case creds.Claude:
		return LoginSpec{
			ContainerMount: "/root/.claude",
			RelCredFile:    ".credentials.json",
			Command:        []string{"claude", "auth", "login"},
			HostRelPath:    filepath.Join(".claude", ".credentials.json"),
		}, nil
	case creds.Codex:
		return LoginSpec{
			ContainerMount: "/root/.codex",
			RelCredFile:    "auth.json",
			Command:        []string{"codex", "login", "--device-auth"},
			HostRelPath:    filepath.Join(".codex", "auth.json"),
		}, nil
	case creds.Gemini:
		return LoginSpec{
			ContainerMount: "/root/.gemini",
			RelCredFile:    filepath.Join("antigravity-cli", "antigravity-oauth-token"),
			Command:        []string{"agy", "login", "--no-browser"},
			HostRelPath:    filepath.Join(".gemini", "antigravity-cli", "antigravity-oauth-token"),
		}, nil
	default:
		return LoginSpec{}, fmt.Errorf("unsupported provider %q", p)
	}
}

// LoginInContainer runs the provider's pinned CLI inside a throwaway agent container,
// validates the resulting credential JSON, and writes it to stateDir with 0600 permissions.
func LoginInContainer(dc *docker.Client, agentImage, stateDir string, p creds.Provider) error {
	spec, err := SpecFor(p)
	if err != nil {
		return err
	}

	// Ensure image is present before attaching interactive TTY.
	if _, err := dc.Runner.Output("", "image", "inspect", agentImage); err != nil {
		fmt.Fprintf(dc.Stdout, "Pulling %s...\n", agentImage)
		if err := dc.Runner.Run("", dc.Stdout, dc.Stderr, "pull", agentImage); err != nil {
			return fmt.Errorf("could not pull agent image %s: %w", agentImage, err)
		}
	}

	// Stage under stateDir (already Docker-shared across macOS/Linux runtimes) rather than OS temp.
	tmpDir, err := os.MkdirTemp(stateDir, ".auth-tmp-*")
	if err != nil {
		return err
	}
	defer os.RemoveAll(tmpDir)
	_ = os.Chmod(tmpDir, 0o700)

	uid, gid := os.Getuid(), os.Getgid()
	// Root inside a rootless daemon already maps to its invoking host user.
	rootless := false
	if runtime.GOOS == "linux" && uid != 0 {
		options, err := dc.Runner.Output("", "info", "--format", "{{range .SecurityOptions}}{{println .}}{{end}}")
		rootless = err == nil && strings.Contains(options, "name=rootless")
	}
	args, relFile := loginArgs(spec, agentImage, tmpDir, runtime.GOOS, uid, gid, rootless)

	if err := dc.Runner.RunInteractive("", args...); err != nil {
		return fmt.Errorf("%s login exited with error: %w", p, err)
	}

	raw, err := os.ReadFile(filepath.Join(tmpDir, relFile))
	if err != nil {
		return fmt.Errorf("login finished, but %s was not created (%w)", relFile, err)
	}

	return storeValidated(stateDir, p, raw)
}

// On native Linux a rootful container writes with the host-visible UID/GID.
func loginArgs(spec LoginSpec, image, dir, goos string, uid, gid int, rootless bool) ([]string, string) {
	args := []string{"run", "-it", "--rm", "-e", "BROWSER=false"}
	mount, credential := spec.ContainerMount, spec.RelCredFile
	if goos == "linux" && uid != 0 && !rootless {
		mount, credential = "/tmp/phleet-auth", spec.HostRelPath
		args = append(args, "--user", fmt.Sprintf("%d:%d", uid, gid), "-e", "HOME="+mount, "--workdir", mount)
	}
	args = append(args, "-v", fmt.Sprintf("%s:%s", dir, mount), "--entrypoint", "", image)
	return append(args, spec.Command...), credential
}

// CopyFromHost copies an existing host credential (or macOS keychain entry for Claude)
// into stateDir after validating its JSON structure.
func CopyFromHost(homeDir, stateDir string, p creds.Provider) error {
	spec, err := SpecFor(p)
	if err != nil {
		return err
	}
	var raw []byte
	hostPath := filepath.Join(homeDir, spec.HostRelPath)
	if b, readErr := os.ReadFile(hostPath); readErr == nil && len(bytes.TrimSpace(b)) > 0 {
		raw = b
	} else if p == creds.Claude && runtime.GOOS == "darwin" {
		if b, kcErr := exec.Command("security", "find-generic-password", "-s", "Claude Code-credentials", "-w").Output(); kcErr == nil && len(bytes.TrimSpace(b)) > 0 {
			raw = bytes.TrimSpace(b)
		}
	}
	if len(raw) == 0 {
		return fmt.Errorf("no host credentials found at %s (run `phleet auth %s` without --from-host to authenticate interactively)", hostPath, p)
	}
	return storeValidated(stateDir, p, raw)
}

func storeValidated(stateDir string, p creds.Provider, raw []byte) error {
	st := creds.InspectBytes(p, raw, time.Now().UTC())
	if st.Expired {
		return fmt.Errorf("credential file for %s contains an expired access token without a refresh token", p)
	}
	if !st.Connected {
		return fmt.Errorf("credential file for %s did not contain a valid OAuth token payload", p)
	}
	dest := filepath.Join(stateDir, creds.FileName(p))
	return creds.WriteCredentialFile(dest, raw)
}

// Temporal can still be warming up right after `phleet init`, when creating a schedule is slow or
// fails for a moment. Variables only so tests need not wait.
var (
	scheduleAttemptTimeout = 15 * time.Second
	scheduleRetryDelays    = []time.Duration{2 * time.Second, 4 * time.Second}
)

// RegisterRefreshSchedule ensures the 30-minute AuthTokenRefreshWorkflow Temporal
// schedule exists for provider p on the running orchestrator. Timeouts, network errors and
// HTTP 5xx are retried; any other refusal is final.
func RegisterRefreshSchedule(orchestratorURL, authToken string, p creds.Provider) (created bool, err error) {
	scheduleID := fmt.Sprintf("auth-token-refresh-%s-30m", p)
	inputJSON := fmt.Sprintf(`{"Providers":[%q]}`, string(p))
	body, _ := json.Marshal(map[string]any{
		"scheduleId":     scheduleID,
		"namespace":      "fleet",
		"workflowType":   "AuthTokenRefreshWorkflow",
		"taskQueue":      "fleet",
		"cronExpression": "*/30 * * * *",
		"inputJson":      inputJSON,
		"memo":           fmt.Sprintf("Refreshes %s OAuth tokens every 30 minutes", p),
		"paused":         false,
	})

	for attempt := 0; ; attempt++ {
		created, retry, err := postSchedule(orchestratorURL, authToken, body)
		if err == nil || !retry || attempt == len(scheduleRetryDelays) {
			return created, err
		}
		time.Sleep(scheduleRetryDelays[attempt])
	}
}

// postSchedule makes one attempt; retry reports whether its error may be transient.
func postSchedule(orchestratorURL, authToken string, body []byte) (created, retry bool, err error) {
	req, err := http.NewRequest(http.MethodPost, strings.TrimRight(orchestratorURL, "/")+"/api/schedules", bytes.NewReader(body))
	if err != nil {
		return false, false, err
	}
	req.Header.Set("Content-Type", "application/json")
	if authToken != "" {
		req.Header.Set("Authorization", "Bearer "+authToken)
	}

	client := &http.Client{Timeout: scheduleAttemptTimeout}
	resp, err := client.Do(req)
	if err != nil {
		return false, true, err
	}
	defer resp.Body.Close()
	respBody, _ := io.ReadAll(io.LimitReader(resp.Body, 4096))

	if resp.StatusCode >= 200 && resp.StatusCode < 300 {
		return true, false, nil
	}
	// The orchestrator reports a duplicate as HTTP 500 with Temporal's "Schedule already running". An
	// attempt that timed out here may still have created it, so this must be read before the status.
	lower := strings.ToLower(string(respBody))
	if strings.Contains(lower, "already exists") || strings.Contains(lower, "already_exists") ||
		strings.Contains(lower, "schedule already running") {
		return false, false, nil
	}
	return false, resp.StatusCode >= 500, fmt.Errorf("HTTP %d: %s", resp.StatusCode, strings.TrimSpace(string(respBody)))
}

// TriggerForceRefresh starts AuthTokenRefreshWorkflow with ForceRefresh for provider p on the
// running orchestrator, so every running agent receives the credentials just written (#700).
func TriggerForceRefresh(orchestratorURL, authToken string, p creds.Provider) error {
	body, _ := json.Marshal(map[string]any{
		"workflowType": "AuthTokenRefreshWorkflow",
		"namespace":    "fleet",
		"taskQueue":    "fleet",
		"input":        map[string]any{"Providers": []string{string(p)}, "ForceRefresh": true},
	})
	req, err := http.NewRequest(http.MethodPost, strings.TrimRight(orchestratorURL, "/")+"/api/workflows/start", bytes.NewReader(body))
	if err != nil {
		return err
	}
	req.Header.Set("Content-Type", "application/json")
	if authToken != "" {
		req.Header.Set("Authorization", "Bearer "+authToken)
	}
	client := &http.Client{Timeout: 10 * time.Second}
	resp, err := client.Do(req)
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return fmt.Errorf("HTTP %d", resp.StatusCode)
	}
	return nil
}

// RequestBrowserSignInCode mints a short-lived, single-use browser sign-in code from the
// orchestrator so the CLI can open the dashboard signed in without exposing ORCHESTRATOR_AUTH_TOKEN.
func RequestBrowserSignInCode(orchestratorURL, authToken string) (string, error) {
	req, err := http.NewRequest(
		http.MethodPost,
		strings.TrimRight(orchestratorURL, "/")+"/api/auth/browser-codes",
		bytes.NewReader([]byte("{}")),
	)
	if err != nil {
		return "", err
	}
	req.Header.Set("Content-Type", "application/json")
	if authToken != "" {
		req.Header.Set("Authorization", "Bearer "+authToken)
	}

	client := &http.Client{Timeout: 10 * time.Second}
	resp, err := client.Do(req)
	if err != nil {
		return "", err
	}
	defer resp.Body.Close()

	if resp.StatusCode == http.StatusNotFound {
		return "", ErrBrowserCodesUnsupported
	}
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return "", fmt.Errorf("HTTP %d", resp.StatusCode)
	}

	var payload struct {
		Code string `json:"code"`
	}
	if err := json.NewDecoder(io.LimitReader(resp.Body, 4096)).Decode(&payload); err != nil {
		return "", fmt.Errorf("invalid browser-codes response: %w", err)
	}
	code := strings.TrimSpace(payload.Code)
	if code == "" {
		return "", errors.New("orchestrator returned an empty browser sign-in code")
	}
	return code, nil
}
