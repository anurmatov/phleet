package docker

import (
	"bytes"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"strconv"
	"strings"
	"time"

	"github.com/anurmatov/phleet/cli/internal/envfile"
	"github.com/anurmatov/phleet/cli/internal/qdrant"
)

// CleanEnv removes deployment/secret overrides from the inherited environment so
// Docker Compose always reads the deployment's .env file as single source of truth.
func CleanEnv(environ []string) []string {
	strippedPrefixes := []string{
		"FLEET_",
		"TELEGRAM_",
		"GITHUB_APP_",
		"MYSQL_",
		"RABBITMQ_",
		"ORCHESTRATOR_",
		"COMMS_",
		"MINIO_",
		"PHLEET_",
		"COMPOSE_PROFILES=",
		"COMPOSE_PROJECT_NAME=",
		"AUTHTOKENREFRESH__",
		"WHISPER_",
		"USAGE_",
		"ZAI_",
		"CODEX_OSS_",
	}
	out := make([]string, 0, len(environ))
	for _, kv := range environ {
		drop := false
		for _, prefix := range strippedPrefixes {
			if strings.HasPrefix(kv, prefix) {
				drop = true
				break
			}
		}
		if !drop {
			out = append(out, kv)
		}
	}
	return out
}

// Runner executes Docker commands. Abstracted so unit tests can mock Docker calls.
type Runner interface {
	Output(dir string, args ...string) (string, error)
	Run(dir string, stdout, stderr io.Writer, args ...string) error
	RunInteractive(dir string, args ...string) error
}

// ExecRunner invokes the real `docker` binary with an isolated environment.
type ExecRunner struct {
	Binary string
}

func (r ExecRunner) bin() string {
	if r.Binary != "" {
		return r.Binary
	}
	return "docker"
}

func (r ExecRunner) cmd(dir string, args ...string) *exec.Cmd {
	c := exec.Command(r.bin(), args...)
	if dir != "" {
		c.Dir = dir
	}
	c.Env = CleanEnv(os.Environ())
	return c
}

func (r ExecRunner) Output(dir string, args ...string) (string, error) {
	var stdout, stderr bytes.Buffer
	c := r.cmd(dir, args...)
	c.Stdout = &stdout
	c.Stderr = &stderr
	if err := c.Run(); err != nil {
		msg := strings.TrimSpace(stderr.String())
		if msg == "" {
			msg = err.Error()
		}
		return stdout.String(), fmt.Errorf("docker %s: %s", strings.Join(args, " "), msg)
	}
	return stdout.String(), nil
}

func (r ExecRunner) Run(dir string, stdout, stderr io.Writer, args ...string) error {
	c := r.cmd(dir, args...)
	c.Stdout = stdout
	c.Stderr = stderr
	return c.Run()
}

func (r ExecRunner) RunInteractive(dir string, args ...string) error {
	c := r.cmd(dir, args...)
	c.Stdin = os.Stdin
	c.Stdout = os.Stdout
	c.Stderr = os.Stderr
	return c.Run()
}

// Client wraps common Fleet Docker and Compose operations.
type Client struct {
	Runner Runner
	Stdout io.Writer
	Stderr io.Writer
}

// CheckAvailable verifies Docker daemon and Docker Compose v2 are reachable.
func (c *Client) CheckAvailable() error {
	if _, err := c.Runner.Output("", "info", "--format", "{{.ServerVersion}}"); err != nil {
		return fmt.Errorf("docker daemon is not reachable (is Docker running?): %w", err)
	}
	if _, err := c.Runner.Output("", "compose", "version"); err != nil {
		return fmt.Errorf("docker compose v2 plugin is required: %w", err)
	}
	return nil
}

func (c *Client) composeBaseArgs(project string, profileArgs []string) []string {
	args := []string{"compose", "-p", project, "-f", "docker-compose.yml", "--env-file", ".env"}
	args = append(args, profileArgs...)
	return args
}

// ComposeOutput runs a `docker compose` subcommand and returns stdout.
func (c *Client) ComposeOutput(stateDir, project string, profileArgs []string, subArgs ...string) (string, error) {
	args := append(c.composeBaseArgs(project, profileArgs), subArgs...)
	return c.Runner.Output(stateDir, args...)
}

// PublishedLoopbackPort is the host port where the project's running service publishes
// containerPort, reachable on this host's loopback (a 127.0.0.1 or wildcard binding). An error
// means the service is not running, does not publish the port, or publishes it only on another
// address: then no local port belongs to this deployment's service.
func (c *Client) PublishedLoopbackPort(stateDir, project, service, containerPort string) (string, error) {
	out, err := c.ComposeOutput(stateDir, project, nil, "port", service, containerPort)
	if err != nil {
		return "", fmt.Errorf("%s is not running: %w", service, err)
	}
	for _, line := range strings.Split(out, "\n") {
		host, port, splitErr := net.SplitHostPort(strings.TrimSpace(line))
		if splitErr != nil {
			continue
		}
		if n, convErr := strconv.Atoi(port); convErr != nil || n <= 0 || n > 65535 {
			continue
		}
		switch host {
		case "127.0.0.1", "0.0.0.0", "::":
			return port, nil
		}
	}
	return "", fmt.Errorf("%s does not publish port %s on this host's loopback", service, containerPort)
}

// ComposeRun runs a `docker compose` subcommand streaming stdout/stderr.
func (c *Client) ComposeRun(stateDir, project string, profileArgs []string, subArgs ...string) error {
	args := append(c.composeBaseArgs(project, profileArgs), subArgs...)
	return c.Runner.Run(stateDir, c.Stdout, c.Stderr, args...)
}

// RemoveInactiveServices stops and removes only services excluded by the selected
// profiles. Compose rm without -v keeps every volume.
func (c *Client) RemoveInactiveServices(stateDir, project string, profileArgs []string) error {
	allProfiles := []string{"--profile", "*"}
	all, err := c.ComposeOutput(stateDir, project, allProfiles, "config", "--services")
	if err != nil {
		return err
	}
	active, err := c.ComposeOutput(stateDir, project, profileArgs, "config", "--services")
	if err != nil {
		return err
	}
	enabled := make(map[string]bool)
	for _, service := range strings.Fields(active) {
		enabled[service] = true
	}
	remove := []string{"rm", "-s", "-f", "--"}
	for _, service := range strings.Fields(all) {
		if !enabled[service] {
			remove = append(remove, service)
		}
	}
	if len(remove) == 4 {
		return nil
	}
	return c.ComposeRun(stateDir, project, allProfiles, remove...)
}

// ObserveQdrant checks for a running/stopped container or volume with unknown contents.
func (c *Client) ObserveQdrant(project, target string) qdrant.Observation {
	out, err := c.Runner.Output("", "container", "inspect", "qdrant",
		"--format", `{{ index .Config.Labels "org.opencontainers.image.version" }}`)
	if err == nil {
		return qdrant.Observation{
			Kind:           qdrant.ObservedContainer,
			RunningVersion: strings.TrimSpace(out),
		}
	}
	volume := project + "_qdrant_data"
	// Listed, not inspected: Docker words a missing volume differently across versions
	// ("Error: No such volume: <name>"), so only a successful listing without it proves it absent.
	// A listing that fails is unknown storage.
	names, err := c.Runner.Output("", "volume", "ls", "-q")
	if err != nil {
		return qdrant.Observation{Kind: qdrant.ObservedVolume}
	}
	if !hasLine(names, volume) {
		return qdrant.Observation{Kind: qdrant.ObservedFresh}
	}
	// Compose can create the volume before starting Qdrant. Probe with the
	// cached target image, without starting Qdrant or copying image data in.
	if target != "" {
		out, err := c.Runner.Output("", "run", "--rm", "--pull=never", "--network=none",
			"--mount", "type=volume,source="+volume+",target=/probe,readonly,volume-nocopy",
			"--entrypoint", "/bin/sh", "qdrant/qdrant:"+target, "-c", "ls -A /probe")
		if err == nil && out == "" {
			return qdrant.Observation{Kind: qdrant.ObservedFresh}
		}
	}
	return qdrant.Observation{Kind: qdrant.ObservedVolume}
}

// hasLine reports whether out, one name per line, lists name exactly.
func hasLine(out, name string) bool {
	for _, line := range strings.Split(out, "\n") {
		if strings.TrimSpace(strings.TrimRight(line, "\r")) == name {
			return true
		}
	}
	return false
}

// CheckQdrantUpgrade asks Compose what Qdrant release it will start and checks
// it against the observed host state before stopping or starting containers.
func (c *Client) CheckQdrantUpgrade(stateDir, project string, profileArgs []string) error {
	imgOut, _ := c.ComposeOutput(stateDir, project, profileArgs, "config", "--images", "qdrant")
	target := qdrant.ParseTargetFromImages(imgOut)
	obs := c.ObserveQdrant(project, target)
	dec, ok := qdrant.Decide(obs, target)
	if ok {
		return nil
	}
	return fmt.Errorf("%s", qdrant.RefusalMessage(dec, obs, target, project))
}

// PullMissingImages pulls every image required by Compose + agentImage that is not
// already present locally, before stopping the running stack.
func (c *Client) PullMissingImages(stateDir, project string, profileArgs []string, agentImage string) error {
	out, err := c.ComposeOutput(stateDir, project, profileArgs, "config", "--images")
	if err != nil {
		return fmt.Errorf("resolving compose images: %w", err)
	}
	seen := make(map[string]bool)
	var images []string
	add := func(img string) {
		img = strings.TrimSpace(img)
		if img != "" && !seen[img] {
			seen[img] = true
			images = append(images, img)
		}
	}
	add(agentImage)
	for _, line := range strings.Split(out, "\n") {
		add(line)
	}
	for _, img := range images {
		if _, err := c.Runner.Output("", "image", "inspect", img); err == nil {
			continue
		}
		fmt.Fprintf(c.Stdout, "  Pulling %s...\n", img)
		if err := c.Runner.Run("", c.Stdout, c.Stderr, "pull", img); err != nil {
			return fmt.Errorf("pulling image %s: %w", img, err)
		}
	}
	return nil
}

// RecordShareStore returns FLEET_SHARE_STORE from env, recording it once when absent:
// "minio" when <project>_minio_data already exists in Docker, otherwise "seaweedfs".
// Fails closed if Docker cannot list volumes or if a recorded value is invalid.
func (c *Client) RecordShareStore(env *envfile.File, project string) (string, error) {
	if env.Has("FLEET_SHARE_STORE") {
		store := strings.TrimSpace(env.Unquoted("FLEET_SHARE_STORE"))
		if store == "seaweedfs" || store == "minio" {
			return store, nil
		}
		return "", fmt.Errorf("invalid FLEET_SHARE_STORE=%s; expected seaweedfs or minio", store)
	}
	out, err := c.Runner.Output("", "volume", "ls", "-q")
	if err != nil {
		return "", fmt.Errorf("Docker could not list volumes, so whether %s_minio_data holds MinIO share data is unknown (FLEET_SHARE_STORE was not recorded): %w", project, err)
	}
	wantVol := project + "_minio_data"
	store := "seaweedfs"
	for _, line := range strings.Split(out, "\n") {
		if strings.TrimSpace(strings.TrimRight(line, "\r")) == wantVol {
			store = "minio"
			break
		}
	}
	if err := env.Set("FLEET_SHARE_STORE", store); err != nil {
		return "", err
	}
	return store, nil
}

// VerifyMinioImagesPresent ensures both withdrawn minio/* images still exist locally
// on hosts pinned to FLEET_SHARE_STORE=minio before stopping any container.
func (c *Client) VerifyMinioImagesPresent() error {
	for _, img := range []string{"minio/minio", "minio/mc"} {
		if _, err := c.Runner.Output("", "image", "inspect", img); err != nil {
			return fmt.Errorf("FLEET_SHARE_STORE=minio requires local image %s (no longer published upstream)", img)
		}
	}
	return nil
}

// WaitHealthy polls a container's health status until healthy or timeout expires.
func (c *Client) WaitHealthy(container string, timeout time.Duration) error {
	deadline := time.Now().Add(timeout)
	for {
		out, err := c.Runner.Output("", "inspect", "--format", "{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}", container)
		if err == nil {
			status := strings.TrimSpace(out)
			if status == "healthy" || status == "running" {
				return nil
			}
		}
		if time.Now().After(deadline) {
			return fmt.Errorf("timed out waiting for %s to become healthy", container)
		}
		time.Sleep(2 * time.Second)
	}
}
