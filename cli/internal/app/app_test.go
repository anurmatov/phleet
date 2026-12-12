package app

import (
	"bytes"
	"errors"
	"io"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/anurmatov/phleet/cli/internal/docker"
)

type mockRunner struct {
	calls     []string
	failPull  string
	qdrantVer string
	hasQdrant bool
	volumes   string
	volErr    error
	hasMinio  bool
}

func (m *mockRunner) Output(_ string, args ...string) (string, error) {
	cmd := strings.Join(args, " ")
	m.calls = append(m.calls, cmd)
	switch {
	case strings.HasPrefix(cmd, "info "):
		return "27.0.0", nil
	case cmd == "compose version":
		return "Docker Compose version v2.29.0", nil
	case cmd == "volume ls -q":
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
	case strings.HasPrefix(cmd, "volume inspect "):
		return "", errors.New("no such volume")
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

func (m *mockRunner) Run(_ string, _, _ io.Writer, args ...string) error {
	cmd := strings.Join(args, " ")
	m.calls = append(m.calls, cmd)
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
		Version: "v0.1.0",
		Docker:  &docker.Client{Runner: r, Stdout: &out, Stderr: &errBuf},
		Stdout:  &out,
		Stderr:  &errBuf,
		Cwd:     cwd,
		HomeDir: home,
		LatestRelease: func() (string, error) {
			return "v0.1.0", nil
		},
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
	if !strings.Contains(joined, "--profile share-seaweedfs --profile comms run --rm fleet-comms-ops conversations migrate") {
		t.Fatalf("expected comms migration with share-seaweedfs + comms profiles, calls:\n%s", joined)
	}
	if !strings.Contains(joined, "--profile share-seaweedfs --profile comms up -d --pull never") {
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
	downIdx := strings.Index(joined, " down")
	if pullIdx < 0 || downIdx < 0 || pullIdx > downIdx {
		t.Fatalf("expected pull before down, calls:\n%s", joined)
	}
}

func TestUpgradeRefusesUnsafeQdrantJumpBeforeStoppingStack(t *testing.T) {
	r := &mockRunner{}
	a, _, errBuf := newTestApp(t, r)
	if code := a.Run([]string{"init", "--version", "v0.1.0"}); code != 0 {
		t.Fatalf("init failed: %d", code)
	}

	r.calls = nil
	r.hasQdrant = true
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
