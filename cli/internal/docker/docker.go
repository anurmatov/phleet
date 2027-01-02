package docker

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"path"
	"path/filepath"
	"sort"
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
	// HostDF returns `df -Pk` output for a path on this machine; nil means it cannot be read.
	HostDF func(path string) (string, error)
}

// Prerequisite is one pre-install dependency check.
type Prerequisite struct {
	Label string
	Err   error
	Fix   string
}

// CheckPrerequisites checks the host prerequisites needed before phleet init
// can write state files or start containers. It does not touch the filesystem.
func (c *Client) CheckPrerequisites() []Prerequisite {
	checks := make([]Prerequisite, 0, 2)
	if _, err := c.Runner.Output("", "info", "--format", "{{.ServerVersion}}"); err != nil {
		checks = append(checks, Prerequisite{
			Label: "Docker CLI & daemon",
			Err:   err,
			Fix:   "install Docker and start the Docker daemon, then run `phleet doctor --pre-install` again",
		})
	} else {
		checks = append(checks, Prerequisite{Label: "Docker CLI & daemon"})
	}
	if _, err := c.Runner.Output("", "compose", "version"); err != nil {
		checks = append(checks, Prerequisite{
			Label: "Docker Compose v2",
			Err:   err,
			Fix:   "install Docker Compose v2 (the `docker compose` plugin), then run `phleet doctor --pre-install` again",
		})
	} else {
		checks = append(checks, Prerequisite{Label: "Docker Compose v2"})
	}
	return checks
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

const (
	criticalFreeBytes = 2 << 30
	lowFreeBytes      = 5 << 30
)

// CheckDiskSpace refuses to continue when Docker's storage is nearly full and warns when it is low:
// on a full disk MySQL crash-loops and the dashboard shows only an unrelated sign-in error.
// Best effort: free space that cannot be read stops nothing.
func (c *Client) CheckDiskSpace(stateDir, project string, profileArgs []string) error {
	out, _ := c.ComposeOutput(stateDir, project, profileArgs, "config", "--images")
	images := strings.Fields(out)

	where := "Docker storage"
	free, ok := c.dockerFreeBytes(images)
	if !ok && c.HostDF != nil {
		where = "the disk that holds " + stateDir
		if df, err := c.HostDF(stateDir); err == nil {
			free, ok = availableBytes(df)
		}
	}
	if !ok || free >= lowFreeBytes {
		return nil
	}

	cleanup := "docker builder prune -af && docker image prune -af"
	for _, img := range images {
		// Withdrawn upstream: once pruned they cannot be pulled again (VerifyMinioImagesPresent).
		if strings.HasPrefix(img, "minio/") {
			cleanup = "docker builder prune -af"
		}
	}
	// Rounded down, so a refusal never reads as "2.0 GiB free".
	left := fmt.Sprintf("%.1f GiB free", float64(free*10>>30)/10)
	advice := fmt.Sprintf("Free space with `%s`, or increase the Docker VM disk limit", cleanup)
	if free < criticalFreeBytes {
		return fmt.Errorf("%s is nearly full (%s, at least 2 GiB needed). %s, then run `phleet init` again", where, left, advice)
	}
	fmt.Fprintf(c.Stderr, "Warning: %s is low on space (%s). %s.\n", where, left, advice)
	return nil
}

// dockerFreeBytes reads the free space of Docker's own storage, which on Docker Desktop or Colima is a
// VM disk this machine cannot see. It asks from inside a container of an image the stack needs anyway:
// one already present, otherwise the dashboard, the smallest.
func (c *Client) dockerFreeBytes(images []string) (uint64, bool) {
	dashboard := ""
	for _, img := range images {
		if free, ok := c.probeFreeBytes(img); ok {
			return free, true
		}
		if strings.Contains(img, "/phleet-dashboard:") {
			dashboard = img
		}
	}
	if dashboard == "" {
		return 0, false
	}
	fmt.Fprintf(c.Stdout, "  Pulling %s...\n", dashboard)
	if _, err := c.Runner.Output("", "pull", dashboard); err != nil {
		return 0, isNoSpace(err)
	}
	return c.probeFreeBytes(dashboard)
}

func (c *Client) probeFreeBytes(image string) (uint64, bool) {
	out, err := c.Runner.Output("", "run", "--rm", "--pull=never", "--network=none", "--entrypoint", "df", image, "-Pk", "/")
	if err != nil {
		return 0, isNoSpace(err)
	}
	return availableBytes(out)
}

// isNoSpace reports whether Docker itself failed on a full disk, which is an answer: nothing is free.
func isNoSpace(err error) bool {
	return strings.Contains(strings.ToLower(err.Error()), "no space left on device")
}

// availableBytes reads the Available column of `df -Pk` for one path: the number before Capacity, the
// first percentage. Counting from the left would break on a filesystem name with a space.
func availableBytes(df string) (uint64, bool) {
	lines := strings.Split(strings.TrimSpace(df), "\n")
	fields := strings.Fields(lines[len(lines)-1])
	for i := 1; i < len(fields); i++ {
		if strings.HasSuffix(fields[i], "%") {
			kib, err := strconv.ParseUint(fields[i-1], 10, 53)
			return kib * 1024, err == nil
		}
	}
	return 0, false
}

// HostDF is the production Client.HostDF.
func HostDF(path string) (string, error) {
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	out, err := exec.CommandContext(ctx, "df", "-Pk", path).Output()
	return string(out), err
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

// AgentContainer describes a provisioned agent container owned by a Phleet installation.
type AgentContainer struct {
	Name     string
	Networks []string
}

type containerInspect struct {
	Name   string `json:"Name"`
	Config struct {
		Labels map[string]string `json:"Labels"`
	} `json:"Config"`
	Mounts []struct {
		Type        string `json:"Type"`
		Source      string `json:"Source"`
		Destination string `json:"Destination"`
	} `json:"Mounts"`
	NetworkSettings struct {
		Networks map[string]any `json:"Networks"`
	} `json:"NetworkSettings"`
}

type networkInspect struct {
	Name       string            `json:"Name"`
	Labels     map[string]string `json:"Labels"`
	Containers map[string]any    `json:"Containers"`
}

type volumeInspect struct {
	Name   string            `json:"Name"`
	Labels map[string]string `json:"Labels"`
}

// DiscoverUninstallTargets inspects host containers once to:
//  1. Reject any Compose project collision where a container labeled
//     com.docker.compose.project=<project> originates from another working
//     directory or config file (including foreign orphan containers).
//  2. Return non-Compose provisioned agent containers whose workspace and
//     generated appsettings bind mounts belong to this installation.
//
// Unrelated containers (even those named fleet-*) are never matched.
func (c *Client) DiscoverUninstallTargets(project, stateDir, baseDir string) ([]AgentContainer, error) {
	out, err := c.Runner.Output("", "ps", "-a", "-q")
	if err != nil {
		return nil, err
	}
	ids := strings.Fields(out)
	if len(ids) == 0 {
		return nil, nil
	}

	inspectArgs := append([]string{"inspect"}, ids...)
	raw, err := c.Runner.Output("", inspectArgs...)
	if err != nil {
		return nil, err
	}
	var inspected []containerInspect
	if err := json.Unmarshal([]byte(raw), &inspected); err != nil {
		return nil, fmt.Errorf("parsing docker inspect output: %w", err)
	}

	roots := candidateBaseRoots(stateDir, baseDir)
	var found []AgentContainer
	for _, ci := range inspected {
		name := strings.TrimPrefix(strings.TrimSpace(ci.Name), "/")
		if name == "" {
			continue
		}
		if composeProj := strings.TrimSpace(ci.Config.Labels["com.docker.compose.project"]); composeProj != "" {
			if composeProj == project {
				if err := verifyComposeContainerOwnership(project, name, ci.Config.Labels, stateDir, roots); err != nil {
					return nil, err
				}
			}
			continue
		}
		if !isInstallationAgentContainer(name, ci.Mounts, roots) {
			continue
		}
		var nets []string
		for netName := range ci.NetworkSettings.Networks {
			if strings.HasPrefix(netName, "fleet-") {
				nets = append(nets, netName)
			}
		}
		sort.Strings(nets)
		found = append(found, AgentContainer{
			Name:     name,
			Networks: nets,
		})
	}
	sort.Slice(found, func(i, j int) bool { return found[i].Name < found[j].Name })
	return found, nil
}

func verifyComposeContainerOwnership(project, containerName string, labels map[string]string, stateDir string, roots []string) error {
	workDir := strings.TrimSpace(labels["com.docker.compose.project.working_dir"])
	if workDir == "" {
		return fmt.Errorf("compose project %q is used by container %q with no working_dir label; refusing to uninstall to avoid removing another project's containers", project, containerName)
	}
	if !matchesAnyRoot(workDir, roots) {
		return fmt.Errorf("compose project %q is also used by container %q from %q (expected %q); refusing to uninstall to avoid removing another project's containers", project, containerName, workDir, stateDir)
	}
	if configFiles := strings.TrimSpace(labels["com.docker.compose.project.config_files"]); configFiles != "" {
		for _, cf := range strings.Split(configFiles, ",") {
			cf = strings.TrimSpace(cf)
			if cf == "" {
				continue
			}
			if !matchesAnyRoot(path.Dir(cleanDockerPath(cf)), roots) {
				return fmt.Errorf("compose project %q is also used by container %q with config file %q (expected under %q); refusing to uninstall to avoid removing another project's containers", project, containerName, cf, stateDir)
			}
		}
	}
	return nil
}

// RemoveContainers stops and removes the named containers.
func (c *Client) RemoveContainers(names []string) error {
	if len(names) == 0 {
		return nil
	}
	stopArgs := append([]string{"stop"}, names...)
	if err := c.Runner.Run("", c.Stdout, c.Stderr, stopArgs...); err != nil {
		return err
	}
	rmArgs := append([]string{"rm"}, names...)
	return c.Runner.Run("", c.Stdout, c.Stderr, rmArgs...)
}

// VerifyPurgeVolumesOwnership checks every existing Docker volume targeted by
// `docker compose --profile * down --volumes` and refuses purge if any existing
// volume lacks matching Compose project and volume labels.
func (c *Client) VerifyPurgeVolumesOwnership(stateDir, project string) error {
	out, err := c.ComposeOutput(stateDir, project, []string{"--profile", "*"}, "config", "--volumes")
	if err != nil {
		return fmt.Errorf("resolving compose volumes: %w", err)
	}
	expectedKeys := make(map[string]string)
	var declaredNames []string
	for _, line := range strings.Split(out, "\n") {
		key := strings.TrimSpace(strings.TrimRight(line, "\r"))
		if key == "" {
			continue
		}
		volName := project + "_" + key
		if _, exists := expectedKeys[volName]; !exists {
			expectedKeys[volName] = key
			declaredNames = append(declaredNames, volName)
		}
	}
	if len(declaredNames) == 0 {
		return nil
	}
	sort.Strings(declaredNames)

	listed, err := c.Runner.Output("", "volume", "ls", "-q")
	if err != nil {
		return fmt.Errorf("listing Docker volumes: %w", err)
	}
	var existing []string
	for _, volName := range declaredNames {
		if hasLine(listed, volName) {
			existing = append(existing, volName)
		}
	}
	if len(existing) == 0 {
		return nil
	}

	inspectArgs := append([]string{"volume", "inspect"}, existing...)
	raw, err := c.Runner.Output("", inspectArgs...)
	if err != nil {
		return fmt.Errorf("inspecting Docker volumes: %w", err)
	}
	var inspected []volumeInspect
	if err := json.Unmarshal([]byte(raw), &inspected); err != nil {
		return fmt.Errorf("parsing docker volume inspect output: %w", err)
	}
	byName := make(map[string]volumeInspect, len(inspected))
	for _, vi := range inspected {
		byName[vi.Name] = vi
	}

	for _, volName := range existing {
		vi, ok := byName[volName]
		if !ok {
			return fmt.Errorf("volume %q could not be verified by docker volume inspect; refusing to purge", volName)
		}
		wantKey := expectedKeys[volName]
		gotProj := strings.TrimSpace(vi.Labels["com.docker.compose.project"])
		gotKey := strings.TrimSpace(vi.Labels["com.docker.compose.volume"])
		if gotProj == "" || gotKey == "" {
			return fmt.Errorf("volume %q exists without matching Compose ownership labels (com.docker.compose.project=%q, com.docker.compose.volume=%q); refusing to purge to avoid deleting unrelated data", volName, gotProj, gotKey)
		}
		if gotProj != project || gotKey != wantKey {
			return fmt.Errorf("volume %q is owned by Compose project %q (volume %q), not %q (%q); refusing to purge to avoid deleting unrelated data", volName, gotProj, gotKey, project, wantKey)
		}
	}
	return nil
}

// RemoveUnusedAgentNetworks removes fleet-* networks from candidates only when
// they still exist after Compose teardown, carry positive label evidence that
// this installation created them, and have no attached containers. Pre-existing
// unlabeled fleet-* networks are preserved.
func (c *Client) RemoveUnusedAgentNetworks(project, stateDir, baseDir string, candidates []string) ([]string, error) {
	seen := make(map[string]bool)
	var unique []string
	for _, n := range candidates {
		n = strings.TrimSpace(n)
		if !strings.HasPrefix(n, "fleet-") || seen[n] {
			continue
		}
		seen[n] = true
		unique = append(unique, n)
	}
	if len(unique) == 0 {
		return nil, nil
	}
	sort.Strings(unique)

	listed, err := c.Runner.Output("", "network", "ls", "--format", "{{.Name}}")
	if err != nil {
		return nil, err
	}

	roots := candidateBaseRoots(stateDir, baseDir)
	var removed []string
	for _, netName := range unique {
		if !hasLine(listed, netName) {
			continue
		}
		raw, err := c.Runner.Output("", "network", "inspect", netName)
		if err != nil {
			return removed, err
		}
		var inspected []networkInspect
		if err := json.Unmarshal([]byte(raw), &inspected); err != nil {
			return removed, fmt.Errorf("parsing docker network inspect for %s: %w", netName, err)
		}
		if len(inspected) == 0 {
			continue
		}
		ni := inspected[0]
		if !isOwnedNetwork(ni.Labels, project, roots) {
			continue
		}
		if len(ni.Containers) > 0 {
			continue
		}
		if err := c.Runner.Run("", c.Stdout, c.Stderr, "network", "rm", netName); err != nil {
			return removed, err
		}
		removed = append(removed, netName)
	}
	return removed, nil
}

func isOwnedNetwork(labels map[string]string, project string, roots []string) bool {
	if len(labels) == 0 {
		return false
	}
	if owner := strings.TrimSpace(labels["com.docker.compose.project"]); owner != "" {
		if owner != project {
			return false
		}
		if wd := strings.TrimSpace(labels["com.docker.compose.project.working_dir"]); wd != "" && !matchesAnyRoot(wd, roots) {
			return false
		}
		return true
	}
	if dir := strings.TrimSpace(labels["phleet.state_dir"]); dir != "" {
		return matchesAnyRoot(dir, roots)
	}
	return false
}

func matchesAnyRoot(candidate string, roots []string) bool {
	c := cleanDockerPath(candidate)
	if c == "" {
		return false
	}
	for _, r := range roots {
		if c == r {
			return true
		}
	}
	if resolved, err := filepath.EvalSymlinks(candidate); err == nil {
		rc := cleanDockerPath(resolved)
		for _, r := range roots {
			if rc == r {
				return true
			}
		}
	}
	return false
}

func cleanDockerPath(p string) string {
	p = strings.TrimSpace(p)
	if p == "" {
		return ""
	}
	p = strings.ReplaceAll(p, "\\", "/")
	return path.Clean(p)
}

func candidateBaseRoots(stateDir, baseDir string) []string {
	seen := make(map[string]bool)
	var roots []string
	add := func(raw string) {
		c := cleanDockerPath(raw)
		if c == "" || c == "/" || c == "." {
			return
		}
		// Reject bare Windows drive root like "C:/" or "C:".
		if len(c) <= 3 && len(c) >= 2 && c[1] == ':' {
			return
		}
		if !seen[c] {
			seen[c] = true
			roots = append(roots, c)
		}
		// Docker Desktop on Windows may report host bind paths under /host_mnt/<drive>/...
		// or /run/desktop/mnt/host/<drive>/...
		if len(c) > 3 && c[1] == ':' && c[2] == '/' {
			drive := strings.ToLower(c[:1])
			rest := c[3:]
			for _, prefix := range []string{"/host_mnt/" + drive + "/", "/run/desktop/mnt/host/" + drive + "/"} {
				alt := prefix + rest
				if !seen[alt] {
					seen[alt] = true
					roots = append(roots, alt)
				}
			}
		}
	}
	addWithSymlink := func(p string) {
		if strings.TrimSpace(p) == "" {
			return
		}
		add(p)
		if resolved, err := filepath.EvalSymlinks(p); err == nil {
			add(resolved)
		}
	}
	addWithSymlink(stateDir)
	addWithSymlink(baseDir)
	return roots
}

func isInstallationAgentContainer(name string, mounts []struct {
	Type        string `json:"Type"`
	Source      string `json:"Source"`
	Destination string `json:"Destination"`
}, roots []string) bool {
	for _, root := range roots {
		wantWorkspace := root + "/workspaces/" + name
		wantAppSettings := wantWorkspace + "/.generated/appsettings.json"
		var hasWorkspace, hasAppSettings bool
		for _, m := range mounts {
			if m.Type != "bind" {
				continue
			}
			src := cleanDockerPath(m.Source)
			switch m.Destination {
			case "/workspace":
				if src == wantWorkspace {
					hasWorkspace = true
				}
			case "/app/appsettings.json":
				if src == wantAppSettings {
					hasAppSettings = true
				}
			}
		}
		if hasWorkspace && hasAppSettings {
			return true
		}
	}
	return false
}
