package docker

import (
	"bytes"
	"errors"
	"io"
	"strings"
	"testing"
)

func TestCleanEnvStripsDeploymentOverrides(t *testing.T) {
	in := []string{
		"PATH=/usr/bin:/bin",
		"HOME=/home/user",
		"DOCKER_HOST=unix:///var/run/docker.sock",
		"FLEET_QDRANT_VERSION=v1.99.0",
		"FLEET_QDRANT_API_KEY=secret",
		"FLEET_QDRANT_URL=http://evil",
		"FLEET_TEMPORAL_BEARER_TOKEN=secret",
		"FLEET_COMMS_JOURNAL_READ_ALL_SUBJECTS=all",
		"FLEET_DURABLE_DELEGATION_ENABLED=true",
		"ORCHESTRATOR_AUTH_TOKEN=stale",
		"COMPOSE_PROFILES=secrets",
		"TELEGRAM_CTO_BOT_TOKEN=123",
	}
	got := CleanEnv(in)
	joined := strings.Join(got, "\n")
	for _, keep := range []string{"PATH=/usr/bin:/bin", "HOME=/home/user", "DOCKER_HOST=unix:///var/run/docker.sock"} {
		if !strings.Contains(joined, keep) {
			t.Fatalf("expected %q to be preserved", keep)
		}
	}
	for _, drop := range []string{"FLEET_", "ORCHESTRATOR_", "COMPOSE_PROFILES", "TELEGRAM_"} {
		if strings.Contains(joined, drop) {
			t.Fatalf("expected prefix %q to be stripped, got:\n%s", drop, joined)
		}
	}
}

type fakeRunner struct {
	calls   []string
	outputs map[string]string
	errs    map[string]error
}

func (f *fakeRunner) Output(_ string, args ...string) (string, error) {
	key := strings.Join(args, " ")
	f.calls = append(f.calls, key)
	return f.outputs[key], f.errs[key]
}

func (f *fakeRunner) Run(_ string, _, _ io.Writer, args ...string) error {
	key := strings.Join(args, " ")
	f.calls = append(f.calls, key)
	return f.errs[key]
}

func (f *fakeRunner) RunInteractive(_ string, args ...string) error {
	f.calls = append(f.calls, strings.Join(args, " "))
	return nil
}

func TestPullMissingImagesSkipsCachedAndPullsMissing(t *testing.T) {
	r := &fakeRunner{
		outputs: map[string]string{
			"compose -p fleet -f docker-compose.yml --env-file .env config --images": "ghcr.io/anurmatov/phleet-orchestrator:v0.1.0\nqdrant/qdrant:v1.20.0\n",
		},
		errs: map[string]error{
			"image inspect ghcr.io/anurmatov/phleet-agent:v0.1.0":        errors.New("not found"),
			"image inspect ghcr.io/anurmatov/phleet-orchestrator:v0.1.0": errors.New("not found"),
			// qdrant is already cached (nil error on inspect)
		},
	}
	var out bytes.Buffer
	c := &Client{Runner: r, Stdout: &out, Stderr: &out}
	if err := c.PullMissingImages("/tmp/state", "fleet", nil, "ghcr.io/anurmatov/phleet-agent:v0.1.0"); err != nil {
		t.Fatal(err)
	}
	joined := strings.Join(r.calls, "\n")
	if !strings.Contains(joined, "pull ghcr.io/anurmatov/phleet-agent:v0.1.0") {
		t.Fatalf("expected agent pull, calls:\n%s", joined)
	}
	if !strings.Contains(joined, "pull ghcr.io/anurmatov/phleet-orchestrator:v0.1.0") {
		t.Fatalf("expected orchestrator pull, calls:\n%s", joined)
	}
	if strings.Contains(joined, "pull qdrant/qdrant:v1.20.0") {
		t.Fatalf("should not pull cached qdrant image, calls:\n%s", joined)
	}
}
