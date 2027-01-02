package state

import (
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/anurmatov/phleet/cli/internal/envfile"
	"github.com/anurmatov/phleet/cli/internal/profiles"
)

func TestResolveDirPriority(t *testing.T) {
	home := t.TempDir()
	cwd := t.TempDir()

	// Default -> ~/.phleet when no legacy ./fleet/.env exists
	got, err := ResolveDir("", "", cwd, home)
	if err != nil || got != filepath.Join(home, ".phleet") {
		t.Fatalf("default got %q (%v), want ~/.phleet", got, err)
	}

	// Legacy ./fleet/.env auto-detected
	legacy := filepath.Join(cwd, "fleet")
	if err := os.MkdirAll(legacy, 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(legacy, ".env"), []byte("FLEET_BASE_DIR=/x\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	got, err = ResolveDir("", "", cwd, home)
	if err != nil || got != legacy {
		t.Fatalf("legacy got %q (%v), want %q", got, err, legacy)
	}

	// PHLEET_DIR overrides legacy
	envDir := filepath.Join(home, "custom")
	got, err = ResolveDir("", envDir, cwd, home)
	if err != nil || got != envDir {
		t.Fatalf("env got %q (%v), want %q", got, err, envDir)
	}

	// --dir flag overrides PHLEET_DIR
	flagDir := filepath.Join(home, "explicit")
	got, err = ResolveDir(flagDir, envDir, cwd, home)
	if err != nil || got != flagDir {
		t.Fatalf("flag got %q (%v), want %q", got, err, flagDir)
	}
}

func TestBootstrapFreshEnablesCommsAndGeneratesSecrets(t *testing.T) {
	dir := t.TempDir()
	env, err := envfile.Load(filepath.Join(dir, ".env"))
	if err != nil {
		t.Fatal(err)
	}
	if err := BootstrapEnv(env, dir, true); err != nil {
		t.Fatal(err)
	}
	for _, key := range []string{
		"FLEET_BASE_DIR",
		"FLEET_MYSQL_ROOT_PASSWORD",
		"FLEET_MYSQL_PASSWORD",
		"ORCHESTRATOR_AUTH_TOKEN",
		"ORCHESTRATOR_CONFIG_TOKEN",
		"FLEET_AGENT_IDENTITY_KEY",
		"FLEET_COMMS_JOURNAL_KEY",
		"FLEET_COMMS_MYSQL_ROOT_PASSWORD",
		"FLEET_COMMS_MYSQL_DDL_PASSWORD",
		"FLEET_COMMS_MYSQL_RUNTIME_PASSWORD",
		"FLEET_COMMS_CONVERSATION_DB",
		"FLEET_COMMS_CONVERSATION_MIGRATION_DB",
	} {
		if !env.IsConfigured(key) {
			t.Fatalf("expected %s to be generated and non-placeholder", key)
		}
	}
	if env.Get("PROVIDERRELOGIN__ENABLED") != "true" {
		t.Fatal("expected browser provider sign-in to be on for a fresh install")
	}
	if env.Has("FLEET_GROUP_CHAT_ID") {
		t.Fatal("the retired FLEET_GROUP_CHAT_ID must not be seeded")
	}
	if env.Get("FLEET_COMMS_ENABLED") != "true" {
		t.Fatalf("expected FLEET_COMMS_ENABLED=true on fresh init, got %q", env.Get("FLEET_COMMS_ENABLED"))
	}
	if env.Get("FLEET_DURABLE_DELEGATION_ENABLED") != "false" {
		t.Fatalf("expected FLEET_DURABLE_DELEGATION_ENABLED=false")
	}
	if env.Get("FLEET_WORKFLOW_FAILURE_NOTIFIER_ENABLED") != "false" {
		t.Fatalf("expected FLEET_WORKFLOW_FAILURE_NOTIFIER_ENABLED=false")
	}
	profs, err := profiles.Resolve(env)
	if err != nil || len(profs) != 2 || profs[0] != "comms" || profs[1] != "telegram" {
		t.Fatalf("expected [comms telegram] profiles on fresh init, got %v (%v)", profs, err)
	}
	if got := env.Get("FLEET_PROFILES"); got != "telegram" {
		t.Fatalf("expected FLEET_PROFILES=telegram on fresh init, got %q", got)
	}
}

// #804: fleet-telegram is on by default for fresh installs only; an explicit list wins, and the
// operator can still turn it off.
func TestFreshTelegramDefaultKeepsExplicitProfilesAndCanBeDisabled(t *testing.T) {
	dir := t.TempDir()
	env, err := envfile.Load(filepath.Join(dir, ".env"))
	if err != nil {
		t.Fatal(err)
	}
	if err := env.Set("FLEET_PROFILES", ""); err != nil {
		t.Fatal(err)
	}
	if err := BootstrapEnv(env, dir, true); err != nil {
		t.Fatal(err)
	}
	if got := env.Get("FLEET_PROFILES"); got != "" {
		t.Fatalf("an explicit empty profile list was overwritten on fresh init: %q", got)
	}

	fresh, err := envfile.Load(filepath.Join(t.TempDir(), ".env"))
	if err != nil {
		t.Fatal(err)
	}
	if err := BootstrapEnv(fresh, dir, true); err != nil {
		t.Fatal(err)
	}
	if err := profiles.Disable(fresh, "telegram"); err != nil {
		t.Fatal(err)
	}
	profs, err := profiles.Resolve(fresh)
	if err != nil || len(profs) != 1 || profs[0] != "comms" {
		t.Fatalf("phleet disable telegram left %v (%v)", profs, err)
	}
	if err := BootstrapEnv(fresh, dir, false); err != nil {
		t.Fatal(err)
	}
	if got := fresh.Get("FLEET_PROFILES"); got != "" {
		t.Fatalf("an upgrade brought telegram back after it was disabled: %q", got)
	}
}

func TestMaterializeWritesComposeSeedAndDeployScripts(t *testing.T) {
	dir := t.TempDir()
	if err := Materialize(dir, "v0.1.0", false); err != nil {
		t.Fatal(err)
	}
	composeBytes, err := os.ReadFile(filepath.Join(dir, "docker-compose.yml"))
	if err != nil {
		t.Fatal(err)
	}
	compose := string(composeBytes)
	if !strings.Contains(compose, "ghcr.io/anurmatov/phleet-secrets:v0.1.0") || strings.Contains(compose, `profiles: ["secrets"]`) {
		t.Fatal("expected the credential forwarder in the core stack")
	}
	for _, sub := range []string{"state", "ca", "ssh"} {
		info, err := os.Stat(filepath.Join(dir, "secret-proxy", sub))
		if err != nil || !info.IsDir() || info.Mode().Perm() != 0o700 {
			t.Fatalf("expected a private secret-proxy/%s directory", sub)
		}
	}
	if info, err := os.Stat(filepath.Join(dir, "provider-profiles")); err != nil || !info.IsDir() || info.Mode().Perm() != 0o700 {
		t.Fatal("expected a private provider-profiles directory")
	}
	if !strings.Contains(compose, "/provider-profiles:/root/.provider-profiles") {
		t.Fatal("expected the bridge to mount the named provider logins")
	}
	if !strings.Contains(compose, "ghcr.io/anurmatov/phleet-orchestrator:v0.1.0") {
		t.Fatal("expected tagged orchestrator image in rendered compose")
	}
	if !strings.Contains(compose, "Provisioning__AgentImage=ghcr.io/anurmatov/phleet-agent:v0.1.0") {
		t.Fatal("expected tagged agent image in rendered compose")
	}
	for _, rel := range []string{
		"seed.json",
		"deploy/comms-mysql-init/01-accounts.sh",
		"deploy/comms-seaweedfs/start.sh",
		"deploy/comms-seaweedfs/init-bucket.sh",
		"deploy/fleet-share/start.sh",
		"deploy/fleet-share/init.sh",
		".claude-credentials.json",
		".codex-credentials.json",
		".gemini-credentials.json",
	} {
		if _, err := os.Stat(filepath.Join(dir, rel)); err != nil {
			t.Fatalf("expected materialized %s: %v", rel, err)
		}
	}
}

func TestMaterializeBuildModeUsesLocalFleetTags(t *testing.T) {
	dir := t.TempDir()
	if err := Materialize(dir, "", true); err != nil {
		t.Fatal(err)
	}
	composeBytes, err := os.ReadFile(filepath.Join(dir, "docker-compose.yml"))
	if err != nil {
		t.Fatal(err)
	}
	compose := string(composeBytes)
	if !strings.Contains(compose, "image: fleet:orchestrator") {
		t.Fatal("expected local fleet:orchestrator in build mode")
	}
	if !strings.Contains(compose, "Provisioning__AgentImage=fleet:agent") {
		t.Fatal("expected local fleet:agent in build mode")
	}
}

func TestUpgradePreservesPasswordsAndMigratesOnlyAbsentProfiles(t *testing.T) {
	dir := t.TempDir()
	e, err := envfile.Load(filepath.Join(dir, ".env"))
	if err != nil {
		t.Fatal(err)
	}
	for key, value := range map[string]string{
		"FLEET_MYSQL_ROOT_PASSWORD":       "changeme",
		"FLEET_MYSQL_PASSWORD":            "fleetpass",
		"FLEET_COMMS_MYSQL_ROOT_PASSWORD": "changeme",
		"FLEET_AGENT_IDENTITY_KEY":        strings.Repeat("A", 43),
		"FLEET_COMMS_JOURNAL_KEY":         strings.Repeat("B", 43),
		"FLEET_COMMS_ENABLED":             "true",
		"TELEGRAM_CTO_BOT_TOKEN":          "fixture-a",
	} {
		if err := e.Set(key, value); err != nil {
			t.Fatal(err)
		}
	}
	if err := BootstrapEnv(e, dir, false); err != nil {
		t.Fatal(err)
	}
	if e.Get("FLEET_MYSQL_ROOT_PASSWORD") != "changeme" || e.Get("FLEET_MYSQL_PASSWORD") != "fleetpass" ||
		e.Get("FLEET_COMMS_MYSQL_ROOT_PASSWORD") != "changeme" || e.Get("FLEET_COMMS_JOURNAL_KEY") != strings.Repeat("B", 43) {
		t.Fatal("upgrade changed existing secrets")
	}
	if e.Has("PROVIDERRELOGIN__ENABLED") {
		t.Fatal("upgrade must leave browser provider sign-in to the operator")
	}
	if got := e.Get("FLEET_PROFILES"); got != "voice,browser,temporal-ui,telegram" {
		t.Fatalf("unexpected profiles: %q", got)
	}
	if err := e.Set("FLEET_PROFILES", ""); err != nil {
		t.Fatal(err)
	}
	if err := BootstrapEnv(e, dir, false); err != nil {
		t.Fatal(err)
	}
	if got := e.Get("FLEET_PROFILES"); got != "" {
		t.Fatal("operator's empty profile list was overwritten")
	}
}

func TestInitEnvironmentRefusesUnusableValuesWithoutEchoingThem(t *testing.T) {
	long := strings.Repeat("k", 40)
	for _, tc := range []struct{ name, value, want string }{
		{"PHLEET_SETUP_KEY", strings.Repeat("k", 31), "at least 32 characters"},
		{"PHLEET_SETUP_KEY", long + "$HOME", "must not contain"},
		{"PHLEET_SETUP_KEY", "#" + long, "must not contain"},
		{"PHLEET_SETUP_KEY", `"` + long + `"`, "must not contain"},
		{"PHLEET_SETUP_KEY", long + " x", "must not contain"},
		{"PHLEET_SETUP_KEY", long + "\nFLEET_BASE_DIR=/", "must not contain"},
		{"PHLEET_SETUP_KEY", long + "é", "must not contain"},
		{"FLEET_DASHBOARD_BIND_ADDRESS", "127.0.0.1:3700", "must be an IP address"},
		{"FLEET_ORCHESTRATOR_BIND_ADDRESS", "localhost", "must be an IP address"},
	} {
		env, _ := envfile.Load(filepath.Join(t.TempDir(), ".env"))
		err := ApplyInitEnvironment(env, true, func(name string) (string, bool) {
			if name == tc.name {
				return tc.value, true
			}
			return "", false
		})
		if err == nil || !strings.Contains(err.Error(), tc.want) || strings.Contains(err.Error(), tc.value) {
			t.Errorf("%s=%q: got %v, want %q without the value", tc.name, tc.value, err, tc.want)
		}
		if env.Has(tc.name) || env.Has("ORCHESTRATOR_AUTH_TOKEN") {
			t.Errorf("%s=%q: a refused value was kept", tc.name, tc.value)
		}
	}
}

func TestUpgradeRefusesMissingOrInvalidSigningKeys(t *testing.T) {
	dir := t.TempDir()
	for _, key := range []string{"FLEET_AGENT_IDENTITY_KEY", "FLEET_COMMS_JOURNAL_KEY"} {
		for _, bad := range []string{"", "not-a-valid-key"} {
			e, err := envfile.Load(filepath.Join(dir, ".env"))
			if err != nil {
				t.Fatal(err)
			}
			for name, value := range map[string]string{
				"FLEET_AGENT_IDENTITY_KEY":    strings.Repeat("A", 43),
				"FLEET_COMMS_JOURNAL_KEY":     strings.Repeat("A", 43),
				"FLEET_COMMS_ENABLED":         "true",
				"FLEET_COMMS_CONVERSATION_DB": "fixture",
			} {
				if err := e.Set(name, value); err != nil {
					t.Fatal(err)
				}
			}
			if err := e.Set(key, bad); err != nil {
				t.Fatal(err)
			}
			err = BootstrapEnv(e, dir, false)
			if err == nil || !strings.Contains(err.Error(), key) || e.Get(key) != bad {
				t.Fatalf("invalid %s not refused", key)
			}
		}
	}
}

func TestAuthOnlyCommsUpgradeDoesNotRequireOrCreateJournalKey(t *testing.T) {
	dir := t.TempDir()
	env, err := envfile.Load(filepath.Join(dir, ".env"))
	if err != nil {
		t.Fatal(err)
	}
	if err := env.Set("FLEET_AGENT_IDENTITY_KEY", strings.Repeat("A", 43)); err != nil {
		t.Fatal(err)
	}
	if err := env.Set("FLEET_COMMS_ENABLED", "true"); err != nil {
		t.Fatal(err)
	}
	if err := BootstrapEnv(env, dir, false); err != nil {
		t.Fatal(err)
	}
	if env.Has("FLEET_COMMS_JOURNAL_KEY") {
		t.Fatal("auth-only upgrade created a journal key")
	}
}

func TestUpgradeKeepsPaddedJournalKeyButRejectsPaddedAgentKey(t *testing.T) {
	dir := t.TempDir()
	env, err := envfile.Load(filepath.Join(dir, ".env"))
	if err != nil {
		t.Fatal(err)
	}
	raw := strings.Repeat("A", 43)
	padded := raw + "="
	for key, value := range map[string]string{
		"FLEET_AGENT_IDENTITY_KEY":    raw,
		"FLEET_COMMS_JOURNAL_KEY":     padded,
		"FLEET_COMMS_ENABLED":         "true",
		"FLEET_COMMS_CONVERSATION_DB": "fixture",
	} {
		if err := env.Set(key, value); err != nil {
			t.Fatal(err)
		}
	}
	if err := BootstrapEnv(env, dir, false); err != nil {
		t.Fatal(err)
	}
	if env.Get("FLEET_COMMS_JOURNAL_KEY") != padded {
		t.Fatal("upgrade changed the journal key")
	}
	if err := env.Set("FLEET_AGENT_IDENTITY_KEY", padded); err != nil {
		t.Fatal(err)
	}
	if err := BootstrapEnv(env, dir, false); err == nil || !strings.Contains(err.Error(), "FLEET_AGENT_IDENTITY_KEY") {
		t.Fatalf("padded identity key not refused: %v", err)
	}
}
