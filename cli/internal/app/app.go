package app

import (
	"bufio"
	"errors"
	"flag"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"

	"github.com/anurmatov/phleet"
	"github.com/anurmatov/phleet/cli/internal/auth"
	"github.com/anurmatov/phleet/cli/internal/browser"
	"github.com/anurmatov/phleet/cli/internal/creds"
	"github.com/anurmatov/phleet/cli/internal/docker"
	"github.com/anurmatov/phleet/cli/internal/envfile"
	"github.com/anurmatov/phleet/cli/internal/profiles"
	"github.com/anurmatov/phleet/cli/internal/release"
	"github.com/anurmatov/phleet/cli/internal/state"
)

// App holds injectable dependencies so every command can be unit-tested without real Docker or network.
type App struct {
	Version        string
	Docker         *docker.Client
	Stdin          io.Reader
	Stdout         io.Writer
	Stderr         io.Writer
	Cwd            string
	HomeDir        string
	EnvPhleetDir   string
	OrchestratorIP string // default "http://127.0.0.1:3600"
	CanOpenBrowser func() bool
	OpenBrowser    func(url string) error
	WaitDashboard  func(url string, timeout time.Duration) error
}

// NewDefault constructs a production App wired to os.Stdout/os.Stderr and the real Docker CLI.
func NewDefault(version string) *App {
	cwd, _ := os.Getwd()
	home, _ := os.UserHomeDir()
	return &App{
		Version: version,
		Docker: &docker.Client{
			Runner: docker.ExecRunner{},
			Stdout: os.Stdout,
			Stderr: os.Stderr,
			HostDF: docker.HostDF,
		},
		Stdin:          os.Stdin,
		Stdout:         os.Stdout,
		Stderr:         os.Stderr,
		Cwd:            cwd,
		HomeDir:        home,
		EnvPhleetDir:   os.Getenv("PHLEET_DIR"),
		OrchestratorIP: "http://127.0.0.1:3600",
		CanOpenBrowser: browser.CanOpenHost,
		OpenBrowser:    browser.Open,
		WaitDashboard:  waitForDashboard,
	}
}

// Run dispatches CLI arguments and returns a process exit code.
func (a *App) Run(args []string) int {
	if len(args) == 0 {
		a.printUsage()
		return 0
	}
	cmd := args[0]
	rest := args[1:]

	var err error
	switch cmd {
	case "-h", "--help", "help":
		a.printUsage()
		return 0
	case "version", "--version", "-v":
		fmt.Fprintf(a.Stdout, "phleet %s\n", a.Version)
		return 0
	case "license":
		_, err = io.WriteString(a.Stdout, phleet.License)
	case "init":
		err = a.cmdInit(rest)
	case "open":
		err = a.cmdOpen(rest)
	case "auth":
		err = a.cmdAuth(rest)
	case "up":
		err = a.cmdUp(rest)
	case "down":
		err = a.cmdDown(rest)
	case "uninstall":
		err = a.cmdUninstall(rest)
	case "status":
		err = a.cmdStatus(rest)
	case "doctor":
		err = a.cmdDoctor(rest)
	case "enable":
		err = a.cmdToggleProfile(rest, true)
	case "disable":
		err = a.cmdToggleProfile(rest, false)
	case "upgrade":
		err = a.cmdUpgrade(rest)
	default:
		fmt.Fprintf(a.Stderr, "Unknown command: %s\n\n", cmd)
		a.printUsage()
		return 2
	}

	if err != nil {
		fmt.Fprintf(a.Stderr, "Error: %v\n", err)
		return 1
	}
	return 0
}

func (a *App) printUsage() {
	fmt.Fprint(a.Stdout, `phleet — Multi-agent AI platform CLI

Usage:
  phleet init [--dir PATH] [--version vX.Y.Z] [--build] [--source DIR] [--no-start] [--no-open]
  phleet open [--dir PATH] [--no-signin]
  phleet auth <claude|codex|gemini|status> [--from-host] [--dir PATH]
  phleet up [--dir PATH]
  phleet down [--dir PATH]
  phleet uninstall [--dir PATH] [--purge] [--yes|-y]
  phleet status [--dir PATH]
  phleet doctor [--dir PATH] [--pre-install]
  phleet enable <profile> [--dir PATH]
  phleet disable <profile> [--dir PATH]
  phleet upgrade [vX.Y.Z] [--build] [--source DIR] [--dir PATH] [--skip-restart]
  phleet version
  phleet license

Profiles:
  comms (default ON), comms-media, telegram (default ON for new installs), voice, browser, temporal-ui

State directory:
  Uses --dir, then $PHLEET_DIR, then ./fleet (if ./fleet/.env exists), else ~/.phleet.
`)
}

func (a *App) resolveTag(explicit string, build bool) (string, error) {
	tag := strings.TrimSpace(explicit)
	if build {
		if tag != "" {
			return "", fmt.Errorf("--version cannot be combined with --build")
		}
		return "", nil
	}
	if tag == "" {
		tag = a.Version
	}
	if !release.ValidTag(tag) {
		return "", fmt.Errorf("no matching release assets for tag %q; install the release's phleet binary or use --build", tag)
	}
	if tag != a.Version {
		return "", fmt.Errorf("phleet %s cannot deploy %s with its embedded assets; install the %s phleet binary first", a.Version, tag, tag)
	}
	return tag, nil
}

func (a *App) cmdInit(args []string) error {
	fs := flag.NewFlagSet("init", flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	verFlag := fs.String("version", "", "Release tag to deploy (e.g. v0.1.0)")
	buildFlag := fs.Bool("build", false, "Build images from local checkout instead of pulling GHCR images")
	sourceFlag := fs.String("source", ".", "Source checkout directory when --build is set")
	noStart := fs.Bool("no-start", false, "Generate state directory and .env without starting containers")
	noOpen := fs.Bool("no-open", false, "Do not automatically open the dashboard in a browser after startup")
	if err := fs.Parse(args); err != nil {
		return err
	}

	if !a.printPrerequisiteChecks(false) {
		return fmt.Errorf("Docker prerequisites are not met; fix the failures above and run `phleet init` again")
	}

	stateDir, err := state.ResolveDir(*dirFlag, a.EnvPhleetDir, a.Cwd, a.HomeDir)
	if err != nil {
		return err
	}
	envPath := filepath.Join(stateDir, ".env")
	_, statErr := os.Stat(envPath)
	isFresh := os.IsNotExist(statErr)

	tag, err := a.resolveTag(*verFlag, *buildFlag)
	if err != nil {
		return err
	}

	env, err := envfile.Load(envPath)
	if err != nil {
		return err
	}
	if err := state.ApplyInitEnvironment(env, isFresh, os.LookupEnv); err != nil {
		return err
	}
	if key := os.Getenv("PHLEET_SETUP_KEY"); key != "" && env.Unquoted("ORCHESTRATOR_AUTH_TOKEN") != key {
		fmt.Fprintln(a.Stderr, "Note: PHLEET_SETUP_KEY is used only on a fresh install; the sign-in token in .env was not changed.")
	}
	if err := state.BootstrapEnv(env, stateDir, isFresh); err != nil {
		return err
	}
	// Nothing is written until every value above was accepted.
	if err := os.MkdirAll(stateDir, 0o755); err != nil {
		return err
	}
	if tag != "" {
		_ = env.Set("PHLEET_VERSION", tag)
	}
	if *buildFlag {
		_ = env.Set("PHLEET_BUILD_MODE", "true")
	}
	if err := env.Save(envPath); err != nil {
		return err
	}

	profs, err := profiles.Resolve(env)
	if err != nil {
		return err
	}
	if err := state.Materialize(stateDir, tag, *buildFlag); err != nil {
		return err
	}

	fmt.Fprintf(a.Stdout, "Initialized Phleet state in %s\n", stateDir)
	if *noStart {
		return nil
	}
	project := state.ProjectName(env)
	profs, err = a.prepareShareStore(env, envPath, project)
	if err != nil {
		return err
	}
	profileArgs := profiles.ComposeArgs(profs)

	if err := a.Docker.CheckQdrantUpgrade(stateDir, project, profileArgs); err != nil {
		return err
	}
	if err := a.Docker.CheckDiskSpace(stateDir, project, profileArgs); err != nil {
		return err
	}

	if *buildFlag {
		if err := a.buildLocalImages(*sourceFlag, profs); err != nil {
			return err
		}
	}

	agentImg := state.AgentImageRef(tag, *buildFlag)
	if err := a.Docker.PullMissingImages(stateDir, project, profileArgs, agentImg); err != nil {
		return err
	}

	if err := a.bringUp(stateDir, project, env, profs); err != nil {
		return err
	}

	opened := openNone
	if !*noOpen {
		opened = a.tryAutoOpenDashboard(stateDir, project, env)
	}
	a.printWelcomeSummary(env, stateDir, opened)
	return nil
}

func (a *App) cmdOpen(args []string) error {
	fs := flag.NewFlagSet("open", flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	noSignIn := fs.Bool("no-signin", false, "Open the dashboard URL without creating a one-time sign-in link")
	if err := fs.Parse(args); err != nil {
		return err
	}
	stateDir, env, _, err := a.loadInitialized(*dirFlag)
	if err != nil {
		return err
	}
	project := state.ProjectName(env)
	if !a.canOpenBrowser() {
		baseURL, _ := a.dashboardURL(stateDir, project, env, false)
		fmt.Fprintf(a.Stdout, "Dashboard: %s\n", baseURL)
		fmt.Fprintf(a.Stdout, "Cannot open a browser in this session (SSH or headless). Open %s in your browser and sign in with ORCHESTRATOR_AUTH_TOKEN from %s/.env.\n", baseURL, stateDir)
		return nil
	}

	targetURL, signedIn := a.dashboardURL(stateDir, project, env, !*noSignIn)
	baseURL := strings.SplitN(targetURL, "/#", 2)[0]
	if err := a.openBrowser(targetURL); err != nil {
		return fmt.Errorf("could not open browser (%w) — open %s manually", err, baseURL)
	}
	if signedIn {
		fmt.Fprintf(a.Stdout, "Opened %s in your browser (signed in automatically).\n", baseURL)
	} else {
		fmt.Fprintf(a.Stdout, "Opened %s in your browser.\n", baseURL)
	}
	return nil
}

func (a *App) cmdUp(args []string) error {
	fs := flag.NewFlagSet("up", flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	if err := fs.Parse(args); err != nil {
		return err
	}
	stateDir, env, profs, err := a.loadInitialized(*dirFlag)
	if err != nil {
		return err
	}
	if err := a.Docker.CheckAvailable(); err != nil {
		return err
	}
	project := state.ProjectName(env)
	profs, err = a.prepareShareStore(env, filepath.Join(stateDir, ".env"), project)
	if err != nil {
		return err
	}
	profileArgs := profiles.ComposeArgs(profs)
	if err := a.Docker.CheckQdrantUpgrade(stateDir, project, profileArgs); err != nil {
		return err
	}
	buildMode := strings.EqualFold(env.Unquoted("PHLEET_BUILD_MODE"), "true")
	agentImg := state.AgentImageRef(env.Unquoted("PHLEET_VERSION"), buildMode)
	if err := a.Docker.PullMissingImages(stateDir, project, profileArgs, agentImg); err != nil {
		return err
	}
	if err := a.bringUp(stateDir, project, env, profs); err != nil {
		return err
	}
	fmt.Fprintf(a.Stdout, "Phleet stack is up. Dashboard: http://localhost:%s\n", dashboardPort(env))
	return nil
}

func (a *App) cmdDown(args []string) error {
	fs := flag.NewFlagSet("down", flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	if err := fs.Parse(args); err != nil {
		return err
	}
	stateDir, env, _, err := a.loadInitialized(*dirFlag)
	if err != nil {
		return err
	}
	// Keep the stopped Qdrant container as evidence of the volume's last writer.
	return a.Docker.ComposeRun(stateDir, state.ProjectName(env), []string{"--profile", "*"}, "stop")
}

func (a *App) cmdUninstall(args []string) error {
	fs := flag.NewFlagSet("uninstall", flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	purgeFlag := fs.Bool("purge", false, "Also remove Phleet Docker volumes and the state directory")
	var yesFlag bool
	fs.BoolVar(&yesFlag, "yes", false, "Skip confirmation prompt (for --purge)")
	fs.BoolVar(&yesFlag, "y", false, "Shorthand for --yes")
	if err := fs.Parse(args); err != nil {
		return err
	}
	if fs.NArg() > 0 {
		return fmt.Errorf("unexpected arguments: %s (usage: phleet uninstall [--dir PATH] [--purge] [--yes|-y])", strings.Join(fs.Args(), " "))
	}

	stateDir, env, err := a.loadUninstallTarget(*dirFlag)
	if err != nil {
		return err
	}
	project := state.ProjectName(env)

	if *purgeFlag && !yesFlag {
		if err := a.confirmPurge(stateDir, project); err != nil {
			return err
		}
	}

	if err := a.Docker.CheckAvailable(); err != nil {
		return err
	}

	baseDir := env.Unquoted("FLEET_BASE_DIR")
	agents, err := a.Docker.DiscoverUninstallTargets(project, stateDir, baseDir)
	if err != nil {
		return fmt.Errorf("checking Docker resources for uninstall: %w", err)
	}
	if *purgeFlag {
		if err := a.Docker.VerifyPurgeVolumesOwnership(stateDir, project); err != nil {
			return err
		}
	}

	var agentNames []string
	var agentNetworks []string
	for _, ag := range agents {
		agentNames = append(agentNames, ag.Name)
		agentNetworks = append(agentNetworks, ag.Networks...)
	}

	if len(agentNames) > 0 {
		if err := a.Docker.RemoveContainers(agentNames); err != nil {
			return fmt.Errorf("removing agent containers: %w", err)
		}
		fmt.Fprintf(a.Stdout, "Removed agent containers: %s\n", strings.Join(agentNames, ", "))
	}

	downArgs := []string{"down", "--remove-orphans"}
	if *purgeFlag {
		downArgs = append(downArgs, "--volumes")
	}
	if err := a.Docker.ComposeRun(stateDir, project, []string{"--profile", "*"}, downArgs...); err != nil {
		return fmt.Errorf("removing Compose stack: %w", err)
	}

	removedNetworks, err := a.Docker.RemoveUnusedAgentNetworks(project, stateDir, baseDir, agentNetworks)
	if err != nil {
		return fmt.Errorf("removing agent networks: %w", err)
	}
	if len(removedNetworks) > 0 {
		fmt.Fprintf(a.Stdout, "Removed agent networks: %s\n", strings.Join(removedNetworks, ", "))
	}

	if *purgeFlag {
		if err := os.RemoveAll(stateDir); err != nil {
			return fmt.Errorf("removing state directory %s: %w", stateDir, err)
		}
		fmt.Fprintf(a.Stdout, "Stopped and removed Phleet Compose stack and volumes (project: %s).\n", project)
		fmt.Fprintf(a.Stdout, "Removed state directory: %s\n", stateDir)
		fmt.Fprintln(a.Stdout, "\nPhleet has been uninstalled and purged.")
		fmt.Fprintln(a.Stdout, "To remove the CLI binary itself, delete the installed `phleet` executable (`command -v phleet`).")
		return nil
	}

	fmt.Fprintf(a.Stdout, "Stopped and removed Phleet Compose stack (project: %s).\n", project)
	fmt.Fprintln(a.Stdout, "\nKept:")
	fmt.Fprintf(a.Stdout, "  Docker volumes:  Compose volumes for project %q\n", project)
	fmt.Fprintf(a.Stdout, "  State directory: %s (.env, credentials, workspaces, memories)\n", stateDir)
	fmt.Fprintf(a.Stdout, "\nNote: removing the qdrant container leaves %s_qdrant_data unverified for a later `phleet up`.\n", project)
	fmt.Fprintf(a.Stdout, "Drop it with `docker volume rm %s_qdrant_data` (rebuilt from memories/) or see docs/upgrading/internal-ports-loopback.md.\n", project)
	fmt.Fprintln(a.Stdout, "To permanently delete volumes and state as well, run `phleet uninstall --purge`.")
	return nil
}

func (a *App) loadUninstallTarget(flagDir string) (string, *envfile.File, error) {
	stateDir, err := state.ResolveDir(flagDir, a.EnvPhleetDir, a.Cwd, a.HomeDir)
	if err != nil {
		return "", nil, err
	}
	cleanDir := filepath.Clean(stateDir)
	if filepath.Dir(cleanDir) == cleanDir {
		return "", nil, fmt.Errorf("refusing to uninstall root directory %s", cleanDir)
	}
	if a.HomeDir != "" && cleanDir == filepath.Clean(a.HomeDir) {
		return "", nil, fmt.Errorf("refusing to uninstall home directory %s", cleanDir)
	}
	envPath := filepath.Join(cleanDir, ".env")
	if _, err := os.Stat(envPath); os.IsNotExist(err) {
		return "", nil, fmt.Errorf("no Phleet deployment found at %s", cleanDir)
	}
	composePath := filepath.Join(cleanDir, "docker-compose.yml")
	composeBytes, err := os.ReadFile(composePath)
	if err != nil {
		if os.IsNotExist(err) {
			return "", nil, fmt.Errorf("no docker-compose.yml found in %s; refusing to treat it as a Phleet deployment", cleanDir)
		}
		return "", nil, fmt.Errorf("reading %s: %w", composePath, err)
	}
	env, err := envfile.Load(envPath)
	if err != nil {
		return "", nil, err
	}
	if err := validatePhleetStateDir(cleanDir, env, string(composeBytes)); err != nil {
		return "", nil, err
	}
	return cleanDir, env, nil
}

func validatePhleetStateDir(stateDir string, env *envfile.File, composeContent string) error {
	baseDir := strings.TrimSpace(env.Unquoted("FLEET_BASE_DIR"))
	if baseDir == "" {
		return fmt.Errorf("%s/.env is missing FLEET_BASE_DIR; refusing to treat %s as a Phleet installation", stateDir, stateDir)
	}
	if !sameInstallDir(stateDir, baseDir) {
		return fmt.Errorf("%s/.env has FLEET_BASE_DIR=%q which does not match %q; refusing to uninstall", stateDir, baseDir, stateDir)
	}
	if strings.TrimSpace(env.Unquoted("ORCHESTRATOR_AUTH_TOKEN")) == "" &&
		strings.TrimSpace(env.Unquoted("FLEET_AGENT_IDENTITY_KEY")) == "" {
		return fmt.Errorf("%s/.env is missing Phleet credentials (ORCHESTRATOR_AUTH_TOKEN / FLEET_AGENT_IDENTITY_KEY); refusing to treat it as a Phleet installation", stateDir)
	}
	if !isPhleetComposeFile(composeContent) {
		return fmt.Errorf("%s/docker-compose.yml does not look like a Phleet stack (missing fleet-orchestrator service); refusing to uninstall", stateDir)
	}
	return nil
}

func sameInstallDir(stateDir, baseDir string) bool {
	norm := func(p string) string {
		p = strings.ReplaceAll(strings.TrimSpace(p), "\\", "/")
		return filepath.ToSlash(filepath.Clean(p))
	}
	if norm(stateDir) == norm(baseDir) {
		return true
	}
	r1, err1 := filepath.EvalSymlinks(stateDir)
	r2, err2 := filepath.EvalSymlinks(baseDir)
	return err1 == nil && err2 == nil && norm(r1) == norm(r2)
}

func isPhleetComposeFile(content string) bool {
	hasOrchestrator := false
	for _, line := range strings.Split(content, "\n") {
		if strings.TrimSpace(line) == "fleet-orchestrator:" {
			hasOrchestrator = true
			break
		}
	}
	return hasOrchestrator && strings.Contains(content, "FLEET_BASE_DIR")
}

func (a *App) confirmPurge(stateDir, project string) error {
	fmt.Fprintf(a.Stdout, "This will permanently delete the Phleet installation at %s:\n", stateDir)
	fmt.Fprintf(a.Stdout, "  - Compose stack containers and networks (project: %s)\n", project)
	fmt.Fprintln(a.Stdout, "  - Provisioned agent containers created by this installation")
	fmt.Fprintf(a.Stdout, "  - Phleet Docker volumes for project %q\n", project)
	fmt.Fprintf(a.Stdout, "  - State directory %s (.env, credentials, workspaces, memories)\n", stateDir)
	fmt.Fprint(a.Stdout, "\nContinue? [y/N]: ")

	if a.Stdin == nil {
		return fmt.Errorf("uninstall aborted: confirmation required (pass --yes or -y for non-interactive use)")
	}
	line, err := bufio.NewReader(a.Stdin).ReadString('\n')
	if err != nil && !errors.Is(err, io.EOF) {
		return fmt.Errorf("reading confirmation: %w", err)
	}
	ans := strings.ToLower(strings.TrimSpace(line))
	if ans != "y" && ans != "yes" {
		return fmt.Errorf("uninstall aborted (pass --yes or -y to skip confirmation)")
	}
	return nil
}

func (a *App) cmdStatus(args []string) error {
	fs := flag.NewFlagSet("status", flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	if err := fs.Parse(args); err != nil {
		return err
	}
	stateDir, env, profs, err := a.loadInitialized(*dirFlag)
	if err != nil {
		return err
	}
	fmt.Fprintf(a.Stdout, "State dir:  %s\n", stateDir)
	fmt.Fprintf(a.Stdout, "Dashboard:  http://localhost:%s\n", dashboardPort(env))
	if len(profs) > 0 {
		fmt.Fprintf(a.Stdout, "Profiles:   %s\n", strings.Join(profs, ", "))
	} else {
		fmt.Fprintln(a.Stdout, "Profiles:   core only")
	}
	fmt.Fprintln(a.Stdout, "\nAI Providers:")
	a.printCredStatuses(stateDir)
	fmt.Fprintln(a.Stdout, "\nContainers:")
	return a.Docker.ComposeRun(stateDir, state.ProjectName(env), profiles.ComposeArgs(profs), "ps")
}

func (a *App) printPrerequisiteChecks(showOK bool) bool {
	ok := true
	for _, check := range a.Docker.CheckPrerequisites() {
		if check.Err != nil {
			ok = false
			fmt.Fprintf(a.Stdout, "  [FAIL] %s: %s\n", check.Label, check.Fix)
		} else if showOK {
			fmt.Fprintf(a.Stdout, "  [OK]   %s\n", check.Label)
		}
	}
	return ok
}

func (a *App) cmdDoctor(args []string) error {
	fs := flag.NewFlagSet("doctor", flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	preInstall := fs.Bool("pre-install", false, "Check prerequisites without requiring a state directory")
	if err := fs.Parse(args); err != nil {
		return err
	}
	if *preInstall {
		fmt.Fprintln(a.Stdout, "Phleet Doctor (pre-install)")
		if !a.printPrerequisiteChecks(true) {
			return fmt.Errorf("one or more checks failed")
		}
		return nil
	}
	ok := true
	check := func(label string, err error) {
		if err != nil {
			ok = false
			fmt.Fprintf(a.Stdout, "  [FAIL] %s: %v\n", label, err)
		} else {
			fmt.Fprintf(a.Stdout, "  [OK]   %s\n", label)
		}
	}

	fmt.Fprintln(a.Stdout, "Phleet Doctor")
	check("Docker & Compose v2", a.Docker.CheckAvailable())

	stateDir, err := state.ResolveDir(*dirFlag, a.EnvPhleetDir, a.Cwd, a.HomeDir)
	check("State directory ("+stateDir+")", err)
	if err == nil {
		envPath := filepath.Join(stateDir, ".env")
		if _, statErr := os.Stat(envPath); statErr != nil {
			check(".env file", fmt.Errorf("missing — run `phleet init`"))
		} else {
			env, loadErr := envfile.Load(envPath)
			check(".env readable", loadErr)
			if loadErr == nil {
				profs, profErr := profiles.Resolve(env)
				check("Profile configuration", profErr)
				if profErr == nil {
					check("Qdrant release compatibility", a.Docker.CheckQdrantUpgrade(stateDir, state.ProjectName(env), profiles.ComposeArgs(profs)))
				}
			}
		}
		fmt.Fprintln(a.Stdout, "\nAI Provider credentials:")
		a.printCredStatuses(stateDir)
	}
	if !ok {
		return fmt.Errorf("one or more checks failed")
	}
	return nil
}

func (a *App) cmdToggleProfile(args []string, enable bool) error {
	verb := "enable"
	if !enable {
		verb = "disable"
	}
	fs := flag.NewFlagSet(verb, flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	// Allow either `phleet enable voice --dir ...` or `phleet enable --dir ... voice`.
	var profileArg string
	var flagArgs []string
	for i := 0; i < len(args); i++ {
		if strings.HasPrefix(args[i], "-") {
			flagArgs = append(flagArgs, args[i])
			if args[i] == "--dir" && i+1 < len(args) {
				i++
				flagArgs = append(flagArgs, args[i])
			}
		} else if profileArg == "" {
			profileArg = args[i]
		}
	}
	if err := fs.Parse(flagArgs); err != nil {
		return err
	}
	if profileArg == "" {
		return fmt.Errorf("usage: phleet %s <%s>", verb, strings.Join(profiles.OptionalProfiles, "|"))
	}

	stateDir, env, _, err := a.loadInitialized(*dirFlag)
	if err != nil {
		return err
	}
	if enable {
		if err := profiles.Enable(env, profileArg); err != nil {
			return err
		}
	} else {
		if err := profiles.Disable(env, profileArg); err != nil {
			return err
		}
	}
	if err := env.Save(filepath.Join(stateDir, ".env")); err != nil {
		return err
	}
	fmt.Fprintf(a.Stdout, "Profile %q %sd in %s/.env. Run `phleet up` to apply.\n", profileArg, verb, stateDir)
	return nil
}

func (a *App) cmdAuth(args []string) error {
	fs := flag.NewFlagSet("auth", flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	fromHost := fs.Bool("from-host", false, "Import existing host credentials instead of running interactive container login")
	var sub string
	var flagArgs []string
	for i := 0; i < len(args); i++ {
		if strings.HasPrefix(args[i], "-") {
			flagArgs = append(flagArgs, args[i])
			if args[i] == "--dir" && i+1 < len(args) {
				i++
				flagArgs = append(flagArgs, args[i])
			}
		} else if sub == "" {
			sub = args[i]
		}
	}
	if err := fs.Parse(flagArgs); err != nil {
		return err
	}
	if sub == "" {
		sub = "status"
	}

	stateDir, err := state.ResolveDir(*dirFlag, a.EnvPhleetDir, a.Cwd, a.HomeDir)
	if err != nil {
		return err
	}
	if sub == "status" {
		a.printCredStatuses(stateDir)
		return nil
	}

	provider, err := creds.ParseProvider(sub)
	if err != nil {
		return err
	}
	if err := os.MkdirAll(stateDir, 0o755); err != nil {
		return err
	}
	env, _ := envfile.Load(filepath.Join(stateDir, ".env"))

	if *fromHost {
		if err := auth.CopyFromHost(a.HomeDir, stateDir, provider); err != nil {
			return err
		}
	} else {
		if err := a.Docker.CheckAvailable(); err != nil {
			return err
		}
		buildMode := strings.EqualFold(env.Unquoted("PHLEET_BUILD_MODE"), "true")
		tag := env.Unquoted("PHLEET_VERSION")
		if !buildMode && tag == "" {
			if resolved, rErr := a.resolveTag("", false); rErr == nil {
				tag = resolved
			}
		}
		agentImg := state.AgentImageRef(tag, buildMode)
		if err := auth.LoginInContainer(a.Docker, agentImg, stateDir, provider); err != nil {
			return err
		}
	}

	fmt.Fprintf(a.Stdout, "Connected %s credentials in %s\n", provider, filepath.Join(stateDir, creds.FileName(provider)))

	// Best-effort schedule registration if orchestrator is already running.
	if tok := env.Unquoted("ORCHESTRATOR_AUTH_TOKEN"); tok != "" {
		// The bearer goes only to the port this stack's running orchestrator publishes, as for
		// `phleet open`; without one, nothing is sent.
		port, pErr := a.Docker.PublishedLoopbackPort(stateDir, state.ProjectName(env), "fleet-orchestrator", "3600")
		if pErr != nil {
			fmt.Fprintf(a.Stdout, "  Note: Phleet is not running (%v), so the refresh schedule was not checked and running agents were not updated — after `phleet up`, run `phleet auth %s` again or use Sync to agents on the dashboard's Credentials page.\n", pErr, provider)
			return nil
		}
		orchestrator := "http://127.0.0.1:" + port
		created, sErr := auth.RegisterRefreshSchedule(orchestrator, tok, provider)
		if sErr != nil {
			fmt.Fprintf(a.Stdout, "  Note: the credentials were saved, but the auto-refresh schedule could not be created (%v). Temporal may still be starting up — run `phleet auth %s` again in a minute, or create the schedule in Schedules.\n", sErr, provider)
		} else if created {
			fmt.Fprintf(a.Stdout, "  Registered 30-minute OAuth refresh schedule (auth-token-refresh-%s-30m).\n", provider)
		} else {
			fmt.Fprintf(a.Stdout, "  OAuth refresh schedule (auth-token-refresh-%s-30m) already active.\n", provider)
		}
		// Best effort as well: running agents get the fresh login now instead of at their next refresh.
		if fErr := auth.TriggerForceRefresh(orchestrator, tok, provider); fErr != nil {
			fmt.Fprintf(a.Stdout, "  Note: could not send the new %s credentials to running agents now (%v) — they receive them on the next refresh, or use Sync to agents on the dashboard's Credentials page.\n", provider, fErr)
		} else {
			fmt.Fprintf(a.Stdout, "  Sending the new %s credentials to running agents.\n", provider)
		}
	}
	return nil
}

func (a *App) cmdUpgrade(args []string) error {
	fs := flag.NewFlagSet("upgrade", flag.ContinueOnError)
	fs.SetOutput(a.Stderr)
	dirFlag := fs.String("dir", "", "State directory")
	verFlag := fs.String("version", "", "Target release tag (e.g. v0.1.1)")
	buildFlag := fs.Bool("build", false, "Build images from local checkout instead of pulling GHCR images")
	sourceFlag := fs.String("source", ".", "Source checkout directory when --build is set")
	skipRestart := fs.Bool("skip-restart", false, "Prepare images and compose file without restarting containers")

	var positionalVer string
	var flagArgs []string
	for i := 0; i < len(args); i++ {
		if strings.HasPrefix(args[i], "-") {
			flagArgs = append(flagArgs, args[i])
			if (args[i] == "--dir" || args[i] == "--version" || args[i] == "--source") && i+1 < len(args) {
				i++
				flagArgs = append(flagArgs, args[i])
			}
		} else if positionalVer == "" {
			positionalVer = args[i]
		}
	}
	if err := fs.Parse(flagArgs); err != nil {
		return err
	}
	targetTag := *verFlag
	if targetTag == "" {
		targetTag = positionalVer
	}

	stateDir, env, _, err := a.loadInitialized(*dirFlag)
	if err != nil {
		return err
	}
	if err := a.Docker.CheckAvailable(); err != nil {
		return err
	}

	tag, err := a.resolveTag(targetTag, *buildFlag)
	if err != nil {
		return err
	}

	if err := state.BootstrapEnv(env, stateDir, false); err != nil {
		return err
	}
	if tag != "" {
		_ = env.Set("PHLEET_VERSION", tag)
		_ = env.Set("PHLEET_BUILD_MODE", "false")
	}
	if *buildFlag {
		_ = env.Set("PHLEET_BUILD_MODE", "true")
	}

	project := state.ProjectName(env)
	shareStore, err := a.Docker.RecordShareStore(env, project)
	if err != nil {
		return err
	}
	if shareStore == "minio" {
		if err := a.Docker.VerifyMinioImagesPresent(); err != nil {
			return err
		}
	}
	if err := profiles.EnsureShareStoreKeys(env, shareStore); err != nil {
		return err
	}

	profs, err := profiles.Resolve(env)
	if err != nil {
		return err
	}
	profileArgs := profiles.ComposeArgs(profs)

	// Stage new compose file beside the active one so a failed pull or Qdrant check leaves
	// the running stack and existing docker-compose.yml untouched.
	composePath := filepath.Join(stateDir, "docker-compose.yml")
	prevCompose, hadPrev := os.ReadFile(composePath)

	if err := state.Materialize(stateDir, tag, *buildFlag); err != nil {
		return err
	}
	rollbackCompose := func() {
		if hadPrev == nil {
			_ = os.WriteFile(composePath, prevCompose, 0o644)
		}
	}

	// Qdrant guard BEFORE any stop or pull.
	if err := a.Docker.CheckQdrantUpgrade(stateDir, project, profileArgs); err != nil {
		rollbackCompose()
		return err
	}

	// Build or pull ALL required images BEFORE `down` so a registry outage never takes the stack offline.
	if *buildFlag {
		if err := a.buildLocalImages(*sourceFlag, profs); err != nil {
			rollbackCompose()
			return err
		}
	}
	agentImg := state.AgentImageRef(tag, *buildFlag)
	if err := a.Docker.PullMissingImages(stateDir, project, profileArgs, agentImg); err != nil {
		rollbackCompose()
		return err
	}

	if err := env.Save(filepath.Join(stateDir, ".env")); err != nil {
		rollbackCompose()
		return err
	}

	if *skipRestart {
		fmt.Fprintln(a.Stdout, "Upgrade prepared (--skip-restart). Run `phleet up` to apply.")
		return nil
	}

	if err := a.Docker.ComposeRun(stateDir, project, []string{"--profile", "*"}, "down"); err != nil {
		return err
	}
	if err := a.bringUp(stateDir, project, env, profs); err != nil {
		return err
	}
	fmt.Fprintf(a.Stdout, "Phleet upgraded successfully. Dashboard: http://localhost:%s\n", dashboardPort(env))
	return nil
}

func (a *App) bringUp(stateDir, project string, env *envfile.File, profs []string) error {
	profileArgs := profiles.ComposeArgs(profs)
	if err := a.Docker.RemoveInactiveServices(stateDir, project, profileArgs); err != nil {
		return err
	}

	// Apply Fleet.Comms migrations via one-shot DDL container before starting fleet-comms.
	if contains(profs, "comms") && strings.TrimSpace(env.Unquoted("FLEET_COMMS_CONVERSATION_DB")) != "" {
		if err := a.Docker.ComposeRun(stateDir, project, profileArgs, "up", "-d", "--pull", "never", "comms-mysql"); err != nil {
			return fmt.Errorf("starting comms-mysql: %w", err)
		}
		if err := a.Docker.WaitHealthy("comms-mysql", 90*time.Second); err != nil {
			return err
		}
		if err := a.Docker.ComposeRun(stateDir, project, profileArgs, "run", "--rm", "-T", "fleet-comms-ops", "conversations", "migrate"); err != nil {
			return fmt.Errorf("applying Fleet.Comms database migrations: %w", err)
		}
	}

	if err := a.Docker.ComposeRun(stateDir, project, profileArgs, "up", "-d", "--pull", "never"); err != nil {
		return err
	}

	// Wait for core orchestrator health so dashboard + `phleet auth` work right away.
	if err := a.Docker.WaitHealthy("fleet-orchestrator", 90*time.Second); err != nil {
		fmt.Fprintf(a.Stderr, "Warning: %v (check `docker logs fleet-orchestrator`)\n", err)
	}
	return nil
}

type localBuildTarget struct {
	component  string
	dockerfile string
	context    string
	profile    string // empty = core
}

var localBuildTargets = []localBuildTarget{
	{"agent", "Dockerfile", ".", ""},
	{"orchestrator", "src/Fleet.Orchestrator/Dockerfile", ".", ""},
	{"bridge", "src/Fleet.Consultation/Dockerfile", ".", ""},
	{"memory", "src/Fleet.Memory/Dockerfile", ".", ""},
	{"temporal-bridge", "Dockerfile.temporal", ".", ""},
	{"dashboard", "src/fleet-dashboard/Dockerfile", ".", ""},
	{"comms", "src/Fleet.Comms/Dockerfile", ".", "comms"},
	{"telegram", "src/Fleet.Telegram/Dockerfile", ".", "telegram"},
	{"whisper", "whisper/Dockerfile", ".", "voice"},
	{"secrets", "src/Fleet.SecretProxy/Dockerfile", ".", ""},
}

func (a *App) buildLocalImages(sourceDir string, profs []string) error {
	for _, t := range localBuildTargets {
		if t.profile != "" && !contains(profs, t.profile) {
			continue
		}
		if t.component == "memory" {
			prepare := exec.Command("bash", "-c", `source scripts/lib/release-images.sh && phleet_model .`)
			prepare.Dir, prepare.Stdout, prepare.Stderr = sourceDir, a.Stdout, a.Stderr
			if err := prepare.Run(); err != nil {
				return fmt.Errorf("preparing ONNX assets for fleet:memory: %w", err)
			}
		}
		fmt.Fprintf(a.Stdout, "  Building fleet:%s...\n", t.component)
		err := a.Docker.Runner.Run(sourceDir, a.Stdout, a.Stderr,
			"build", "-f", t.dockerfile, "-t", "fleet:"+t.component, t.context)
		if err != nil {
			return fmt.Errorf("building fleet:%s: %w", t.component, err)
		}
	}
	return nil
}

func (a *App) prepareShareStore(env *envfile.File, envPath, project string) ([]string, error) {
	shareStore, err := a.Docker.RecordShareStore(env, project)
	if err != nil {
		return nil, err
	}
	if shareStore == "minio" {
		if err := a.Docker.VerifyMinioImagesPresent(); err != nil {
			return nil, err
		}
	}
	if err := profiles.EnsureShareStoreKeys(env, shareStore); err != nil {
		return nil, err
	}
	if err := env.Save(envPath); err != nil {
		return nil, err
	}
	return profiles.Resolve(env)
}

func (a *App) loadInitialized(flagDir string) (string, *envfile.File, []string, error) {
	stateDir, err := state.ResolveDir(flagDir, a.EnvPhleetDir, a.Cwd, a.HomeDir)
	if err != nil {
		return "", nil, nil, err
	}
	envPath := filepath.Join(stateDir, ".env")
	if _, err := os.Stat(envPath); os.IsNotExist(err) {
		return "", nil, nil, fmt.Errorf("no Phleet deployment found at %s (run `phleet init` first)", stateDir)
	}
	env, err := envfile.Load(envPath)
	if err != nil {
		return "", nil, nil, err
	}
	profs, err := profiles.Resolve(env)
	if err != nil {
		return "", nil, nil, err
	}
	return stateDir, env, profs, nil
}

func (a *App) printCredStatuses(stateDir string) {
	for _, st := range creds.InspectAll(stateDir, time.Now().UTC()) {
		label := "not connected"
		if st.Connected && st.Expired {
			label = "expired (run `phleet auth " + string(st.Provider) + "`)"
		} else if st.Connected {
			label = "connected"
			if st.ExpiresAt != nil {
				label += " (access token exp " + st.ExpiresAt.Format("2006-01-02 15:04 UTC") + ")"
			}
		}
		fmt.Fprintf(a.Stdout, "  %-8s %s\n", string(st.Provider)+":", label)
	}
}

type openOutcome int

const (
	openNone openOutcome = iota
	openPlain
	openSignedIn
)

func (a *App) canOpenBrowser() bool {
	return a.CanOpenBrowser != nil && a.CanOpenBrowser()
}

func (a *App) openBrowser(url string) error {
	if a.OpenBrowser == nil {
		return errors.New("browser launcher not configured")
	}
	return a.OpenBrowser(url)
}

// dashboardURL is the selected deployment's dashboard, on the loopback port its running
// fleet-dashboard publishes, with a one-time sign-in code only once that dashboard has answered
// there and the deployment's own running orchestrator minted the code. The bearer token is sent
// only to the port that orchestrator publishes; any failure gives the plain URL and no code.
func (a *App) dashboardURL(stateDir, project string, env *envfile.File, wantSignIn bool) (string, bool) {
	port, err := a.Docker.PublishedLoopbackPort(stateDir, project, "fleet-dashboard", "80")
	if err != nil {
		baseURL := fmt.Sprintf("http://localhost:%s", dashboardPort(env))
		if wantSignIn {
			fmt.Fprintf(a.Stderr, "Note: %v; opening %s without signing in.\n", err, baseURL)
		}
		return baseURL, false
	}
	baseURL := fmt.Sprintf("http://localhost:%s", port)
	if !wantSignIn {
		return baseURL, false
	}
	if a.WaitDashboard == nil {
		return baseURL, false
	}
	if err := a.WaitDashboard(fmt.Sprintf("http://127.0.0.1:%s/", port), 15*time.Second); err != nil {
		fmt.Fprintf(a.Stderr, "Note: %v; opening %s without signing in.\n", err, baseURL)
		return baseURL, false
	}
	tok := strings.TrimSpace(env.Unquoted("ORCHESTRATOR_AUTH_TOKEN"))
	if tok == "" {
		return baseURL, false
	}
	orchestratorPort, err := a.Docker.PublishedLoopbackPort(stateDir, project, "fleet-orchestrator", "3600")
	if err != nil {
		fmt.Fprintf(a.Stderr, "Note: %v; opening %s without signing in.\n", err, baseURL)
		return baseURL, false
	}
	code, err := auth.RequestBrowserSignInCode("http://127.0.0.1:"+orchestratorPort, tok)
	if err != nil {
		if !errors.Is(err, auth.ErrBrowserCodesUnsupported) {
			fmt.Fprintf(a.Stderr, "Note: could not create one-time sign-in link (%v); opening %s.\n", err, baseURL)
		}
		return baseURL, false
	}
	return baseURL + "/#signin=" + code, true
}

func (a *App) tryAutoOpenDashboard(stateDir, project string, env *envfile.File) openOutcome {
	if !a.canOpenBrowser() {
		return openNone
	}
	targetURL, signedIn := a.dashboardURL(stateDir, project, env, true)
	baseURL := strings.SplitN(targetURL, "/#", 2)[0]
	if err := a.openBrowser(targetURL); err != nil {
		fmt.Fprintf(a.Stderr, "Note: could not open browser automatically (%v); open %s manually.\n", err, baseURL)
		return openNone
	}
	if signedIn {
		return openSignedIn
	}
	return openPlain
}

func waitForDashboard(rawURL string, timeout time.Duration) error {
	client := &http.Client{
		Timeout: 2 * time.Second,
		CheckRedirect: func(*http.Request, []*http.Request) error {
			return http.ErrUseLastResponse
		},
	}
	deadline := time.Now().Add(timeout)
	for {
		resp, err := client.Get(rawURL)
		if err == nil {
			_ = resp.Body.Close()
			if resp.StatusCode >= 200 && resp.StatusCode < 400 {
				return nil
			}
		}
		if time.Now().After(deadline) {
			if err != nil {
				return fmt.Errorf("dashboard at %s did not become ready within %s: %w", rawURL, timeout, err)
			}
			return fmt.Errorf("dashboard at %s returned HTTP %d", rawURL, resp.StatusCode)
		}
		time.Sleep(250 * time.Millisecond)
	}
}

func (a *App) printWelcomeSummary(env *envfile.File, stateDir string, opened openOutcome) {
	port := dashboardPort(env)
	fmt.Fprintln(a.Stdout, "")
	fmt.Fprintln(a.Stdout, "Phleet is ready!")
	fmt.Fprintf(a.Stdout, "  Dashboard:  http://localhost:%s\n", port)
	fmt.Fprintf(a.Stdout, "  State dir:  %s\n", stateDir)
	switch opened {
	case openSignedIn:
		fmt.Fprintln(a.Stdout, "  Browser:    opened and signed in automatically")
	case openPlain:
		fmt.Fprintf(a.Stdout, "  Browser:    opened http://localhost:%s\n", port)
		fmt.Fprintf(a.Stdout, "  Sign-in:    run `phleet open` or paste ORCHESTRATOR_AUTH_TOKEN from %s/.env\n", stateDir)
	default:
		fmt.Fprintf(a.Stdout, "  Sign-in:    run `phleet open` or paste ORCHESTRATOR_AUTH_TOKEN from %s/.env\n", stateDir)
	}
	fmt.Fprintln(a.Stdout, "")
	fmt.Fprintln(a.Stdout, "Next steps:")
	if opened == openSignedIn {
		fmt.Fprintln(a.Stdout, "  1. Finish the First-Run Setup Wizard in the browser window that just opened.")
	} else {
		fmt.Fprintln(a.Stdout, "  1. Open the dashboard (`phleet open`) to launch the First-Run Setup Wizard.")
	}
	fmt.Fprintln(a.Stdout, "  2. Connect an AI provider when prompted:  phleet auth claude | codex | gemini")
	fmt.Fprintln(a.Stdout, "     (or pick Local Ollama / LM Studio directly in the browser)")
	fmt.Fprintln(a.Stdout, "")
}

func dashboardPort(env *envfile.File) string {
	if p := strings.TrimSpace(env.Unquoted("FLEET_DASHBOARD_PORT")); p != "" {
		return p
	}
	return "3700"
}

func contains(list []string, target string) bool {
	for _, s := range list {
		if s == target {
			return true
		}
	}
	return false
}
