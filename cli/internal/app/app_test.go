package app

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/anurmatov/phleet/cli/internal/docker"
	"github.com/anurmatov/phleet/cli/internal/envfile"
)

type mockRunner struct {
	calls             []string
	failPull          string
	qdrantVer         string
	qdrantVolume      bool
	checkMemoryAssets func(string) error
	hasQdrant         bool
	volumes           string
	volErr            error
	hasMinio          bool
	infoErr           error
	composeVersionErr error
	// ports answers `docker compose port <service> <port>`; a service missing here is not running.
	ports           map[string]string
	psIDs           string
	inspectJSON     string
	networksLS      string
	networkInspects map[string]string
	composeVolumes  string
	volumeInspect   string
	failRunContains string
	df              string // answers the disk probe; empty means free space cannot be read
}

func (m *mockRunner) Output(_ string, args ...string) (string, error) {
	cmd := strings.Join(args, " ")
	m.calls = append(m.calls, cmd)
	switch {
	case cmd == "ps -a -q":
		return m.psIDs, nil
	case strings.HasPrefix(cmd, "inspect ") && !strings.HasPrefix(cmd, "inspect --format"):
		if m.inspectJSON != "" {
			return m.inspectJSON, nil
		}
		return "[]", nil
	case cmd == "network ls --format {{.Name}}":
		return m.networksLS, nil
	case strings.HasPrefix(cmd, "network inspect "):
		netName := strings.TrimPrefix(cmd, "network inspect ")
		if raw, ok := m.networkInspects[netName]; ok {
			return raw, nil
		}
		return "[]", nil
	case strings.Contains(cmd, "config --volumes"):
		if m.composeVolumes != "" {
			return m.composeVolumes, nil
		}
		return "qdrant_data\nfleet_mysql_data\n", nil
	case strings.HasPrefix(cmd, "volume inspect "):
		if m.volumeInspect != "" {
			return m.volumeInspect, nil
		}
		return "[]", nil
	case len(args) >= 3 && args[len(args)-3] == "port":
		if p, ok := m.ports[args[len(args)-2]]; ok {
			return p + "\n", nil
		}
		return "", errors.New("service is not running")
	case strings.HasPrefix(cmd, "info "):
		if m.infoErr != nil {
			return "", m.infoErr
		}
		return "27.0.0", nil
	case cmd == "compose version":
		if m.composeVersionErr != nil {
			return "", m.composeVersionErr
		}
		return "Docker Compose version v2.29.0", nil
	case cmd == "volume ls -q":
		if m.qdrantVolume {
			return m.volumes + "fleet_qdrant_data\n", m.volErr
		}
		return m.volumes, m.volErr
	case strings.Contains(cmd, "config --images qdrant"):
		return "qdrant/qdrant:v1.20.0\n", nil
	case strings.Contains(cmd, "config --images"):
		return "ghcr.io/anurmatov/phleet-orchestrator:v0.1.0\nqdrant/qdrant:v1.20.0\n", nil
	case strings.HasPrefix(cmd, "container inspect qdrant "):
		if m.hasQdrant {
			return m.qdrantVer, nil
		}
		return "", errors.New("no such container")
	case strings.Contains(cmd, "--entrypoint df "):
		return m.df, nil
	case strings.HasPrefix(cmd, "run --rm --pull=never "):
		return ".qdrant-initialized\n", nil
	case strings.Contains(cmd, "config --services"):
		if strings.Contains(cmd, "--profile *") || strings.Contains(cmd, "--profile voice") {
			return "qdrant\nfleet-whisper\n", nil
		}
		return "qdrant\n", nil
	case cmd == "image inspect minio/minio" || cmd == "image inspect minio/mc":
		if m.hasMinio {
			return "sha256:minio", nil
		}
		return "", errors.New("not found")
	case strings.HasPrefix(cmd, "image inspect fleet:"):
		return "sha256:local", nil
	case strings.HasPrefix(cmd, "image inspect "):
		return "", errors.New("not cached")
	case strings.HasPrefix(cmd, "inspect --format"):
		return "healthy", nil
	default:
		return "", nil
	}
}

func (m *mockRunner) Run(dir string, _, _ io.Writer, args ...string) error {
	cmd := strings.Join(args, " ")
	m.calls = append(m.calls, cmd)
	if strings.HasSuffix(cmd, " down") {
		m.hasQdrant = false
	}
	if strings.Contains(cmd, "-t fleet:memory") && m.checkMemoryAssets != nil {
		return m.checkMemoryAssets(dir)
	}
	if m.failRunContains != "" && strings.Contains(cmd, m.failRunContains) {
		return errors.New("simulated docker failure")
	}
	if len(args) >= 2 && args[0] == "pull" && args[1] == m.failPull {
		return errors.New("simulated registry outage")
	}
	return nil
}

func (m *mockRunner) RunInteractive(_ string, args ...string) error {
	m.calls = append(m.calls, strings.Join(args, " "))
	return nil
}

func newTestApp(t *testing.T, r *mockRunner) (*App, *bytes.Buffer, *bytes.Buffer) {
	t.Helper()
	var out, errBuf bytes.Buffer
	home := t.TempDir()
	cwd := t.TempDir()
	return &App{
		Version:        "v0.1.0",
		Docker:         &docker.Client{Runner: r, Stdout: &out, Stderr: &errBuf},
		Stdout:         &out,
		Stderr:         &errBuf,
		Cwd:            cwd,
		HomeDir:        home,
		CanOpenBrowser: func() bool { return false },
		WaitDashboard:  func(string, time.Duration) error { return nil },
	}, &out, &errBuf
}

func TestInitStartsCorePlusCommsAndRunsMigrations(t *testing.T) {
	r := &mockRunner{}
	a, out, errBuf := newTestApp(t, r)

	code := a.Run([]string{"init"})
	if code != 0 {
		t.Fatalf("init exited %d\nstdout:\n%s\nstderr:\n%s", code, out.String(), errBuf.String())
	}

	joined := strings.Join(r.calls, "\n")
	if !strings.Contains(joined, "pull ghcr.io/anurmatov/phleet-agent:v0.1.0") {
		t.Fatalf("expected agent image pull, calls:\n%s", joined)
	}
	// New installs run fleet-telegram too (#804), so the wizard's Telegram step works at once.
	if !strings.Contains(joined, "--profile share-seaweedfs --profile comms --profile telegram run --rm -T fleet-comms-ops conversations migrate") {
		t.Fatalf("expected non-interactive comms migration with share-seaweedfs + comms + telegram profiles, calls:\n%s", joined)
	}
	if !strings.Contains(joined, "--profile share-seaweedfs --profile comms --profile telegram up -d --pull never") {
		t.Fatalf("expected up with --pull never, calls:\n%s", joined)
	}
	envBytes, err := os.ReadFile(filepath.Join(a.HomeDir, ".phleet", ".env"))
	if err != nil {
		t.Fatalf("expected .env in ~/.phleet: %v", err)
	}
	if !strings.Contains(string(envBytes), "FLEET_SHARE_STORE=seaweedfs") || !strings.Contains(string(envBytes), "FLEET_SHARE_SEAWEEDFS_SIGNING_KEY=") {
		t.Fatalf("expected SeaweedFS share store recorded in .env:\n%s", string(envBytes))
	}
}

// #914: a full Docker disk is reported before anything is pulled or started.
func TestInitChecksDockerDiskSpaceBeforeStarting(t *testing.T) {
	const df = "Filesystem 1024-blocks Used Available Capacity Mounted on\noverlay 60000000 1 %d 1%% /\n"
	for _, tt := range []struct {
		name               string
		freeKiB            int
		args               []string
		wantCode           int
		wantStderr         string
		wantProbe, wantRun bool
	}{
		{"critical", 1 << 20, []string{"init"}, 1, "Docker storage is nearly full (1.0 GiB free", true, false},
		{"low", 3 << 20, []string{"init"}, 0, "Warning: Docker storage is low on space (3.0 GiB free)", true, true},
		{"healthy", 50 << 20, []string{"init"}, 0, "", true, true},
		{"no start", 1 << 20, []string{"init", "--no-start"}, 0, "", false, false},
	} {
		t.Run(tt.name, func(t *testing.T) {
			r := &mockRunner{df: fmt.Sprintf(df, tt.freeKiB)}
			a, _, errBuf := newTestApp(t, r)
			if code := a.Run(tt.args); code != tt.wantCode {
				t.Fatalf("exit %d, stderr: %s", code, errBuf.String())
			}
			if !strings.Contains(errBuf.String(), tt.wantStderr) || (tt.wantStderr == "" && errBuf.Len() > 0) {
				t.Fatalf("stderr = %q, want %q", errBuf.String(), tt.wantStderr)
			}
			calls := strings.Join(r.calls, "\n")
			if strings.Contains(calls, "--entrypoint df ") != tt.wantProbe ||
				strings.Contains(calls, "pull ghcr.io/") != tt.wantRun || strings.Contains(calls, " up -d ") != tt.wantRun {
				t.Fatalf("unexpected calls:\n%s", calls)
			}
		})
	}
}

func TestShareStoreKeepsExistingMinioVolumeAndRefusesMissingImages(t *testing.T) {
	r := &mockRunner{volumes: "other_vol\nfleet_minio_data\n", hasMinio: false}
	a, _, errBuf := newTestApp(t, r)
	if code := a.Run([]string{"init"}); code == 0 {
		t.Fatal("expected init to refuse when fleet_minio_data exists but minio images are absent")
	}
	if !strings.Contains(errBuf.String(), "minio/minio") {
		t.Fatalf("expected missing minio image error, got: %s", errBuf.String())
	}

	r.calls = nil
	r.hasMinio = true
	errBuf.Reset()
	if code := a.Run([]string{"init"}); code != 0 {
		t.Fatalf("expected init with local minio images to succeed, stderr: %s", errBuf.String())
	}
	if !strings.Contains(strings.Join(r.calls, "\n"), "--profile share-minio") {
		t.Fatalf("expected share-minio profile, calls:\n%s", strings.Join(r.calls, "\n"))
	}
}

func TestShareStoreVolumeListFailureRefusesWithoutRecording(t *testing.T) {
	r := &mockRunner{volErr: errors.New("daemon unavailable")}
	a, _, errBuf := newTestApp(t, r)
	if code := a.Run([]string{"init"}); code == 0 {
		t.Fatal("expected init to fail when docker volume ls fails")
	}
	if !strings.Contains(errBuf.String(), "FLEET_SHARE_STORE was not recorded") {
		t.Fatalf("unexpected stderr: %s", errBuf.String())
	}
	envBytes, _ := os.ReadFile(filepath.Join(a.HomeDir, ".phleet", ".env"))
	if strings.Contains(string(envBytes), "FLEET_SHARE_STORE=") {
		t.Fatal("must not record FLEET_SHARE_STORE when volume list failed")
	}
}

func TestUpgradePullsBeforeDownAndRollsBackOnPullFailure(t *testing.T) {
	r := &mockRunner{}
	a, _, _ := newTestApp(t, r)
	if code := a.Run([]string{"init", "--version", "v0.1.0"}); code != 0 {
		t.Fatalf("init failed: %d", code)
	}
	stateDir := filepath.Join(a.HomeDir, ".phleet")
	composePath := filepath.Join(stateDir, "docker-compose.yml")
	beforeCompose, _ := os.ReadFile(composePath)

	a.Version = "v0.1.1" // run the target release's binary and embedded assets
	// Failed pull must leave running stack untouched and restore docker-compose.yml.
	r.calls = nil
	r.failPull = "ghcr.io/anurmatov/phleet-agent:v0.1.1"
	if code := a.Run([]string{"upgrade", "v0.1.1"}); code == 0 {
		t.Fatal("expected upgrade to fail when image pull fails")
	}
	joined := strings.Join(r.calls, "\n")
	if strings.Contains(joined, " down") || strings.Contains(joined, " up -d") {
		t.Fatalf("failed pull must not stop or start containers, calls:\n%s", joined)
	}
	afterFail, _ := os.ReadFile(composePath)
	if string(afterFail) != string(beforeCompose) {
		t.Fatal("expected docker-compose.yml to be rolled back on failed pull")
	}

	// Successful upgrade pulls BEFORE down.
	r.calls = nil
	r.failPull = ""
	if code := a.Run([]string{"upgrade", "v0.1.1"}); code != 0 {
		t.Fatal("expected upgrade to succeed")
	}
	joined = strings.Join(r.calls, "\n")
	pullIdx := strings.Index(joined, "pull ghcr.io/anurmatov/phleet-agent:v0.1.1")
	downIdx := strings.Index(joined, "--profile * down")
	if pullIdx < 0 || downIdx < 0 || pullIdx > downIdx {
		t.Fatalf("expected pull before down, calls:\n%s", joined)
	}
}

func TestInitTakesTheSetupKeyOnAFreshInstallOnly(t *testing.T) {
	a, out, errBuf := newTestApp(t, &mockRunner{})
	stateDir := filepath.Join(a.HomeDir, ".phleet")
	short := "only-31-characters-long-abcdefg"
	// Set but empty is refused like a short key; only an unset variable means "generate one".
	for _, bad := range []string{short, "", "   "} {
		errBuf.Reset()
		t.Setenv("PHLEET_SETUP_KEY", bad)
		if code := a.Run([]string{"init"}); code == 0 {
			t.Fatalf("expected a %d-character setup key to be refused", len(bad))
		}
		if _, err := os.Stat(stateDir); !os.IsNotExist(err) {
			t.Fatalf("a refused setup key must leave no state directory behind: %v", err)
		}
		if !strings.Contains(errBuf.String(), "at least 32 characters") || strings.Contains(out.String()+errBuf.String(), short) {
			t.Fatalf("expected the reason without the key: %s", errBuf.String())
		}
	}

	// A corrected key then works on the same host.
	key := "0123456789abcdefghijklmnopqrstuv"
	t.Setenv("PHLEET_SETUP_KEY", key)
	if code := a.Run([]string{"init"}); code != 0 {
		t.Fatalf("init with a 32-character setup key failed: %s", errBuf.String())
	}
	if got := readEnv(t, stateDir).Get("ORCHESTRATOR_AUTH_TOKEN"); got != key {
		t.Fatal("expected the setup key to be the sign-in token")
	}

	// A later init never changes who can sign in.
	t.Setenv("PHLEET_SETUP_KEY", strings.Repeat("z", 40))
	if code := a.Run([]string{"init"}); code != 0 {
		t.Fatalf("second init failed: %s", errBuf.String())
	}
	if got := readEnv(t, stateDir).Get("ORCHESTRATOR_AUTH_TOKEN"); got != key {
		t.Fatal("a second init must keep the sign-in token")
	}
	if !strings.Contains(errBuf.String(), "the sign-in token in .env was not changed") {
		t.Fatalf("expected a note that the new key was not used: %s", errBuf.String())
	}
	if all := out.String() + errBuf.String(); strings.Contains(all, key) || strings.Contains(all, strings.Repeat("z", 40)) {
		t.Fatal("a setup key must never be printed")
	}
}

func TestInitWithoutASetupKeyGeneratesTheToken(t *testing.T) {
	a, _, errBuf := newTestApp(t, &mockRunner{})
	t.Setenv("PHLEET_SETUP_KEY", "") // restores the variable after the test
	os.Unsetenv("PHLEET_SETUP_KEY")
	if code := a.Run([]string{"init"}); code != 0 {
		t.Fatalf("init without a setup key failed: %s", errBuf.String())
	}
	if got := readEnv(t, filepath.Join(a.HomeDir, ".phleet")).Get("ORCHESTRATOR_AUTH_TOKEN"); len(got) < 32 {
		t.Fatalf("expected a generated sign-in token, got %d characters", len(got))
	}
}

func TestBindAddressesSurviveInitAndUpgrade(t *testing.T) {
	a, _, errBuf := newTestApp(t, &mockRunner{})
	stateDir := filepath.Join(a.HomeDir, ".phleet")
	t.Setenv("FLEET_ORCHESTRATOR_BIND_ADDRESS", "127.0.0.1")
	t.Setenv("FLEET_DASHBOARD_BIND_ADDRESS", "172.17.0.1")
	check := func(step string) {
		t.Helper()
		env := readEnv(t, stateDir)
		if env.Get("FLEET_ORCHESTRATOR_BIND_ADDRESS") != "127.0.0.1" || env.Get("FLEET_DASHBOARD_BIND_ADDRESS") != "172.17.0.1" {
			t.Fatalf("%s: bind addresses not kept in .env", step)
		}
		compose, err := os.ReadFile(filepath.Join(stateDir, "docker-compose.yml"))
		if err != nil {
			t.Fatal(err)
		}
		for _, port := range []string{
			`"${FLEET_ORCHESTRATOR_BIND_ADDRESS:-}:3600:3600"`,
			`"${FLEET_DASHBOARD_BIND_ADDRESS:-}:${FLEET_DASHBOARD_PORT:-3700}:80"`,
		} {
			if !strings.Contains(string(compose), port) {
				t.Fatalf("%s: docker-compose.yml does not publish %s", step, port)
			}
		}
	}
	if code := a.Run([]string{"init"}); code != 0 {
		t.Fatalf("init failed: %s", errBuf.String())
	}
	check("init")

	// Later runs without the variables read them from .env.
	t.Setenv("FLEET_ORCHESTRATOR_BIND_ADDRESS", "")
	t.Setenv("FLEET_DASHBOARD_BIND_ADDRESS", "")
	if code := a.Run([]string{"init"}); code != 0 {
		t.Fatalf("second init failed: %s", errBuf.String())
	}
	check("second init")
	a.Version = "v0.1.1"
	if code := a.Run([]string{"upgrade", "v0.1.1"}); code != 0 {
		t.Fatalf("upgrade failed: %s", errBuf.String())
	}
	check("upgrade")
}

func TestInitWithoutBindAddressesKeepsTheDefault(t *testing.T) {
	a, _, errBuf := newTestApp(t, &mockRunner{})
	if code := a.Run([]string{"init", "--no-start"}); code != 0 {
		t.Fatalf("init failed: %s", errBuf.String())
	}
	env := readEnv(t, filepath.Join(a.HomeDir, ".phleet"))
	for _, key := range []string{"FLEET_ORCHESTRATOR_BIND_ADDRESS", "FLEET_DASHBOARD_BIND_ADDRESS"} {
		if env.Has(key) {
			t.Fatalf("%s must stay unset on a local install", key)
		}
	}
}

func readEnv(t *testing.T, stateDir string) *envfile.File {
	t.Helper()
	env, err := envfile.Load(filepath.Join(stateDir, ".env"))
	if err != nil {
		t.Fatal(err)
	}
	return env
}

func TestUpgradeRefusesUnsafeQdrantJumpBeforeStoppingStack(t *testing.T) {
	r := &mockRunner{}
	a, _, errBuf := newTestApp(t, r)
	if code := a.Run([]string{"init", "--version", "v0.1.0"}); code != 0 {
		t.Fatalf("init failed: %d", code)
	}

	r.calls = nil
	r.hasQdrant = true
	a.Version = "v0.1.1"
	r.qdrantVer = "v1.18.0" // >1 minor jump to v1.20.0
	if code := a.Run([]string{"upgrade", "v0.1.1"}); code == 0 {
		t.Fatal("expected Qdrant guard to refuse v1.18.0 -> v1.20.0")
	}
	if !strings.Contains(errBuf.String(), "one minor release at a time") {
		t.Fatalf("unexpected stderr: %s", errBuf.String())
	}
	joined := strings.Join(r.calls, "\n")
	if strings.Contains(joined, " down") || strings.Contains(joined, "pull ") {
		t.Fatalf("refused Qdrant check must not stop or pull, calls:\n%s", joined)
	}
}

func TestEnableDisableProfilePersistsAndShowsInStatus(t *testing.T) {
	r := &mockRunner{}
	a, out, _ := newTestApp(t, r)
	if code := a.Run([]string{"init", "--no-start"}); code != 0 {
		t.Fatalf("init failed: %d", code)
	}
	if code := a.Run([]string{"enable", "voice"}); code != 0 {
		t.Fatalf("enable voice failed: %d", code)
	}
	out.Reset()
	if code := a.Run([]string{"status"}); code != 0 {
		t.Fatalf("status failed: %d", code)
	}
	if !strings.Contains(out.String(), "voice") {
		t.Fatalf("expected voice profile in status:\n%s", out.String())
	}
}

func TestDownUpKeepsQdrantEvidenceAndStopsInactiveProfiles(t *testing.T) {
	r := &mockRunner{hasQdrant: true, qdrantVer: "v1.20.0", qdrantVolume: true}
	a, _, stderr := newTestApp(t, r)
	for _, args := range [][]string{{"init", "--no-start"}, {"enable", "voice"}, {"disable", "voice"}, {"down"}, {"up"}} {
		if a.Run(args) != 0 {
			t.Fatalf("%v: %s", args, stderr.String())
		}
	}
	calls := strings.Join(r.calls, "\n")
	if !r.hasQdrant || !strings.Contains(calls, "--profile * stop") || strings.Contains(calls, " down") {
		t.Fatal("down must leave the stopped Qdrant container as evidence")
	}
	remove, start := strings.Index(calls, "--profile * rm -s -f -- fleet-whisper"), strings.Index(calls, " up -d")
	if remove < 0 || start < remove {
		t.Fatal("up must remove the inactive service before starting active services")
	}

	r.calls = nil
	r.hasQdrant = false
	if a.Run([]string{"up"}) == 0 || !strings.Contains(stderr.String(), "storage exists") {
		t.Fatal("volume without a known writer must still be refused")
	}
	if strings.Contains(strings.Join(r.calls, "\n"), " up -d") {
		t.Fatal("unknown storage was started")
	}
}

func TestUpgradeRefusesTargetWithMismatchedEmbeddedAssets(t *testing.T) {
	r := &mockRunner{}
	a, _, stderr := newTestApp(t, r)
	if a.Run([]string{"init", "--no-start"}) != 0 {
		t.Fatal(stderr.String())
	}
	p := filepath.Join(a.HomeDir, ".phleet", "docker-compose.yml")
	before, err := os.ReadFile(p)
	if err != nil {
		t.Fatal(err)
	}
	if a.Run([]string{"upgrade", "--version", "v0.1.1"}) == 0 ||
		!strings.Contains(stderr.String(), "install the v0.1.1 phleet binary first") {
		t.Fatal(stderr.String())
	}
	after, err := os.ReadFile(p)
	if err != nil || !bytes.Equal(before, after) || strings.Contains(strings.Join(r.calls, "\n"), " down") {
		t.Fatal("mismatched target changed the deployment")
	}
}

func TestLocalMemoryBuildPreparesONNXFiles(t *testing.T) {
	dir := t.TempDir()
	if err := os.MkdirAll(filepath.Join(dir, "scripts", "lib"), 0o755); err != nil {
		t.Fatal(err)
	}
	helper, err := os.ReadFile("../../../scripts/lib/release-images.sh")
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "scripts", "lib", "release-images.sh"), helper, 0o644); err != nil {
		t.Fatal(err)
	}
	fakeDownload := `set -eu
mkdir -p models/fleet-memory
printf model > models/fleet-memory/all-MiniLM-L6-v2.onnx
printf vocab > models/fleet-memory/all-MiniLM-L6-v2-vocab.txt
`
	if err := os.WriteFile(filepath.Join(dir, "scripts", "download-onnx-model.sh"), []byte(fakeDownload), 0o644); err != nil {
		t.Fatal(err)
	}
	built := false
	r := &mockRunner{checkMemoryAssets: func(src string) error {
		built = true
		for _, f := range []string{"all-MiniLM-L6-v2.onnx", "all-MiniLM-L6-v2-vocab.txt"} {
			if _, err := os.Stat(filepath.Join(src, "models", "fleet-memory", f)); err != nil {
				return err
			}
		}
		return nil
	}}
	a, _, _ := newTestApp(t, r)
	if err := a.buildLocalImages(dir, nil); err != nil || !built {
		t.Fatalf("memory build=%v err=%v", built, err)
	}
}

func TestInitAutoOpensSignedInDashboardAndNeverPrintsCode(t *testing.T) {
	const syntheticCode = "syntheticBrowserCode_0123456789abcdef"
	var gotAuth string
	mintCalls := 0
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodPost && r.URL.Path == "/api/auth/browser-codes" {
			mintCalls++
			gotAuth = r.Header.Get("Authorization")
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"code":"` + syntheticCode + `","expiresInSeconds":120}`))
			return
		}
		http.NotFound(w, r)
	}))
	defer srv.Close()

	r := &mockRunner{ports: runningPorts(t, srv, "3700")}
	a, out, errBuf := newTestApp(t, r)
	a.CanOpenBrowser = func() bool { return true }
	var waitedURL, openedURL string
	a.WaitDashboard = func(u string, _ time.Duration) error {
		waitedURL = u
		return nil
	}
	a.OpenBrowser = func(u string) error {
		openedURL = u
		return nil
	}

	if code := a.Run([]string{"init"}); code != 0 {
		t.Fatalf("init exited %d\nstdout:\n%s\nstderr:\n%s", code, out.String(), errBuf.String())
	}
	if waitedURL != "http://127.0.0.1:3700/" {
		t.Fatalf("expected dashboard readiness check on 127.0.0.1:3700, got %q", waitedURL)
	}
	if mintCalls != 1 || !strings.HasPrefix(gotAuth, "Bearer ") || len(gotAuth) < 20 {
		t.Fatalf("expected 1 authenticated browser-codes call, calls=%d auth=%q", mintCalls, gotAuth)
	}
	if openedURL != "http://localhost:3700/#signin="+syntheticCode {
		t.Fatalf("unexpected opened URL: %q", openedURL)
	}
	if strings.Contains(out.String(), syntheticCode) || strings.Contains(errBuf.String(), syntheticCode) {
		t.Fatal("one-time sign-in code must never be printed to stdout or stderr")
	}
	if !strings.Contains(out.String(), "opened and signed in automatically") {
		t.Fatalf("expected auto-open message in stdout:\n%s", out.String())
	}
}

func TestInitNoOpenAndFallbackBehavior(t *testing.T) {
	t.Run("no-open skips minting and browser launch", func(t *testing.T) {
		mintCalls := 0
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			mintCalls++
			w.WriteHeader(http.StatusOK)
		}))
		defer srv.Close()

		r := &mockRunner{ports: runningPorts(t, srv, "3700")}
		a, _, errBuf := newTestApp(t, r)
		a.CanOpenBrowser = func() bool { return true }
		opened := false
		a.OpenBrowser = func(string) error { opened = true; return nil }

		if code := a.Run([]string{"init", "--no-open"}); code != 0 {
			t.Fatalf("init --no-open failed: %s", errBuf.String())
		}
		if mintCalls != 0 || opened {
			t.Fatalf("expected no minting or browser open, mintCalls=%d opened=%v", mintCalls, opened)
		}
	})

	t.Run("older orchestrator 404 falls back to plain URL", func(t *testing.T) {
		srv := httptest.NewServer(http.NotFoundHandler())
		defer srv.Close()

		r := &mockRunner{ports: runningPorts(t, srv, "3700")}
		a, out, errBuf := newTestApp(t, r)
		a.CanOpenBrowser = func() bool { return true }
		var openedURL string
		a.OpenBrowser = func(u string) error { openedURL = u; return nil }

		if code := a.Run([]string{"init"}); code != 0 {
			t.Fatalf("init failed: %s", errBuf.String())
		}
		if openedURL != "http://localhost:3700" {
			t.Fatalf("expected plain URL fallback on 404, got %q", openedURL)
		}
		if strings.Contains(errBuf.String(), "404") {
			t.Fatalf("404 fallback should be silent, stderr: %s", errBuf.String())
		}
		if !strings.Contains(out.String(), "ORCHESTRATOR_AUTH_TOKEN") {
			t.Fatalf("expected sign-in hint in stdout:\n%s", out.String())
		}
	})

	t.Run("browser launch error does not fail init and never leaks code", func(t *testing.T) {
		const syntheticCode = "secretOneTimeCode_9876543210"
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			_, _ = w.Write([]byte(`{"code":"` + syntheticCode + `","expiresInSeconds":120}`))
		}))
		defer srv.Close()

		r := &mockRunner{ports: runningPorts(t, srv, "3700")}
		a, out, errBuf := newTestApp(t, r)
		a.CanOpenBrowser = func() bool { return true }
		a.OpenBrowser = func(string) error { return errors.New("launcher missing") }

		if code := a.Run([]string{"init"}); code != 0 {
			t.Fatalf("init should succeed even when browser open fails: %s", errBuf.String())
		}
		if strings.Contains(out.String(), syntheticCode) || strings.Contains(errBuf.String(), syntheticCode) {
			t.Fatal("sign-in code leaked in output after browser error")
		}
	})
}

func TestDoctorPreInstallChecksPrerequisitesWithoutStateDir(t *testing.T) {
	r := &mockRunner{}
	a, out, errBuf := newTestApp(t, r)

	if code := a.Run([]string{"doctor", "--pre-install"}); code != 0 {
		t.Fatalf("doctor --pre-install exited %d\nstdout:\n%s\nstderr:\n%s", code, out.String(), errBuf.String())
	}
	joined := out.String()
	for _, want := range []string{
		"[OK]   Docker CLI & daemon",
		"[OK]   Docker Compose v2",
	} {
		if !strings.Contains(joined, want) {
			t.Fatalf("stdout lacks %q:\n%s", want, joined)
		}
	}
	if _, err := os.Stat(filepath.Join(a.HomeDir, ".phleet")); !os.IsNotExist(err) {
		t.Fatalf("doctor --pre-install created state directory: %v", err)
	}
}

func TestDoctorPreInstallReportsFailuresWithActionableFixes(t *testing.T) {
	for _, tt := range []struct {
		name       string
		infoErr    error
		composeErr error
		wantOK     []string
		wantFail   []string
	}{
		{
			name:    "missing daemon",
			infoErr: errors.New("Cannot connect to the Docker daemon"),
			wantOK:  []string{"[OK]   Docker Compose v2"},
			wantFail: []string{
				"[FAIL] Docker CLI & daemon: install Docker and start the Docker daemon",
			},
		},
		{
			name:       "missing compose v2",
			composeErr: errors.New("unknown command compose"),
			wantOK:     []string{"[OK]   Docker CLI & daemon"},
			wantFail: []string{
				"[FAIL] Docker Compose v2: install Docker Compose v2",
			},
		},
	} {
		t.Run(tt.name, func(t *testing.T) {
			r := &mockRunner{infoErr: tt.infoErr, composeVersionErr: tt.composeErr}
			a, out, _ := newTestApp(t, r)

			if code := a.Run([]string{"doctor", "--pre-install"}); code != 1 {
				t.Fatalf("doctor --pre-install exited %d, want 1\nstdout:\n%s", code, out.String())
			}
			for _, want := range append(tt.wantOK, tt.wantFail...) {
				if !strings.Contains(out.String(), want) {
					t.Fatalf("stdout lacks %q:\n%s", want, out.String())
				}
			}
			if _, err := os.Stat(filepath.Join(a.HomeDir, ".phleet")); !os.IsNotExist(err) {
				t.Fatalf("doctor --pre-install created state directory: %v", err)
			}
		})
	}
}

func TestInitFailsBeforeWritingStateWhenDockerUnavailable(t *testing.T) {
	r := &mockRunner{infoErr: errors.New("Cannot connect to the Docker daemon")}
	a, out, errBuf := newTestApp(t, r)

	if code := a.Run([]string{"init"}); code != 1 {
		t.Fatalf("init exited %d, want 1\nstdout:\n%s\nstderr:\n%s", code, out.String(), errBuf.String())
	}
	if !strings.Contains(out.String(), "[FAIL] Docker CLI & daemon: install Docker and start the Docker daemon") {
		t.Fatalf("stdout lacks actionable Docker fix:\n%s", out.String())
	}
	if _, err := os.Stat(filepath.Join(a.HomeDir, ".phleet")); !os.IsNotExist(err) {
		t.Fatalf("init wrote state directory despite failed prerequisite: %v", err)
	}
	joined := strings.Join(r.calls, "\n")
	if strings.Contains(joined, "up -d") || strings.Contains(joined, "pull ") {
		t.Fatalf("init attempted to start or pull after failed prerequisite:\n%s", joined)
	}
}

func TestInitBuildStillRequiresDocker(t *testing.T) {
	r := &mockRunner{infoErr: errors.New("Cannot connect to the Docker daemon")}
	a, out, _ := newTestApp(t, r)

	if code := a.Run([]string{"init", "--build"}); code != 1 {
		t.Fatalf("init --build exited %d, want 1\nstdout:\n%s", code, out.String())
	}
	if _, err := os.Stat(filepath.Join(a.HomeDir, ".phleet")); !os.IsNotExist(err) {
		t.Fatalf("init --build wrote state directory despite failed prerequisite: %v", err)
	}
}

func TestOpenCommand(t *testing.T) {
	const syntheticCode = "openCmdSyntheticCode_abcdef123456"
	mintCalls := 0
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodPost && r.URL.Path == "/api/auth/browser-codes" {
			mintCalls++
			_, _ = w.Write([]byte(`{"code":"` + syntheticCode + `","expiresInSeconds":120}`))
			return
		}
		http.NotFound(w, r)
	}))
	defer srv.Close()

	r := &mockRunner{ports: runningPorts(t, srv, "3700")}
	a, out, errBuf := newTestApp(t, r)
	if code := a.Run([]string{"init", "--no-start"}); code != 0 {
		t.Fatalf("init --no-start failed: %s", errBuf.String())
	}

	// Headless / SSH does not mint a code.
	out.Reset()
	errBuf.Reset()
	if code := a.Run([]string{"open"}); code != 0 {
		t.Fatalf("open headless failed: %s", errBuf.String())
	}
	if mintCalls != 0 || !strings.Contains(out.String(), "SSH or headless") {
		t.Fatalf("expected headless message with 0 mint calls, calls=%d out=%s", mintCalls, out.String())
	}

	// Desktop `phleet open` mints code and opens signed-in fragment URL.
	a.CanOpenBrowser = func() bool { return true }
	var openedURL string
	a.OpenBrowser = func(u string) error { openedURL = u; return nil }
	out.Reset()
	errBuf.Reset()
	if code := a.Run([]string{"open"}); code != 0 {
		t.Fatalf("open desktop failed: %s", errBuf.String())
	}
	if mintCalls != 1 || openedURL != "http://localhost:3700/#signin="+syntheticCode {
		t.Fatalf("unexpected open result: mintCalls=%d url=%q", mintCalls, openedURL)
	}
	if strings.Contains(out.String(), syntheticCode) || strings.Contains(errBuf.String(), syntheticCode) {
		t.Fatal("open printed one-time code")
	}

	// `phleet open --no-signin` opens plain URL without minting.
	openedURL = ""
	out.Reset()
	if code := a.Run([]string{"open", "--no-signin"}); code != 0 {
		t.Fatalf("open --no-signin failed: %s", errBuf.String())
	}
	if mintCalls != 1 || openedURL != "http://localhost:3700" {
		t.Fatalf("expected plain URL with no extra mint, mintCalls=%d url=%q", mintCalls, openedURL)
	}
}

// runningPorts is a running deployment: its dashboard published on dashboardPort, its orchestrator
// on the port of srv (which stands in for it).
func runningPorts(t *testing.T, srv *httptest.Server, dashboardPort string) map[string]string {
	t.Helper()
	u, err := url.Parse(srv.URL)
	if err != nil {
		t.Fatal(err)
	}
	return map[string]string{"fleet-dashboard": "0.0.0.0:" + dashboardPort, "fleet-orchestrator": "127.0.0.1:" + u.Port()}
}

// #698 review: the bearer goes only to the selected deployment's running orchestrator. A stopped
// deployment sends nothing, even to a listener on the address the CLI used to assume.
func TestOpenStoppedDeploymentMakesNoAuthenticatedRequest(t *testing.T) {
	requests := 0
	unrelated := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		requests++
		_, _ = w.Write([]byte(`{"code":"unrelatedListenerCode_0123456789","expiresInSeconds":120}`))
	}))
	defer unrelated.Close()

	for _, tc := range []struct {
		name  string
		ports map[string]string
	}{
		{"whole deployment stopped", nil},
		{"orchestrator stopped", map[string]string{"fleet-dashboard": "0.0.0.0:3700"}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			r := &mockRunner{ports: tc.ports}
			a, _, errBuf := newTestApp(t, r)
			a.OrchestratorIP = unrelated.URL
			if code := a.Run([]string{"init", "--no-start"}); code != 0 {
				t.Fatalf("init --no-start failed: %s", errBuf.String())
			}
			a.CanOpenBrowser = func() bool { return true }
			var openedURL string
			a.OpenBrowser = func(u string) error { openedURL = u; return nil }
			if code := a.Run([]string{"open"}); code != 0 {
				t.Fatalf("open failed: %s", errBuf.String())
			}
			if requests != 0 {
				t.Fatalf("expected no authenticated request, got %d", requests)
			}
			if openedURL != "http://localhost:3700" {
				t.Fatalf("expected the plain URL, got %q", openedURL)
			}
		})
	}
}

// #698 review: the handoff uses the port Compose actually published, and attaches a code only
// after the dashboard answered there.
func TestOpenUsesPublishedDashboardPortAndNeedsReadiness(t *testing.T) {
	const syntheticCode = "publishedPortSyntheticCode_0123456789"
	mintCalls := 0
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		mintCalls++
		_, _ = w.Write([]byte(`{"code":"` + syntheticCode + `","expiresInSeconds":120}`))
	}))
	defer srv.Close()

	t.Run("non-default published port", func(t *testing.T) {
		mintCalls = 0
		r := &mockRunner{ports: runningPorts(t, srv, "4700")}
		a, _, errBuf := newTestApp(t, r)
		if code := a.Run([]string{"init", "--no-start"}); code != 0 {
			t.Fatalf("init --no-start failed: %s", errBuf.String())
		}
		a.CanOpenBrowser = func() bool { return true }
		var waitedURL, openedURL string
		a.WaitDashboard = func(u string, _ time.Duration) error { waitedURL = u; return nil }
		a.OpenBrowser = func(u string) error { openedURL = u; return nil }
		if code := a.Run([]string{"open"}); code != 0 {
			t.Fatalf("open failed: %s", errBuf.String())
		}
		if waitedURL != "http://127.0.0.1:4700/" || openedURL != "http://localhost:4700/#signin="+syntheticCode || mintCalls != 1 {
			t.Fatalf("waited %q, opened %q, mint calls %d", waitedURL, openedURL, mintCalls)
		}
	})

	t.Run("readiness failure opens the plain URL without minting", func(t *testing.T) {
		mintCalls = 0
		r := &mockRunner{ports: runningPorts(t, srv, "4700")}
		a, out, errBuf := newTestApp(t, r)
		a.CanOpenBrowser = func() bool { return true }
		a.WaitDashboard = func(string, time.Duration) error { return errors.New("dashboard did not answer") }
		var openedURL string
		a.OpenBrowser = func(u string) error { openedURL = u; return nil }
		if code := a.Run([]string{"init"}); code != 0 {
			t.Fatalf("init failed: %s", errBuf.String())
		}
		if openedURL != "http://localhost:4700" || mintCalls != 0 {
			t.Fatalf("expected plain URL and no mint, opened %q, mint calls %d", openedURL, mintCalls)
		}
		if strings.Contains(out.String()+errBuf.String(), syntheticCode) {
			t.Fatal("sign-in code printed")
		}
	})
}

// #700: a fresh login reaches this stack's running agents at once, on the port its orchestrator
// publishes; a stopped stack never fails the login and receives no authenticated request.
func TestAuthSendsFreshCredentialsToRunningAgents(t *testing.T) {
	var started []map[string]any
	schedules, scheduleStatus := 0, http.StatusCreated
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.Method + " " + r.URL.Path {
		case "POST /api/schedules":
			schedules++
			w.WriteHeader(scheduleStatus)
		case "POST /api/workflows/start":
			var body map[string]any
			_ = json.NewDecoder(r.Body).Decode(&body)
			started = append(started, body)
			_, _ = w.Write([]byte(`{"workflowId":"AuthTokenRefreshWorkflow-1","workflowNamespace":"fleet"}`))
		default:
			http.NotFound(w, r)
		}
	}))
	defer srv.Close()
	// A listener on the address the CLI used to assume: it must never receive the bearer.
	unrelated := 0
	other := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) { unrelated++ }))
	defer other.Close()

	// The orchestrator published on another host port than 3600.
	r := &mockRunner{ports: runningPorts(t, srv, "3700")}
	a, out, errBuf := newTestApp(t, r)
	a.OrchestratorIP = other.URL
	if code := a.Run([]string{"init", "--no-start"}); code != 0 {
		t.Fatalf("init --no-start failed: %s", errBuf.String())
	}
	claudeDir := filepath.Join(a.HomeDir, ".claude")
	if err := os.MkdirAll(claudeDir, 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(claudeDir, ".credentials.json"),
		[]byte(`{"claudeAiOauth":{"refreshToken":"rt_test","expiresAt":4102444800000}}`), 0o600); err != nil {
		t.Fatal(err)
	}

	out.Reset()
	if code := a.Run([]string{"auth", "claude", "--from-host"}); code != 0 {
		t.Fatalf("auth failed: %s", errBuf.String())
	}
	if schedules != 1 || len(started) != 1 || unrelated != 0 {
		t.Fatalf("schedules=%d starts=%d unrelated=%d", schedules, len(started), unrelated)
	}
	input, _ := started[0]["input"].(map[string]any)
	if started[0]["workflowType"] != "AuthTokenRefreshWorkflow" || input["ForceRefresh"] != true || fmt.Sprint(input["Providers"]) != "[claude]" {
		t.Fatalf("unexpected refresh start: %v", started[0])
	}
	if !strings.Contains(out.String(), "Sending the new claude credentials to running agents.") {
		t.Fatalf("stdout:\n%s", out.String())
	}

	// The stack runs but refuses the schedule (#914): the note must not say to start Phleet. A 4xx,
	// because it is not retried.
	scheduleStatus = http.StatusBadRequest
	out.Reset()
	if code := a.Run([]string{"auth", "claude", "--from-host"}); code != 0 {
		t.Fatalf("auth must not fail when the schedule is refused: %s", errBuf.String())
	}
	for _, want := range []string{"credentials were saved", "HTTP 400", "Temporal may still be starting up", "run `phleet auth claude` again", "Schedules"} {
		if !strings.Contains(out.String(), want) {
			t.Fatalf("note lacks %q:\n%s", want, out.String())
		}
	}
	if strings.Contains(out.String(), "start Phleet") || schedules != 2 || len(started) != 2 {
		t.Fatalf("schedules=%d starts=%d stdout:\n%s", schedules, len(started), out.String())
	}

	// The stack is stopped: no binding, no request anywhere, and the login still succeeds.
	r.ports = nil
	out.Reset()
	if code := a.Run([]string{"auth", "claude", "--from-host"}); code != 0 {
		t.Fatalf("auth must not fail when the stack is down: %s", errBuf.String())
	}
	if schedules != 2 || len(started) != 2 || unrelated != 0 {
		t.Fatalf("a stopped stack received requests: schedules=%d starts=%d unrelated=%d", schedules, len(started), unrelated)
	}
	if !strings.Contains(out.String(), "Phleet is not running") {
		t.Fatalf("stdout:\n%s", out.String())
	}
}

func TestUninstallFlagParsingAndTargetValidation(t *testing.T) {
	t.Run("rejects unknown flag", func(t *testing.T) {
		r := &mockRunner{}
		a, _, errBuf := newTestApp(t, r)
		if code := a.Run([]string{"uninstall", "--unknown"}); code != 1 {
			t.Fatalf("expected exit 1, got %d", code)
		}
		if len(r.calls) != 0 || !strings.Contains(errBuf.String(), "flag provided but not defined") {
			t.Fatalf("calls=%v stderr=%s", r.calls, errBuf.String())
		}
	})

	t.Run("rejects unexpected positional argument", func(t *testing.T) {
		r := &mockRunner{}
		a, _, errBuf := newTestApp(t, r)
		if code := a.Run([]string{"uninstall", "purge"}); code != 1 {
			t.Fatalf("expected exit 1, got %d", code)
		}
		if len(r.calls) != 0 || !strings.Contains(errBuf.String(), "unexpected arguments") {
			t.Fatalf("calls=%v stderr=%s", r.calls, errBuf.String())
		}
	})

	t.Run("rejects uninitialized state directory", func(t *testing.T) {
		r := &mockRunner{}
		a, _, errBuf := newTestApp(t, r)
		if code := a.Run([]string{"uninstall"}); code != 1 {
			t.Fatalf("expected exit 1, got %d", code)
		}
		if len(r.calls) != 0 || !strings.Contains(errBuf.String(), "no Phleet deployment found") {
			t.Fatalf("calls=%v stderr=%s", r.calls, errBuf.String())
		}
	})

	t.Run("rejects directory with .env but no docker-compose.yml", func(t *testing.T) {
		r := &mockRunner{}
		a, _, errBuf := newTestApp(t, r)
		otherDir := filepath.Join(a.HomeDir, "random-app")
		if err := os.MkdirAll(otherDir, 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(otherDir, ".env"), []byte("APP=1\n"), 0o600); err != nil {
			t.Fatal(err)
		}
		if code := a.Run([]string{"uninstall", "--dir", otherDir, "--purge", "--yes"}); code != 1 {
			t.Fatalf("expected exit 1, got %d", code)
		}
		if !strings.Contains(errBuf.String(), "no docker-compose.yml") {
			t.Fatalf("stderr=%s", errBuf.String())
		}
		if _, err := os.Stat(otherDir); err != nil {
			t.Fatalf("non-Phleet directory was deleted: %v", err)
		}
	})

	t.Run("refuses home directory", func(t *testing.T) {
		r := &mockRunner{}
		a, _, errBuf := newTestApp(t, r)
		if code := a.Run([]string{"uninstall", "--dir", a.HomeDir, "--purge", "-y"}); code != 1 {
			t.Fatalf("expected exit 1, got %d", code)
		}
		if !strings.Contains(errBuf.String(), "refusing to uninstall home directory") {
			t.Fatalf("stderr=%s", errBuf.String())
		}
	})

	t.Run("unrelated ./fleet with generic .env and docker-compose.yml survives --purge -y", func(t *testing.T) {
		r := &mockRunner{}
		a, _, errBuf := newTestApp(t, r)
		unrelatedFleet := filepath.Join(a.Cwd, "fleet")
		if err := os.MkdirAll(unrelatedFleet, 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(unrelatedFleet, ".env"), []byte("COMPOSE_PROJECT_NAME=books\n"), 0o600); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(unrelatedFleet, "docker-compose.yml"), []byte("services:\n  books:\n    image: nginx:alpine\n"), 0o644); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(unrelatedFleet, "notes.txt"), []byte("keep me\n"), 0o644); err != nil {
			t.Fatal(err)
		}

		// Auto-selected via legacy ./fleet/.env resolution without --dir.
		if code := a.Run([]string{"uninstall", "--purge", "-y"}); code != 1 {
			t.Fatalf("expected exit 1, got %d", code)
		}
		if len(r.calls) != 0 {
			t.Fatalf("must make zero Docker calls for unrelated ./fleet, got: %v", r.calls)
		}
		if !strings.Contains(errBuf.String(), "FLEET_BASE_DIR") {
			t.Fatalf("unexpected stderr: %s", errBuf.String())
		}
		for _, f := range []string{".env", "docker-compose.yml", "notes.txt"} {
			if _, err := os.Stat(filepath.Join(unrelatedFleet, f)); err != nil {
				t.Fatalf("unrelated ./fleet/%s was deleted: %v", f, err)
			}
		}
	})

	t.Run("rejects mismatched FLEET_BASE_DIR and non-Phleet compose file", func(t *testing.T) {
		r := &mockRunner{}
		a, _, errBuf := newTestApp(t, r)
		dir := filepath.Join(a.HomeDir, "custom-dir")
		if err := os.MkdirAll(dir, 0o755); err != nil {
			t.Fatal(err)
		}
		// Mismatched FLEET_BASE_DIR pointing elsewhere
		envContent := "FLEET_BASE_DIR=/some/other/dir\nORCHESTRATOR_AUTH_TOKEN=tok\n"
		composeContent := "services:\n  fleet-orchestrator:\n    environment:\n      - Provisioning__BaseDir=${FLEET_BASE_DIR}\n"
		if err := os.WriteFile(filepath.Join(dir, ".env"), []byte(envContent), 0o600); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(dir, "docker-compose.yml"), []byte(composeContent), 0o644); err != nil {
			t.Fatal(err)
		}
		if code := a.Run([]string{"uninstall", "--dir", dir, "--purge", "-y"}); code != 1 {
			t.Fatalf("expected exit 1 for mismatched FLEET_BASE_DIR, got %d", code)
		}
		if len(r.calls) != 0 || !strings.Contains(errBuf.String(), "does not match") {
			t.Fatalf("calls=%v stderr=%s", r.calls, errBuf.String())
		}

		// Matching FLEET_BASE_DIR + token, but unrelated docker-compose.yml
		errBuf.Reset()
		if err := os.WriteFile(filepath.Join(dir, ".env"), []byte("FLEET_BASE_DIR="+dir+"\nORCHESTRATOR_AUTH_TOKEN=tok\n"), 0o600); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(dir, "docker-compose.yml"), []byte("services:\n  books:\n    image: nginx\n"), 0o644); err != nil {
			t.Fatal(err)
		}
		if code := a.Run([]string{"uninstall", "--dir", dir, "--purge", "-y"}); code != 1 {
			t.Fatalf("expected exit 1 for non-Phleet compose file, got %d", code)
		}
		if len(r.calls) != 0 || !strings.Contains(errBuf.String(), "missing fleet-orchestrator") {
			t.Fatalf("calls=%v stderr=%s", r.calls, errBuf.String())
		}
		if _, err := os.Stat(filepath.Join(dir, ".env")); err != nil {
			t.Fatalf("directory was deleted despite validation failure: %v", err)
		}
	})
}

func TestUninstallDefaultRemovesScopedResourcesAndKeepsVolumesAndState(t *testing.T) {
	r := &mockRunner{}
	a, out, errBuf := newTestApp(t, r)
	if code := a.Run([]string{"init", "--no-start"}); code != 0 {
		t.Fatalf("init failed: %s", errBuf.String())
	}
	stateDir := filepath.Join(a.HomeDir, ".phleet")
	r.calls = nil
	r.psIDs = "c1\nc2\nc3\nc4\n"
	r.inspectJSON = fmt.Sprintf(`[
		{
			"Name": "/fleet-cto",
			"Config": {"Labels": {}},
			"Mounts": [
				{"Type": "bind", "Source": %q, "Destination": "/workspace"},
				{"Type": "bind", "Source": %q, "Destination": "/app/appsettings.json"}
			],
			"NetworkSettings": {"Networks": {"fleet-net": {}, "fleet-owned-net": {}, "fleet-preexisting": {}, "user-app-net": {}}}
		},
		{
			"Name": "/fleet-orchestrator",
			"Config": {"Labels": {
				"com.docker.compose.project": "fleet",
				"com.docker.compose.project.working_dir": %q,
				"com.docker.compose.project.config_files": %q
			}},
			"Mounts": [],
			"NetworkSettings": {"Networks": {"fleet-net": {}}}
		},
		{
			"Name": "/fleet-unrelated",
			"Config": {"Labels": {}},
			"Mounts": [{"Type": "bind", "Source": "/srv/unrelated", "Destination": "/workspace"}],
			"NetworkSettings": {"Networks": {"fleet-unrelated-net": {}}}
		},
		{
			"Name": "/other-postgres",
			"Config": {"Labels": {"com.docker.compose.project": "other", "com.docker.compose.project.working_dir": "/srv/other"}},
			"Mounts": [],
			"NetworkSettings": {"Networks": {"other_default": {}}}
		}
	]`,
		filepath.Join(stateDir, "workspaces", "fleet-cto"),
		filepath.Join(stateDir, "workspaces", "fleet-cto", ".generated", "appsettings.json"),
		stateDir,
		filepath.Join(stateDir, "docker-compose.yml"),
	)
	r.networksLS = "bridge\nuser-app-net\nfleet-owned-net\nfleet-preexisting\nfleet-unrelated-net\n"
	r.networkInspects = map[string]string{
		"fleet-owned-net":   `[{"Name":"fleet-owned-net","Labels":{"com.docker.compose.project":"fleet","com.docker.compose.network":"fleet-owned-net"},"Containers":{}}]`,
		"fleet-preexisting": `[{"Name":"fleet-preexisting","Labels":{},"Containers":{}}]`,
	}

	out.Reset()
	errBuf.Reset()
	if code := a.Run([]string{"uninstall"}); code != 0 {
		t.Fatalf("uninstall exited %d\nstdout:\n%s\nstderr:\n%s", code, out.String(), errBuf.String())
	}

	joined := strings.Join(r.calls, "\n")
	stopIdx := strings.Index(joined, "stop fleet-cto")
	rmIdx := strings.Index(joined, "rm fleet-cto")
	downIdx := strings.Index(joined, "compose -p fleet -f docker-compose.yml --env-file .env --profile * down --remove-orphans")
	netRmIdx := strings.Index(joined, "network rm fleet-owned-net")
	if stopIdx < 0 || rmIdx < 0 || downIdx < 0 || netRmIdx < 0 {
		t.Fatalf("missing expected cleanup calls:\n%s", joined)
	}
	if !(stopIdx < rmIdx && rmIdx < downIdx && downIdx < netRmIdx) {
		t.Fatalf("expected agent stop -> agent rm -> compose down -> network rm order, calls:\n%s", joined)
	}
	if strings.Contains(joined, "--volumes") {
		t.Fatalf("default uninstall must NOT pass --volumes:\n%s", joined)
	}
	for _, untouched := range []string{"fleet-unrelated", "other-postgres", "user-app-net", "fleet-unrelated-net", "network rm fleet-preexisting"} {
		if strings.Contains(joined, untouched) {
			t.Fatalf("must not touch unrelated/unlabeled resource %q, calls:\n%s", untouched, joined)
		}
	}
	if _, err := os.Stat(filepath.Join(stateDir, ".env")); err != nil {
		t.Fatalf("default uninstall must keep state dir intact: %v", err)
	}
	stdout := out.String()
	if !strings.Contains(stdout, "Kept:") || !strings.Contains(stdout, stateDir) || !strings.Contains(stdout, "--purge") || !strings.Contains(stdout, "fleet_qdrant_data") {
		t.Fatalf("expected summary of kept volumes, state dir, and qdrant note:\n%s", stdout)
	}
}

func TestUninstallRejectsComposeProjectCollisionBeforeRemovingAnything(t *testing.T) {
	r := &mockRunner{}
	a, _, errBuf := newTestApp(t, r)
	if code := a.Run([]string{"init", "--no-start"}); code != 0 {
		t.Fatalf("init failed: %s", errBuf.String())
	}
	stateDir := filepath.Join(a.HomeDir, ".phleet")
	r.calls = nil
	r.psIDs = "c1\nc2\nc3\n"
	// Same project name "fleet", with our own agent container AND a foreign orphan from /srv/books.
	r.inspectJSON = fmt.Sprintf(`[
		{
			"Name": "/fleet-cto",
			"Config": {"Labels": {}},
			"Mounts": [
				{"Type": "bind", "Source": %q, "Destination": "/workspace"},
				{"Type": "bind", "Source": %q, "Destination": "/app/appsettings.json"}
			],
			"NetworkSettings": {"Networks": {"fleet-net": {}}}
		},
		{
			"Name": "/fleet-orchestrator",
			"Config": {"Labels": {
				"com.docker.compose.project": "fleet",
				"com.docker.compose.project.working_dir": %q,
				"com.docker.compose.project.config_files": %q
			}},
			"Mounts": [],
			"NetworkSettings": {"Networks": {"fleet-net": {}}}
		},
		{
			"Name": "/books-foreign-orphan",
			"Config": {"Labels": {
				"com.docker.compose.project": "fleet",
				"com.docker.compose.project.working_dir": "/srv/books",
				"com.docker.compose.project.config_files": "/srv/books/docker-compose.yml"
			}},
			"Mounts": [],
			"NetworkSettings": {"Networks": {"fleet_default": {}}}
		}
	]`,
		filepath.Join(stateDir, "workspaces", "fleet-cto"),
		filepath.Join(stateDir, "workspaces", "fleet-cto", ".generated", "appsettings.json"),
		stateDir,
		filepath.Join(stateDir, "docker-compose.yml"),
	)

	errBuf.Reset()
	if code := a.Run([]string{"uninstall", "--purge", "-y"}); code != 1 {
		t.Fatalf("expected exit 1 on compose project collision, got %d", code)
	}
	if !strings.Contains(errBuf.String(), "books-foreign-orphan") || !strings.Contains(errBuf.String(), "/srv/books") {
		t.Fatalf("expected collision details in stderr, got: %s", errBuf.String())
	}
	joined := strings.Join(r.calls, "\n")
	for _, destructive := range []string{"stop ", "rm ", " down", "network rm"} {
		if strings.Contains(joined, destructive) {
			t.Fatalf("collision must abort before %q, calls:\n%s", destructive, joined)
		}
	}
	if _, err := os.Stat(filepath.Join(stateDir, ".env")); err != nil {
		t.Fatalf("state dir must remain intact after collision refusal: %v", err)
	}
}

func TestUninstallPurgeConfirmationGuardAndYesFlags(t *testing.T) {
	t.Run("declined or non-interactive input aborts before touching Docker or disk", func(t *testing.T) {
		for _, tc := range []struct {
			name  string
			stdin io.Reader
		}{
			{"explicit no", strings.NewReader("n\n")},
			{"empty enter", strings.NewReader("\n")},
			{"eof", strings.NewReader("")},
			{"nil stdin", nil},
			{"non-matching word", strings.NewReader("yep\n")},
		} {
			t.Run(tc.name, func(t *testing.T) {
				r := &mockRunner{}
				a, out, errBuf := newTestApp(t, r)
				if code := a.Run([]string{"init", "--no-start"}); code != 0 {
					t.Fatalf("init failed: %s", errBuf.String())
				}
				stateDir := filepath.Join(a.HomeDir, ".phleet")
				r.calls = nil
				out.Reset()
				errBuf.Reset()
				a.Stdin = tc.stdin

				if code := a.Run([]string{"uninstall", "--purge"}); code != 1 {
					t.Fatalf("expected exit 1, got %d", code)
				}
				if len(r.calls) != 0 {
					t.Fatalf("aborted purge must make zero Docker calls, got: %v", r.calls)
				}
				if _, err := os.Stat(stateDir); err != nil {
					t.Fatalf("aborted purge must keep state dir: %v", err)
				}
				if !strings.Contains(out.String(), "Continue? [y/N]:") || !strings.Contains(errBuf.String(), "aborted") {
					t.Fatalf("stdout=%q stderr=%q", out.String(), errBuf.String())
				}
			})
		}
	})

	t.Run("interactive yes confirmation purges volumes and state dir", func(t *testing.T) {
		for _, answer := range []string{"y\n", "YES"} {
			r := &mockRunner{}
			a, out, errBuf := newTestApp(t, r)
			if code := a.Run([]string{"init", "--no-start"}); code != 0 {
				t.Fatalf("init failed: %s", errBuf.String())
			}
			stateDir := filepath.Join(a.HomeDir, ".phleet")
			r.calls = nil
			out.Reset()
			errBuf.Reset()
			a.Stdin = strings.NewReader(answer)

			if code := a.Run([]string{"uninstall", "--purge"}); code != 0 {
				t.Fatalf("uninstall --purge (%q) exited %d\nstderr:\n%s", answer, code, errBuf.String())
			}
			joined := strings.Join(r.calls, "\n")
			if !strings.Contains(joined, "compose -p fleet -f docker-compose.yml --env-file .env --profile * down --remove-orphans --volumes") {
				t.Fatalf("expected compose down --volumes, calls:\n%s", joined)
			}
			if _, err := os.Stat(stateDir); !os.IsNotExist(err) {
				t.Fatalf("expected state dir %s to be deleted, stat err=%v", stateDir, err)
			}
		}
	})

	t.Run("--yes and -y skip interactive prompt", func(t *testing.T) {
		for _, flagName := range []string{"--yes", "-y"} {
			r := &mockRunner{}
			a, out, errBuf := newTestApp(t, r)
			if code := a.Run([]string{"init", "--no-start"}); code != 0 {
				t.Fatalf("init failed: %s", errBuf.String())
			}
			stateDir := filepath.Join(a.HomeDir, ".phleet")
			r.calls = nil
			out.Reset()
			errBuf.Reset()
			a.Stdin = nil // proves prompt was skipped

			if code := a.Run([]string{"uninstall", "--purge", flagName}); code != 0 {
				t.Fatalf("uninstall --purge %s exited %d\nstderr:\n%s", flagName, code, errBuf.String())
			}
			if strings.Contains(out.String(), "Continue? [y/N]:") {
				t.Fatalf("%s must skip confirmation prompt, stdout:\n%s", flagName, out.String())
			}
			if _, err := os.Stat(stateDir); !os.IsNotExist(err) {
				t.Fatalf("expected state dir %s to be deleted, stat err=%v", stateDir, err)
			}
		}
	})

	t.Run("failed Docker teardown preserves state dir", func(t *testing.T) {
		r := &mockRunner{failRunContains: "down --remove-orphans --volumes"}
		a, _, errBuf := newTestApp(t, r)
		if code := a.Run([]string{"init", "--no-start"}); code != 0 {
			t.Fatalf("init failed: %s", errBuf.String())
		}
		stateDir := filepath.Join(a.HomeDir, ".phleet")
		errBuf.Reset()

		if code := a.Run([]string{"uninstall", "--purge", "-y"}); code != 1 {
			t.Fatalf("expected exit 1 on failed compose down, got %d", code)
		}
		if _, err := os.Stat(filepath.Join(stateDir, ".env")); err != nil {
			t.Fatalf("state dir must remain intact when Docker teardown fails: %v", err)
		}
	})

	t.Run("unrelated unlabeled fleet_qdrant_data survives purge with no containers after init --no-start", func(t *testing.T) {
		r := &mockRunner{
			volumes:       "fleet_qdrant_data\n",
			volumeInspect: `[{"Name":"fleet_qdrant_data","Labels":{}}]`,
		}
		a, _, errBuf := newTestApp(t, r)
		if code := a.Run([]string{"init", "--no-start"}); code != 0 {
			t.Fatalf("init --no-start failed: %s", errBuf.String())
		}
		stateDir := filepath.Join(a.HomeDir, ".phleet")
		r.calls = nil
		errBuf.Reset()

		if code := a.Run([]string{"uninstall", "--purge", "-y"}); code != 1 {
			t.Fatalf("expected exit 1 when unrelated unlabeled volume exists, got %d", code)
		}
		if !strings.Contains(errBuf.String(), "fleet_qdrant_data") || !strings.Contains(errBuf.String(), "without matching Compose ownership labels") {
			t.Fatalf("unexpected stderr: %s", errBuf.String())
		}
		joined := strings.Join(r.calls, "\n")
		if strings.Contains(joined, "down --remove-orphans --volumes") || strings.Contains(joined, " down") {
			t.Fatalf("must not invoke compose down when volume ownership check fails, calls:\n%s", joined)
		}
		if _, err := os.Stat(filepath.Join(stateDir, ".env")); err != nil {
			t.Fatalf("state dir must remain intact when volume ownership check fails: %v", err)
		}
	})

	t.Run("owned compose-labeled fleet_qdrant_data passes purge check", func(t *testing.T) {
		r := &mockRunner{
			volumes: "fleet_qdrant_data\n",
			volumeInspect: `[{
				"Name": "fleet_qdrant_data",
				"Labels": {
					"com.docker.compose.project": "fleet",
					"com.docker.compose.volume": "qdrant_data"
				}
			}]`,
		}
		a, _, errBuf := newTestApp(t, r)
		if code := a.Run([]string{"init", "--no-start"}); code != 0 {
			t.Fatalf("init --no-start failed: %s", errBuf.String())
		}
		stateDir := filepath.Join(a.HomeDir, ".phleet")
		r.calls = nil
		errBuf.Reset()

		if code := a.Run([]string{"uninstall", "--purge", "-y"}); code != 0 {
			t.Fatalf("expected exit 0 for owned compose volume, got %d\nstderr:\n%s", code, errBuf.String())
		}
		joined := strings.Join(r.calls, "\n")
		inspectIdx := strings.Index(joined, "volume inspect fleet_qdrant_data")
		downIdx := strings.Index(joined, "down --remove-orphans --volumes")
		if inspectIdx < 0 || downIdx < 0 || inspectIdx > downIdx {
			t.Fatalf("expected volume inspect before compose down --volumes, calls:\n%s", joined)
		}
		if _, err := os.Stat(stateDir); !os.IsNotExist(err) {
			t.Fatalf("expected state dir %s to be deleted, stat err=%v", stateDir, err)
		}
	})
}
