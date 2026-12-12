package docker

import (
	"bytes"
	"errors"
	"io"
	"strings"
	"testing"

	"github.com/anurmatov/phleet/cli/internal/qdrant"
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

func TestCheckQdrantUpgradeProbesVolumeWithoutContainer(t *testing.T) {
	const container = `container inspect qdrant --format {{ index .Config.Labels "org.opencontainers.image.version" }}`
	const probe = "run --rm --pull=never --network=none --mount type=volume,source=fleet_qdrant_data,target=/probe,readonly,volume-nocopy --entrypoint /bin/sh qdrant/qdrant:v1.20.0 -c ls -A /probe"
	for _, tt := range []struct {
		name       string
		inspectErr error
		output     string
		err        error
		want       qdrant.ObservationKind
	}{
		{name: "empty", want: qdrant.ObservedFresh},
		{name: "hidden entry", output: ".initialized\n", want: qdrant.ObservedVolume},
		{name: "whitespace entry", output: " \n", want: qdrant.ObservedVolume},
		{name: "probe failure", err: errors.New("image not available"), want: qdrant.ObservedVolume},
		{name: "absent volume", inspectErr: errors.New("docker volume inspect fleet_qdrant_data: Error response from daemon: get fleet_qdrant_data: No such volume"), want: qdrant.ObservedFresh},
		{name: "inspection timeout", inspectErr: errors.New("docker volume inspect fleet_qdrant_data: context deadline exceeded"), want: qdrant.ObservedVolume},
	} {
		t.Run(tt.name, func(t *testing.T) {
			r := &fakeRunner{
				outputs: map[string]string{
					"compose -p fleet -f docker-compose.yml --env-file .env config --images qdrant": "qdrant/qdrant:v1.20.0\n",
					probe: tt.output,
				},
				errs: map[string]error{
					container:                          errors.New("no such container"),
					"volume inspect fleet_qdrant_data": tt.inspectErr,
					probe:                              tt.err,
				},
			}
			c := &Client{Runner: r}
			if got := c.ObserveQdrant("fleet", "v1.20.0"); got.Kind != tt.want {
				t.Fatalf("observation = %v, want %v", got, tt.want)
			}
			r.calls = nil
			err := c.CheckQdrantUpgrade("/tmp/state", "fleet", nil)
			if tt.want == qdrant.ObservedFresh {
				if err != nil {
					t.Fatal(err)
				}
			} else if err == nil || !strings.Contains(err.Error(), "storage exists") {
				t.Fatalf("expected unverified storage refusal, got %v", err)
			}
			if tt.inspectErr != nil {
				if len(r.calls) != 3 || r.calls[2] != "volume inspect fleet_qdrant_data" {
					t.Fatalf("expected no probe after an inspection error, got %q", r.calls)
				}
			} else if len(r.calls) != 4 || r.calls[3] != probe {
				t.Fatalf("expected read-only, no-pull probe after inspections, got %q", r.calls)
			}
		})
	}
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

type portRunner struct {
	out  string
	err  error
	args []string
}

func (r *portRunner) Output(_ string, args ...string) (string, error) {
	r.args = args
	return r.out, r.err
}
func (r *portRunner) Run(string, io.Writer, io.Writer, ...string) error { return nil }
func (r *portRunner) RunInteractive(string, ...string) error            { return nil }

func TestPublishedLoopbackPort(t *testing.T) {
	cases := []struct {
		name, out string
		err       error
		want      string
	}{
		{"wildcard ipv4 and ipv6", "0.0.0.0:4700\n[::]:4700\n", nil, "4700"},
		{"loopback only", "127.0.0.1:3600\n", nil, "3600"},
		{"ipv6 wildcard only", "[::]:3700\n", nil, "3700"},
		{"not running", "", errors.New("exit status 1"), ""},
		{"not published", "\n", nil, ""},
		{"another address only", "192.0.2.10:3600\n", nil, ""},
		{"port zero", "0.0.0.0:0\n", nil, ""},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			r := &portRunner{out: tc.out, err: tc.err}
			c := &Client{Runner: r}
			got, err := c.PublishedLoopbackPort("/state", "fleet", "fleet-dashboard", "80")
			if got != tc.want || (tc.want == "") != (err != nil) {
				t.Fatalf("got (%q, %v), want %q", got, err, tc.want)
			}
			if !strings.HasSuffix(strings.Join(r.args, " "), "compose -p fleet -f docker-compose.yml --env-file .env port fleet-dashboard 80") {
				t.Fatalf("unexpected docker args: %v", r.args)
			}
		})
	}
}
