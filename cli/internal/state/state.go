package state

import (
	"encoding/base64"
	"fmt"
	"io/fs"
	"net"
	"os"
	"path/filepath"
	"regexp"
	"strings"

	phleet "github.com/anurmatov/phleet"
	"github.com/anurmatov/phleet/cli/internal/creds"
	"github.com/anurmatov/phleet/cli/internal/envfile"
	"github.com/anurmatov/phleet/cli/internal/profiles"
)

const (
	DefaultProjectName    = "fleet"
	DefaultClaudeClientID = "9d1c250a-e61b-44d9-88ed-5944d1962f5e"
	DefaultCodexClientID  = "app_EMoamEEZ73f0CkXaXp7hrann"
)

// ResolveDir picks the state directory in priority order:
// 1. explicit --dir flag
// 2. PHLEET_DIR environment variable
// 3. legacy ./fleet if ./fleet/.env exists in cwd
// 4. ~/.phleet
func ResolveDir(flagDir, envDir, cwd, homeDir string) (string, error) {
	if s := strings.TrimSpace(flagDir); s != "" {
		return filepath.Abs(expandHome(s, homeDir))
	}
	if s := strings.TrimSpace(envDir); s != "" {
		return filepath.Abs(expandHome(s, homeDir))
	}
	if cwd != "" {
		legacy := filepath.Join(cwd, "fleet")
		if _, err := os.Stat(filepath.Join(legacy, ".env")); err == nil {
			return filepath.Abs(legacy)
		}
	}
	if homeDir == "" {
		return "", fmt.Errorf("cannot determine home directory; pass --dir or set PHLEET_DIR")
	}
	return filepath.Join(homeDir, ".phleet"), nil
}

func expandHome(p, homeDir string) string {
	if p == "~" {
		return homeDir
	}
	if strings.HasPrefix(p, "~/") {
		return filepath.Join(homeDir, p[2:])
	}
	return p
}

// ProjectName returns COMPOSE_PROJECT_NAME from env or the default "fleet".
func ProjectName(env *envfile.File) string {
	if p := strings.TrimSpace(env.Unquoted("COMPOSE_PROJECT_NAME")); p != "" {
		return p
	}
	return DefaultProjectName
}

// AgentImageRef returns the agent image reference for a release tag or local --build mode.
func AgentImageRef(tag string, build bool) string {
	if build || strings.TrimSpace(tag) == "" {
		return "fleet:agent"
	}
	return "ghcr.io/anurmatov/phleet-agent:" + tag
}

var imageTagRe = regexp.MustCompile(`ghcr\.io/anurmatov/phleet-([a-z-]+):\$\{PHLEET_VERSION:-v[0-9.]+\}`)

// RenderCompose renders the embedded docker-compose.example.yml for a concrete
// tag (or local fleet:<component> tags when build==true).
func RenderCompose(template, tag string, build bool, stateDir string) string {
	var replacement string
	if build || strings.TrimSpace(tag) == "" {
		replacement = "fleet:$1"
	} else {
		replacement = "ghcr.io/anurmatov/phleet-$1:" + tag
	}
	rendered := imageTagRe.ReplaceAllString(template, replacement)
	backupDir := filepath.Join(stateDir, "media-backup")
	rendered = strings.ReplaceAll(rendered, ":-./fleet/media-backup}", ":-"+backupDir+"}")
	return rendered
}

// Materialize writes docker-compose.yml, embedded deploy/ scripts, seed.json (if missing),
// credential placeholders (if missing), and required state directories into stateDir.
func Materialize(stateDir, tag string, build bool) error {
	dirs := []string{
		stateDir,
		filepath.Join(stateDir, "workspaces"),
		filepath.Join(stateDir, "memories"),
		filepath.Join(stateDir, "temporal-bridge"),
		filepath.Join(stateDir, "comms-attachments"),
	}
	for _, d := range dirs {
		if err := os.MkdirAll(d, 0o755); err != nil {
			return err
		}
	}
	// provider-profiles holds named provider logins (#817); the bridge mounts it, so it must exist
	// before the stack starts or Docker would create it world-readable.
	for _, sub := range []string{"secret-proxy", "secret-proxy/state", "secret-proxy/ca", "secret-proxy/ssh", "provider-profiles"} {
		p := filepath.Join(stateDir, sub)
		if err := os.MkdirAll(p, 0o700); err != nil {
			return err
		}
		if err := os.Chmod(p, 0o700); err != nil {
			return err
		}
	}

	if err := extractDeployAssets(stateDir); err != nil {
		return err
	}

	seedDest := filepath.Join(stateDir, "seed.json")
	if _, err := os.Stat(seedDest); os.IsNotExist(err) {
		seedBytes, err := phleet.Assets.ReadFile("seed.example.json")
		if err != nil {
			return fmt.Errorf("reading embedded seed.example.json: %w", err)
		}
		if err := os.WriteFile(seedDest, seedBytes, 0o644); err != nil {
			return err
		}
	}

	if err := creds.EnsurePlaceholders(stateDir); err != nil {
		return err
	}

	tplBytes, err := phleet.Assets.ReadFile("docker-compose.example.yml")
	if err != nil {
		return fmt.Errorf("reading embedded docker-compose.example.yml: %w", err)
	}
	rendered := RenderCompose(string(tplBytes), tag, build, stateDir)
	return os.WriteFile(filepath.Join(stateDir, "docker-compose.yml"), []byte(rendered), 0o644)
}

func extractDeployAssets(stateDir string) error {
	return fs.WalkDir(phleet.Assets, "deploy", func(path string, d fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		dest := filepath.Join(stateDir, path)
		if d.IsDir() {
			return os.MkdirAll(dest, 0o755)
		}
		data, err := phleet.Assets.ReadFile(path)
		if err != nil {
			return err
		}
		mode := fs.FileMode(0o644)
		if strings.HasSuffix(path, ".sh") {
			mode = 0o755
		}
		return os.WriteFile(dest, data, mode)
	})
}

// Both signing services accept comma-separated base64url keys of at least 32 bytes.
// JournalTokens accepts optional trailing padding; agent identity does not.
func validSigningKeys(value string, allowPadding bool) bool {
	found := false
	for _, entry := range strings.Split(value, ",") {
		entry = strings.TrimSpace(entry)
		if entry == "" {
			continue
		}
		if allowPadding {
			body := strings.TrimRight(entry, "=")
			if len(entry)-len(body) > 2 {
				return false
			}
			entry = body
		}
		key, err := base64.RawURLEncoding.DecodeString(entry)
		if err != nil || strings.ContainsAny(entry, "\r\n") || len(key) < 32 {
			return false
		}
		found = true
	}
	return found
}

const minSetupKeyLength = 32

// ApplyInitEnvironment takes what `phleet init` accepts from its own environment into .env, for hosts
// set up without a shell: on a fresh install the sign-in token (PHLEET_SETUP_KEY), and on any run the
// host addresses of the two ports published on every interface by default. A setup key that is set but
// empty is refused: a generated token would leave the owner of such a host unable to sign in.
func ApplyInitEnvironment(env *envfile.File, isFresh bool, lookupEnv func(string) (string, bool)) error {
	if key, set := lookupEnv("PHLEET_SETUP_KEY"); isFresh && set {
		if err := validateSetupKey(key); err != nil {
			return err
		}
		if err := env.Set("ORCHESTRATOR_AUTH_TOKEN", key); err != nil {
			return err
		}
	}
	for _, name := range []string{"FLEET_ORCHESTRATOR_BIND_ADDRESS", "FLEET_DASHBOARD_BIND_ADDRESS"} {
		value, _ := lookupEnv(name)
		address := strings.TrimSpace(value)
		if address == "" {
			continue
		}
		if net.ParseIP(address) == nil {
			return fmt.Errorf("%s must be an IP address without a port, such as 127.0.0.1", name)
		}
		if err := env.Set(name, address); err != nil {
			return err
		}
	}
	return nil
}

// validateSetupKey refuses a short key, and characters Compose reads as syntax in .env: the stored
// token would then differ from the one the owner types. The error never contains the key.
func validateSetupKey(key string) error {
	if len(key) < minSetupKeyLength {
		return fmt.Errorf("PHLEET_SETUP_KEY must be at least %d characters; generate one with `openssl rand -hex 32`", minSetupKeyLength)
	}
	for _, c := range key {
		if c <= ' ' || c > '~' || strings.ContainsRune("$#'\"", c) {
			return fmt.Errorf("PHLEET_SETUP_KEY must not contain spaces, quotes, $, # or non-ASCII characters")
		}
	}
	return nil
}

// BootstrapEnv ensures every required core secret and safe default exists in env.
// On a fresh install (isFresh == true), enables built-in Web Chat (Fleet.Comms) by default.
func BootstrapEnv(env *envfile.File, stateDir string, isFresh bool) error {
	commsEnabled := strings.EqualFold(env.Unquoted("FLEET_COMMS_ENABLED"), "true")
	journalKeyNeeded := commsEnabled && (strings.TrimSpace(env.Unquoted("FLEET_COMMS_CONVERSATION_DB")) != "" ||
		strings.EqualFold(env.Unquoted("FLEET_COMMS_JOURNAL_ENABLED"), "true"))
	if !isFresh {
		for _, key := range []string{"FLEET_AGENT_IDENTITY_KEY", "FLEET_COMMS_JOURNAL_KEY"} {
			journalKey := key == "FLEET_COMMS_JOURNAL_KEY"
			if journalKey && !journalKeyNeeded {
				continue
			}
			if !validSigningKeys(env.Unquoted(key), journalKey) {
				return fmt.Errorf("%s is missing or invalid; restore the existing signing key before upgrading", key)
			}
		}
	}
	if err := env.Set("FLEET_BASE_DIR", stateDir); err != nil {
		return err
	}
	if _, err := env.SetIfAbsent("FLEET_CTO_AGENT", ""); err != nil {
		return err
	}
	if _, err := env.SetIfAbsent("FLEET_PRIMARY_HUMAN_USER_ID", ""); err != nil {
		return err
	}

	if isFresh {
		// Database & Orchestrator tokens
		for _, key := range []string{"FLEET_MYSQL_ROOT_PASSWORD", "FLEET_MYSQL_PASSWORD"} {
			if !env.IsConfigured(key) {
				pw, err := envfile.RandomHex(20)
				if err != nil {
					return err
				}
				if err := env.Set(key, pw); err != nil {
					return err
				}
			}
		}
		for _, key := range []string{"ORCHESTRATOR_AUTH_TOKEN", "ORCHESTRATOR_CONFIG_TOKEN"} {
			if !env.IsConfigured(key) {
				tok, err := envfile.RandomHex(32)
				if err != nil {
					return err
				}
				if err := env.Set(key, tok); err != nil {
					return err
				}
			}
		}
		if !env.IsConfigured("FLEET_AGENT_IDENTITY_KEY") {
			key, err := envfile.RandomBase64URL(48)
			if err != nil {
				return err
			}
			if err := env.Set("FLEET_AGENT_IDENTITY_KEY", key); err != nil {
				return err
			}
		}
		// Every service of a fresh install is the same release, which browser provider sign-in needs.
		if err := env.Set("PROVIDERRELOGIN__ENABLED", "true"); err != nil {
			return err
		}
	}

	// Safe opt-in feature flags default off on both fresh installs and upgrades.
	if _, err := env.SetIfAbsent("FLEET_DURABLE_DELEGATION_ENABLED", "false"); err != nil {
		return err
	}
	if _, err := env.SetIfAbsent("FLEET_WORKFLOW_FAILURE_NOTIFIER_ENABLED", "false"); err != nil {
		return err
	}

	// Known OAuth application client IDs (non-secret constants).
	if _, err := env.SetIfMissing("AUTHTOKENREFRESH__CLAUDECLIENTID", DefaultClaudeClientID); err != nil {
		return err
	}
	if _, err := env.SetIfMissing("AUTHTOKENREFRESH__CODEXCLIENTID", DefaultCodexClientID); err != nil {
		return err
	}

	// Backfill legacy MinIO selector if an older deployment had media enabled.
	if _, err := profiles.BackfillMediaStore(env); err != nil {
		return err
	}

	// Built-in Web Chat (Fleet.Comms) is ON by default on fresh installs, zero prompts.
	if isFresh && !env.Has("FLEET_COMMS_ENABLED") {
		if err := profiles.Enable(env, "comms"); err != nil {
			return err
		}
	} else if isFresh && commsEnabled {
		if err := profiles.EnsureCommsKeys(env); err != nil {
			return err
		}
	}

	// Legacy Compose ran these services by default. Preserve an explicitly saved list.
	// Fresh installs run fleet-telegram (#804): it idles without tokens, and the setup wizard's
	// Telegram step then works at once. `phleet disable telegram` still turns it off.
	if !env.Has("FLEET_PROFILES") {
		selected := "telegram"
		if !isFresh {
			selected = "voice,browser,temporal-ui"
			if env.IsConfigured("TELEGRAM_CTO_BOT_TOKEN") {
				selected += ",telegram"
			}
		}
		if err := env.Set("FLEET_PROFILES", selected); err != nil {
			return err
		}
	}

	// Clean up retired single-agent Comms keys on upgrade.
	for _, retired := range []string{
		"FLEET_COMMS_SOUTH_TOKEN",
		"FLEET_COMMS_AGENT_NAME",
		"FLEET_COMMS_AGENT_LABEL",
		"FLEET_COMMS_STORE_PROVISIONED",
	} {
		env.Remove(retired)
	}

	return nil
}
