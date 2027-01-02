package docker

import (
	"bytes"
	"errors"
	"fmt"
	"io"
	"runtime"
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

func TestCheckPrerequisites(t *testing.T) {
	const (
		infoCmd    = "info --format {{.ServerVersion}}"
		composeCmd = "compose version"
	)
	for _, tt := range []struct {
		name     string
		errs     map[string]error
		wantOK   []string
		wantFail []string
	}{
		{
			name:   "all prerequisites pass",
			wantOK: []string{"Docker CLI & daemon", "Docker Compose v2"},
		},
		{
			name:     "missing docker daemon",
			errs:     map[string]error{infoCmd: errors.New("Cannot connect to the Docker daemon")},
			wantOK:   []string{"Docker Compose v2"},
			wantFail: []string{"Docker CLI & daemon: install Docker and start the Docker daemon"},
		},
		{
			name:     "missing docker compose v2",
			errs:     map[string]error{composeCmd: errors.New("unknown command compose")},
			wantOK:   []string{"Docker CLI & daemon"},
			wantFail: []string{"Docker Compose v2: install Docker Compose v2"},
		},
	} {
		t.Run(tt.name, func(t *testing.T) {
			r := &fakeRunner{errs: tt.errs}
			checks := (&Client{Runner: r}).CheckPrerequisites()
			if len(checks) != 2 {
				t.Fatalf("checks = %+v, want 2", checks)
			}
			for _, check := range checks {
				if check.Err == nil && !contains(tt.wantOK, check.Label) {
					t.Fatalf("unexpected passing check %q", check.Label)
				}
				if check.Err != nil && !hasPrefixItem(tt.wantFail, check.Label+": "+check.Fix) {
					t.Fatalf("unexpected failing check %q: %s", check.Label, check.Fix)
				}
			}
			if len(tt.wantFail) == 0 {
				for _, check := range checks {
					if check.Err != nil {
						t.Fatalf("unexpected failure: %+v", check)
					}
				}
			}
		})
	}
}

func contains(items []string, want string) bool {
	for _, item := range items {
		if item == want {
			return true
		}
	}
	return false
}

func hasPrefixItem(items []string, value string) bool {
	for _, item := range items {
		if strings.HasPrefix(value, item) {
			return true
		}
	}
	return false
}

func TestCheckQdrantUpgradeProbesVolumeWithoutContainer(t *testing.T) {
	const container = `container inspect qdrant --format {{ index .Config.Labels "org.opencontainers.image.version" }}`
	const probe = "run --rm --pull=never --network=none --mount type=volume,source=fleet_qdrant_data,target=/probe,readonly,volume-nocopy --entrypoint /bin/sh qdrant/qdrant:v1.20.0 -c ls -A /probe"
	const listed = "other_volume\nfleet_qdrant_data\n"
	for _, tt := range []struct {
		name    string
		volumes string
		listErr error
		output  string
		err     error
		want    qdrant.ObservationKind
		probed  bool
	}{
		// #704: Docker's "Error: No such volume: fleet_qdrant_data" is never parsed; the listing decides.
		{name: "absent volume", volumes: "other_volume\n", want: qdrant.ObservedFresh},
		{name: "no volumes at all", want: qdrant.ObservedFresh},
		{name: "look-alike names only", volumes: "fleet_qdrant_data_backup\nold_fleet_qdrant_data\r\n", want: qdrant.ObservedFresh},
		{name: "listing fails", listErr: errors.New("Cannot connect to the Docker daemon"), want: qdrant.ObservedVolume},
		{name: "present and empty", volumes: listed, want: qdrant.ObservedFresh, probed: true},
		{name: "present, listed with CRLF", volumes: "fleet_qdrant_data\r\n", want: qdrant.ObservedFresh, probed: true},
		{name: "present with data", volumes: listed, output: "collection\n", want: qdrant.ObservedVolume, probed: true},
		{name: "present with a hidden entry", volumes: listed, output: ".initialized\n", want: qdrant.ObservedVolume, probed: true},
		{name: "present with a whitespace entry", volumes: listed, output: " \n", want: qdrant.ObservedVolume, probed: true},
		{name: "present, probe fails", volumes: listed, err: errors.New("image not available"), want: qdrant.ObservedVolume, probed: true},
	} {
		t.Run(tt.name, func(t *testing.T) {
			r := &fakeRunner{
				outputs: map[string]string{
					"compose -p fleet -f docker-compose.yml --env-file .env config --images qdrant": "qdrant/qdrant:v1.20.0\n",
					"volume ls -q": tt.volumes,
					probe:          tt.output,
				},
				errs: map[string]error{
					container:      errors.New("no such container"),
					"volume ls -q": tt.listErr,
					probe:          tt.err,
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
			want := []string{"compose -p fleet -f docker-compose.yml --env-file .env config --images qdrant", container, "volume ls -q"}
			if tt.probed {
				want = append(want, probe)
			}
			if strings.Join(r.calls, "\n") != strings.Join(want, "\n") {
				t.Fatalf("calls = %q, want %q", r.calls, want)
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

func TestDiscoverUninstallTargetsScopedToInstallation(t *testing.T) {
	t.Run("no containers skips inspect", func(t *testing.T) {
		r := &fakeRunner{outputs: map[string]string{"ps -a -q": ""}}
		c := &Client{Runner: r}
		agents, err := c.DiscoverUninstallTargets("fleet", "/home/user/.phleet", "")
		if err != nil || len(agents) != 0 {
			t.Fatalf("got (%v, %v), want empty", agents, err)
		}
		if strings.Join(r.calls, "\n") != "ps -a -q" {
			t.Fatalf("unexpected calls: %v", r.calls)
		}
	})

	t.Run("matches only this installation agent containers and fleet-* networks", func(t *testing.T) {
		inspectJSON := `[
			{
				"Name": "/fleet-cto",
				"Config": {"Labels": {}},
				"Mounts": [
					{"Type": "bind", "Source": "/home/user/.phleet/workspaces/fleet-cto", "Destination": "/workspace"},
					{"Type": "bind", "Source": "/home/user/.phleet/workspaces/fleet-cto/.generated/appsettings.json", "Destination": "/app/appsettings.json"}
				],
				"NetworkSettings": {"Networks": {"fleet-net": {}, "fleet-extra": {}, "user-db-net": {}, "bridge": {}}}
			},
			{
				"Name": "/fleet-orchestrator",
				"Config": {"Labels": {
					"com.docker.compose.project": "fleet",
					"com.docker.compose.project.working_dir": "/home/user/.phleet",
					"com.docker.compose.project.config_files": "/home/user/.phleet/docker-compose.yml"
				}},
				"Mounts": [
					{"Type": "bind", "Source": "/home/user/.phleet/workspaces/fleet-orchestrator", "Destination": "/workspace"},
					{"Type": "bind", "Source": "/home/user/.phleet/workspaces/fleet-orchestrator/.generated/appsettings.json", "Destination": "/app/appsettings.json"}
				],
				"NetworkSettings": {"Networks": {"fleet-net": {}}}
			},
			{
				"Name": "/fleet-unrelated",
				"Config": {"Labels": {}},
				"Mounts": [
					{"Type": "bind", "Source": "/opt/other-app", "Destination": "/workspace"}
				],
				"NetworkSettings": {"Networks": {"fleet-unrelated-net": {}}}
			},
			{
				"Name": "/fleet-other-install",
				"Config": {"Labels": {}},
				"Mounts": [
					{"Type": "bind", "Source": "/srv/other-phleet/workspaces/fleet-other-install", "Destination": "/workspace"},
					{"Type": "bind", "Source": "/srv/other-phleet/workspaces/fleet-other-install/.generated/appsettings.json", "Destination": "/app/appsettings.json"}
				],
				"NetworkSettings": {"Networks": {"fleet-net": {}}}
			},
			{
				"Name": "/fleet-partial-mount",
				"Config": {"Labels": {}},
				"Mounts": [
					{"Type": "bind", "Source": "/home/user/.phleet/workspaces/fleet-partial-mount", "Destination": "/workspace"}
				],
				"NetworkSettings": {"Networks": {"fleet-net": {}}}
			},
			{
				"Name": "/fleet-win",
				"Config": {"Labels": {}},
				"Mounts": [
					{"Type": "bind", "Source": "/host_mnt/c/Users/dev/.phleet/workspaces/fleet-win", "Destination": "/workspace"},
					{"Type": "bind", "Source": "/host_mnt/c/Users/dev/.phleet/workspaces/fleet-win/.generated/appsettings.json", "Destination": "/app/appsettings.json"}
				],
				"NetworkSettings": {"Networks": {"fleet-net": {}}}
			}
		]`
		r := &fakeRunner{
			outputs: map[string]string{
				"ps -a -q":                  "c1\nc2\nc3\nc4\nc5\nc6\n",
				"inspect c1 c2 c3 c4 c5 c6": inspectJSON,
			},
		}
		c := &Client{Runner: r}
		agents, err := c.DiscoverUninstallTargets("fleet", "/home/user/.phleet", `C:\Users\dev\.phleet`)
		if err != nil {
			t.Fatal(err)
		}
		if len(agents) != 2 {
			t.Fatalf("expected 2 agents, got %+v", agents)
		}
		if agents[0].Name != "fleet-cto" || strings.Join(agents[0].Networks, ",") != "fleet-extra,fleet-net" {
			t.Fatalf("unexpected first agent: %+v", agents[0])
		}
		if agents[1].Name != "fleet-win" || strings.Join(agents[1].Networks, ",") != "fleet-net" {
			t.Fatalf("unexpected second agent: %+v", agents[1])
		}
	})

	t.Run("rejects compose project collision from another working directory including foreign orphan", func(t *testing.T) {
		for _, tc := range []struct {
			name        string
			inspectJSON string
			wantErr     string
		}{
			{
				name: "foreign orphan in another working_dir",
				inspectJSON: `[{
					"Name": "/books-orphan",
					"Config": {"Labels": {
						"com.docker.compose.project": "fleet",
						"com.docker.compose.project.working_dir": "/srv/books",
						"com.docker.compose.project.config_files": "/srv/books/docker-compose.yml"
					}},
					"Mounts": [],
					"NetworkSettings": {"Networks": {}}
				}]`,
				wantErr: `also used by container "books-orphan" from "/srv/books"`,
			},
			{
				name: "same project with missing working_dir label",
				inspectJSON: `[{
					"Name": "/mystery-svc",
					"Config": {"Labels": {"com.docker.compose.project": "fleet"}},
					"Mounts": [],
					"NetworkSettings": {"Networks": {}}
				}]`,
				wantErr: `no working_dir label`,
			},
			{
				name: "same working_dir but foreign config_files",
				inspectJSON: `[{
					"Name": "/foreign-cfg",
					"Config": {"Labels": {
						"com.docker.compose.project": "fleet",
						"com.docker.compose.project.working_dir": "/home/user/.phleet",
						"com.docker.compose.project.config_files": "/srv/books/docker-compose.yml"
					}},
					"Mounts": [],
					"NetworkSettings": {"Networks": {}}
				}]`,
				wantErr: `config file "/srv/books/docker-compose.yml"`,
			},
		} {
			t.Run(tc.name, func(t *testing.T) {
				r := &fakeRunner{
					outputs: map[string]string{
						"ps -a -q":   "c1\n",
						"inspect c1": tc.inspectJSON,
					},
				}
				c := &Client{Runner: r}
				_, err := c.DiscoverUninstallTargets("fleet", "/home/user/.phleet", "/home/user/.phleet")
				if err == nil || !strings.Contains(err.Error(), tc.wantErr) {
					t.Fatalf("err = %v, want substring %q", err, tc.wantErr)
				}
			})
		}
	})
}

func TestRemoveUnusedAgentNetworksSafetyBoundaries(t *testing.T) {
	r := &fakeRunner{
		outputs: map[string]string{
			"network ls --format {{.Name}}":       "bridge\nuser-db-net\nfleet-owned-compose\nfleet-owned-install\nfleet-unlabeled\nfleet-busy\nfleet-foreign\nfleet-other-install\nfleet-unrelated\n",
			"network inspect fleet-owned-compose": `[{"Name":"fleet-owned-compose","Labels":{"com.docker.compose.project":"fleet","com.docker.compose.network":"fleet-owned-compose"},"Containers":{}}]`,
			"network inspect fleet-owned-install": `[{"Name":"fleet-owned-install","Labels":{"phleet.state_dir":"/home/user/.phleet"},"Containers":{}}]`,
			"network inspect fleet-unlabeled":     `[{"Name":"fleet-unlabeled","Labels":{},"Containers":{}}]`,
			"network inspect fleet-busy":          `[{"Name":"fleet-busy","Labels":{"com.docker.compose.project":"fleet"},"Containers":{"abc":{"Name":"other-app"}}}]`,
			"network inspect fleet-foreign":       `[{"Name":"fleet-foreign","Labels":{"com.docker.compose.project":"other"},"Containers":{}}]`,
			"network inspect fleet-other-install": `[{"Name":"fleet-other-install","Labels":{"phleet.state_dir":"/srv/other/.phleet"},"Containers":{}}]`,
		},
	}
	var out bytes.Buffer
	c := &Client{Runner: r, Stdout: &out, Stderr: &out}

	removed, err := c.RemoveUnusedAgentNetworks("fleet", "/home/user/.phleet", "/home/user/.phleet", []string{
		"fleet-net",           // already removed by compose down
		"fleet-owned-compose", // labeled for this compose project & unused -> remove
		"fleet-owned-install", // labeled for this installation & unused -> remove
		"fleet-unlabeled",     // pre-existing unlabeled fleet-* network -> preserve!
		"fleet-busy",          // owned but still has attached container -> preserve
		"fleet-foreign",       // owned by another compose project -> preserve
		"fleet-other-install", // owned by another phleet installation -> preserve
		"user-db-net",         // non-fleet network -> never inspect or remove
		"bridge",              // default network -> never inspect or remove
	})
	if err != nil {
		t.Fatal(err)
	}
	if strings.Join(removed, ",") != "fleet-owned-compose,fleet-owned-install" {
		t.Fatalf("removed = %v, want [fleet-owned-compose fleet-owned-install]", removed)
	}
	joined := strings.Join(r.calls, "\n")
	for _, wantRm := range []string{"fleet-owned-compose", "fleet-owned-install"} {
		if !strings.Contains(joined, "network rm "+wantRm) {
			t.Fatalf("expected %s to be removed, calls:\n%s", wantRm, joined)
		}
	}
	for _, untouched := range []string{"fleet-net", "fleet-unlabeled", "fleet-busy", "fleet-foreign", "fleet-other-install", "fleet-unrelated", "user-db-net", "bridge"} {
		if strings.Contains(joined, "network rm "+untouched) {
			t.Fatalf("must not remove %s, calls:\n%s", untouched, joined)
		}
	}
}

func TestVerifyPurgeVolumesOwnership(t *testing.T) {
	const cfgCmd = "compose -p fleet -f docker-compose.yml --env-file .env --profile * config --volumes"

	t.Run("no matching volumes skips inspect", func(t *testing.T) {
		r := &fakeRunner{
			outputs: map[string]string{
				cfgCmd:         "qdrant_data\nfleet_mysql_data\n",
				"volume ls -q": "other_app_data\n",
			},
		}
		c := &Client{Runner: r}
		if err := c.VerifyPurgeVolumesOwnership("/home/user/.phleet", "fleet"); err != nil {
			t.Fatal(err)
		}
		if strings.Contains(strings.Join(r.calls, "\n"), "volume inspect") {
			t.Fatalf("should not inspect when no target volumes exist, calls: %v", r.calls)
		}
	})

	t.Run("accepts volumes with matching compose project and volume labels", func(t *testing.T) {
		r := &fakeRunner{
			outputs: map[string]string{
				cfgCmd:         "qdrant_data\nfleet_mysql_data\n",
				"volume ls -q": "other_app_data\nfleet_qdrant_data\n",
				"volume inspect fleet_qdrant_data": `[{
					"Name": "fleet_qdrant_data",
					"Labels": {
						"com.docker.compose.project": "fleet",
						"com.docker.compose.volume": "qdrant_data"
					}
				}]`,
			},
		}
		c := &Client{Runner: r}
		if err := c.VerifyPurgeVolumesOwnership("/home/user/.phleet", "fleet"); err != nil {
			t.Fatal(err)
		}
	})

	for _, tc := range []struct {
		name        string
		inspectJSON string
		listErr     error
		wantErr     string
	}{
		{
			name:        "rejects unlabeled volume",
			inspectJSON: `[{"Name":"fleet_qdrant_data","Labels":{}}]`,
			wantErr:     "without matching Compose ownership labels",
		},
		{
			name:        "rejects volume missing compose volume label",
			inspectJSON: `[{"Name":"fleet_qdrant_data","Labels":{"com.docker.compose.project":"fleet"}}]`,
			wantErr:     "without matching Compose ownership labels",
		},
		{
			name:        "rejects volume owned by another compose project",
			inspectJSON: `[{"Name":"fleet_qdrant_data","Labels":{"com.docker.compose.project":"other","com.docker.compose.volume":"qdrant_data"}}]`,
			wantErr:     `owned by Compose project "other"`,
		},
		{
			name:        "rejects volume with mismatched compose volume key",
			inspectJSON: `[{"Name":"fleet_qdrant_data","Labels":{"com.docker.compose.project":"fleet","com.docker.compose.volume":"something_else"}}]`,
			wantErr:     `volume "something_else"`,
		},
		{
			name:    "fails closed when volume listing fails",
			listErr: errors.New("daemon unavailable"),
			wantErr: "listing Docker volumes",
		},
	} {
		t.Run(tc.name, func(t *testing.T) {
			r := &fakeRunner{
				outputs: map[string]string{
					cfgCmd:                             "qdrant_data\n",
					"volume ls -q":                     "fleet_qdrant_data\n",
					"volume inspect fleet_qdrant_data": tc.inspectJSON,
				},
				errs: map[string]error{
					"volume ls -q": tc.listErr,
				},
			}
			c := &Client{Runner: r}
			err := c.VerifyPurgeVolumesOwnership("/home/user/.phleet", "fleet")
			if err == nil || !strings.Contains(err.Error(), tc.wantErr) {
				t.Fatalf("err = %v, want substring %q", err, tc.wantErr)
			}
		})
	}
}

// dfRunner answers the disk probe: df output per cached image, everything else as Docker does for
// an image it does not have. A pull makes the dashboard image available unless pullErr is set.
type dfRunner struct {
	images  string
	cached  map[string]string
	pulled  string
	pullErr error
	runErr  error
	calls   []string
}

func (r *dfRunner) Output(_ string, args ...string) (string, error) {
	cmd := strings.Join(args, " ")
	r.calls = append(r.calls, cmd)
	switch {
	case strings.HasSuffix(cmd, "config --images"):
		return r.images, nil
	case args[0] == "pull":
		if r.pullErr == nil {
			r.cached = map[string]string{args[1]: r.pulled}
		}
		return "", r.pullErr
	case strings.HasPrefix(cmd, "run --rm --pull=never --network=none --entrypoint df ") && strings.HasSuffix(cmd, " -Pk /"):
		if r.runErr != nil {
			return "", r.runErr
		}
		if out, ok := r.cached[args[len(args)-3]]; ok {
			return out, nil
		}
		return "", errors.New("docker run: No such image")
	}
	return "", errors.New("unexpected command: " + cmd)
}

func (r *dfRunner) Run(string, io.Writer, io.Writer, ...string) error { return nil }
func (r *dfRunner) RunInteractive(string, ...string) error            { return nil }

func dfOutput(freeBytes uint64) string {
	return fmt.Sprintf("Filesystem           1024-blocks    Used Available Capacity Mounted on\noverlay               61202244 1000 %d   2%% /\n", freeBytes/1024)
}

func TestCheckDiskSpace(t *testing.T) {
	const (
		gib       = uint64(1) << 30
		dashboard = "ghcr.io/anurmatov/phleet-dashboard:v0.1.0"
		images    = "mysql:8.0\n" + dashboard + "\nqdrant/qdrant:v1.20.0\n"
		prune     = "docker builder prune -af && docker image prune -af"
	)
	hostFree := func(free uint64) func(string) (string, error) {
		return func(string) (string, error) { return dfOutput(free), nil }
	}
	noSpace := errors.New("docker: write /var/lib/docker/tmp/x: no space left on device")
	for _, tt := range []struct {
		name     string
		runner   *dfRunner
		hostDF   func(string) (string, error)
		wantErr  []string
		wantWarn []string
		wantPull bool
	}{
		{name: "healthy", runner: &dfRunner{images: images, cached: map[string]string{"mysql:8.0": dfOutput(5 * gib)}}},
		{name: "low warns", runner: &dfRunner{images: images, cached: map[string]string{"mysql:8.0": dfOutput(2 * gib)}},
			wantWarn: []string{"Docker storage is low on space (2.0 GiB free)", prune, "Docker VM disk limit"}},
		{name: "just under low", runner: &dfRunner{images: images, cached: map[string]string{"mysql:8.0": dfOutput(5*gib - 1024)}},
			wantWarn: []string{"4.9 GiB free"}},
		{name: "critical refuses", runner: &dfRunner{images: images, cached: map[string]string{"mysql:8.0": dfOutput(2*gib - 1024)}},
			wantErr: []string{"Docker storage is nearly full (1.9 GiB free", prune, "Docker VM disk limit"}},
		{name: "nothing cached pulls the dashboard", runner: &dfRunner{images: images, pulled: dfOutput(gib)},
			wantErr: []string{"1.0 GiB free"}, wantPull: true},
		{name: "pull hits a full disk", runner: &dfRunner{images: images, pullErr: noSpace},
			wantErr: []string{"0.0 GiB free"}, wantPull: true},
		{name: "container start hits a full disk", runner: &dfRunner{images: images, runErr: noSpace},
			wantErr: []string{"0.0 GiB free"}},
		{name: "Docker unreadable falls back to the host", runner: &dfRunner{images: images, pullErr: errors.New("registry down")},
			hostDF: hostFree(gib), wantErr: []string{"the disk that holds /state is nearly full (1.0 GiB free"}, wantPull: true},
		{name: "Docker answer wins over the host", runner: &dfRunner{images: images, cached: map[string]string{"mysql:8.0": dfOutput(50 * gib)}},
			hostDF: hostFree(gib)},
		{name: "nothing readable continues", runner: &dfRunner{images: images, pulled: "df: not supported"},
			hostDF: func(string) (string, error) { return "", errors.New("df not found") }, wantPull: true},
		{name: "no host df continues", runner: &dfRunner{images: "fleet:dashboard\n"}},
	} {
		t.Run(tt.name, func(t *testing.T) {
			var out, warn bytes.Buffer
			c := &Client{Runner: tt.runner, Stdout: &out, Stderr: &warn, HostDF: tt.hostDF}
			err := c.CheckDiskSpace("/state", "fleet", nil)
			if (err != nil) != (len(tt.wantErr) > 0) {
				t.Fatalf("error = %v, want %q", err, tt.wantErr)
			}
			for _, want := range tt.wantErr {
				if !strings.Contains(err.Error(), want) {
					t.Fatalf("error %q lacks %q", err, want)
				}
			}
			if (warn.Len() > 0) != (len(tt.wantWarn) > 0) {
				t.Fatalf("warning = %q, want %q", warn.String(), tt.wantWarn)
			}
			for _, want := range tt.wantWarn {
				if !strings.Contains(warn.String(), want) {
					t.Fatalf("warning %q lacks %q", warn.String(), want)
				}
			}
			var pulls []string
			for _, call := range tt.runner.calls {
				if strings.HasPrefix(call, "pull ") {
					pulls = append(pulls, call)
				}
			}
			if tt.wantPull != (len(pulls) == 1 && pulls[0] == "pull "+dashboard) || (!tt.wantPull && len(pulls) > 0) {
				t.Fatalf("pulls = %q, want the dashboard pulled: %v", pulls, tt.wantPull)
			}
		})
	}
}

// Following the usual advice would delete images that can no longer be pulled.
func TestCheckDiskSpaceNeverSuggestsPruningWithdrawnImages(t *testing.T) {
	r := &dfRunner{images: "minio/minio\nmysql:8.0\n", cached: map[string]string{"mysql:8.0": dfOutput(1 << 30)}}
	err := (&Client{Runner: r}).CheckDiskSpace("/state", "fleet", nil)
	if err == nil || !strings.Contains(err.Error(), "docker builder prune -af") || strings.Contains(err.Error(), "image prune") {
		t.Fatalf("unexpected advice: %v", err)
	}
}

func TestAvailableBytes(t *testing.T) {
	for _, tt := range []struct {
		name, df string
		want     uint64
		ok       bool
	}{
		{"coreutils", "Filesystem     1024-blocks      Used Available Capacity Mounted on\n/dev/sda1        100000 60000 40000      60% /\n", 40000 * 1024, true},
		{"macOS with spaces", "Filesystem   1024-blocks Used Available Capacity Mounted on\n//u@host/My Share 100 90 10 90% /Volumes/My 5% Disk\n", 10 * 1024, true},
		{"full", "Filesystem 1024-blocks Used Available Capacity Mounted on\noverlay 100 100 0 100% /\n", 0, true},
		{"no capacity", "Filesystem 1024-blocks Used Available Capacity Mounted on\nnone 0 0 0 - /\n", 0, false},
		{"not a number", "x y -5 101% /\n", 0, false},
		{"empty", "", 0, false},
	} {
		got, ok := availableBytes(tt.df)
		if ok != tt.ok || (ok && got != tt.want) {
			t.Fatalf("%s: got %d %v, want %d %v", tt.name, got, ok, tt.want, tt.ok)
		}
	}
	if runtime.GOOS != "windows" {
		df, err := HostDF(t.TempDir())
		if err != nil {
			t.Fatal(err)
		}
		if _, ok := availableBytes(df); !ok {
			t.Fatalf("cannot read this host's df output:\n%s", df)
		}
	}
}
