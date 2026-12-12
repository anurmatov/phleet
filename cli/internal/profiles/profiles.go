package profiles

import (
	"fmt"
	"sort"
	"strings"

	"github.com/anurmatov/phleet/cli/internal/envfile"
)

// OptionalProfiles lists every profile an operator can toggle via `phleet enable/disable`.
var OptionalProfiles = []string{
	"comms",
	"comms-media",
	"telegram",
	"voice",
	"browser",
	"secrets",
	"temporal-ui",
}

var toggleableInEnv = map[string]bool{
	"telegram":    true,
	"voice":       true,
	"browser":     true,
	"temporal-ui": true,
}

// IsValidProfile reports whether name is a supported profile for enable/disable.
func IsValidProfile(name string) bool {
	for _, p := range OptionalProfiles {
		if p == name {
			return true
		}
	}
	return false
}

// Resolve computes the docker compose profile names implied by env.
// Fails closed on malformed FLEET_SECRETS_ENABLED, FLEET_COMMS_MEDIA_STORE, or FLEET_PROFILES.
func Resolve(env *envfile.File) ([]string, error) {
	seen := make(map[string]bool)
	var out []string
	add := func(p string) {
		if !seen[p] {
			seen[p] = true
			out = append(out, p)
		}
	}

	secretsOn, err := envfile.ParseBoolStrict(env.Get("FLEET_SECRETS_ENABLED"))
	if err != nil {
		return nil, fmt.Errorf("FLEET_SECRETS_ENABLED: %w", err)
	}
	if secretsOn {
		add("secrets")
	}

	if env.Has("FLEET_SHARE_STORE") {
		store := strings.TrimSpace(env.Unquoted("FLEET_SHARE_STORE"))
		switch store {
		case "seaweedfs":
			add("share-seaweedfs")
		case "minio":
			add("share-minio")
		default:
			return nil, fmt.Errorf("invalid FLEET_SHARE_STORE=%s; expected seaweedfs or minio", store)
		}
	}

	if strings.EqualFold(env.Unquoted("FLEET_COMMS_ENABLED"), "true") {
		add("comms")
		if strings.TrimSpace(env.Unquoted("FLEET_COMMS_MEDIA_ENDPOINT")) != "" {
			store := strings.TrimSpace(env.Unquoted("FLEET_COMMS_MEDIA_STORE"))
			switch store {
			case "seaweedfs":
				add("comms-media-seaweedfs")
			case "minio":
				add("comms-media")
			default:
				return nil, fmt.Errorf("invalid FLEET_COMMS_MEDIA_STORE=%s; expected seaweedfs or minio", store)
			}
		}
	}

	if raw := strings.TrimSpace(env.Unquoted("FLEET_PROFILES")); raw != "" {
		for _, part := range strings.Split(raw, ",") {
			p := strings.TrimSpace(strings.ToLower(part))
			if p == "" {
				continue
			}
			if !toggleableInEnv[p] {
				return nil, fmt.Errorf("unknown profile %q in FLEET_PROFILES (supported: telegram, voice, browser, temporal-ui)", p)
			}
			add(p)
		}
	}

	return out, nil
}

// ComposeArgs turns profile names into `--profile <p>` CLI arguments for docker compose.
func ComposeArgs(names []string) []string {
	args := make([]string, 0, len(names)*2)
	for _, n := range names {
		args = append(args, "--profile", n)
	}
	return args
}

// BackfillMediaStore records FLEET_COMMS_MEDIA_STORE=minio when an existing deployment
// already configured legacy MinIO media keys without the store selector.
func BackfillMediaStore(env *envfile.File) (bool, error) {
	if env.Has("FLEET_COMMS_MEDIA_STORE") {
		return false, nil
	}
	if strings.TrimSpace(env.Unquoted("FLEET_COMMS_MEDIA_ENDPOINT")) != "" ||
		strings.TrimSpace(env.Unquoted("FLEET_COMMS_MINIO_ROOT_USER")) != "" {
		return true, env.Set("FLEET_COMMS_MEDIA_STORE", "minio")
	}
	return false, nil
}

// Enable turns on a profile in env, generating any required credentials for comms / comms-media.
func Enable(env *envfile.File, name string) error {
	switch name {
	case "comms":
		if err := env.Set("FLEET_COMMS_ENABLED", "true"); err != nil {
			return err
		}
		return EnsureCommsKeys(env)
	case "comms-media":
		if err := env.Set("FLEET_COMMS_ENABLED", "true"); err != nil {
			return err
		}
		if err := EnsureCommsKeys(env); err != nil {
			return err
		}
		return EnableCommsMedia(env)
	case "secrets":
		return env.Set("FLEET_SECRETS_ENABLED", "true")
	case "telegram", "voice", "browser", "temporal-ui":
		return updateProfileList(env, name, true)
	default:
		return fmt.Errorf("unknown profile %q (choose from: %s)", name, strings.Join(OptionalProfiles, ", "))
	}
}

// Disable turns off a profile in env without deleting existing credentials or data.
func Disable(env *envfile.File, name string) error {
	switch name {
	case "comms":
		return env.Set("FLEET_COMMS_ENABLED", "false")
	case "comms-media":
		return env.Set("FLEET_COMMS_MEDIA_ENDPOINT", "")
	case "secrets":
		return env.Set("FLEET_SECRETS_ENABLED", "false")
	case "telegram", "voice", "browser", "temporal-ui":
		return updateProfileList(env, name, false)
	default:
		return fmt.Errorf("unknown profile %q (choose from: %s)", name, strings.Join(OptionalProfiles, ", "))
	}
}

func updateProfileList(env *envfile.File, target string, add bool) error {
	set := make(map[string]bool)
	if raw := strings.TrimSpace(env.Unquoted("FLEET_PROFILES")); raw != "" {
		for _, part := range strings.Split(raw, ",") {
			p := strings.TrimSpace(strings.ToLower(part))
			if p != "" {
				set[p] = true
			}
		}
	}
	if add {
		set[target] = true
	} else {
		delete(set, target)
	}
	var list []string
	for p := range set {
		list = append(list, p)
	}
	sort.Strings(list)
	return env.Set("FLEET_PROFILES", strings.Join(list, ","))
}

// EnsureCommsKeys populates the Fleet.Comms shared key, dual MySQL accounts,
// connection strings, and broker URL if not already configured.
func EnsureCommsKeys(env *envfile.File) error {
	if !env.IsConfigured("FLEET_COMMS_JOURNAL_KEY") {
		key, err := envfile.RandomBase64URL(32)
		if err != nil {
			return err
		}
		if err := env.Set("FLEET_COMMS_JOURNAL_KEY", key); err != nil {
			return err
		}
	}
	if _, err := env.SetIfAbsent("FLEET_COMMS_JOURNAL_ENABLED", "false"); err != nil {
		return err
	}
	if _, err := env.SetIfMissing("FLEET_COMMS_MYSQL_DATABASE", "comms"); err != nil {
		return err
	}
	if !env.IsConfigured("FLEET_COMMS_MYSQL_ROOT_PASSWORD") {
		pw, err := envfile.RandomHex(20)
		if err != nil {
			return err
		}
		if err := env.Set("FLEET_COMMS_MYSQL_ROOT_PASSWORD", pw); err != nil {
			return err
		}
	}
	ddlPw := env.Unquoted("FLEET_COMMS_MYSQL_DDL_PASSWORD")
	if !env.IsConfigured("FLEET_COMMS_MYSQL_DDL_PASSWORD") {
		pw, err := envfile.RandomHex(20)
		if err != nil {
			return err
		}
		ddlPw = pw
		if err := env.Set("FLEET_COMMS_MYSQL_DDL_PASSWORD", ddlPw); err != nil {
			return err
		}
	}
	runtimePw := env.Unquoted("FLEET_COMMS_MYSQL_RUNTIME_PASSWORD")
	if !env.IsConfigured("FLEET_COMMS_MYSQL_RUNTIME_PASSWORD") {
		pw, err := envfile.RandomHex(20)
		if err != nil {
			return err
		}
		runtimePw = pw
		if err := env.Set("FLEET_COMMS_MYSQL_RUNTIME_PASSWORD", runtimePw); err != nil {
			return err
		}
	}
	dbName := env.Unquoted("FLEET_COMMS_MYSQL_DATABASE")
	if dbName == "" {
		dbName = "comms"
	}
	if !env.IsConfigured("FLEET_COMMS_CONVERSATION_DB") {
		dsn := fmt.Sprintf("Server=comms-mysql;Port=3306;Database=%s;User ID=comms_runtime;Password=%s;", dbName, runtimePw)
		if err := env.Set("FLEET_COMMS_CONVERSATION_DB", dsn); err != nil {
			return err
		}
	}
	if !env.IsConfigured("FLEET_COMMS_CONVERSATION_MIGRATION_DB") {
		dsn := fmt.Sprintf("Server=comms-mysql;Port=3306;Database=%s;User ID=comms_ddl;Password=%s;", dbName, ddlPw)
		if err := env.Set("FLEET_COMMS_CONVERSATION_MIGRATION_DB", dsn); err != nil {
			return err
		}
	}
	if _, err := env.SetIfMissing("FLEET_COMMS_BROKER", "amqp://guest:guest@rabbitmq:5672/"); err != nil {
		return err
	}
	return nil
}

// EnableCommsMedia configures pinned SeaweedFS (or preserves existing MinIO) for archived journal media.
func EnableCommsMedia(env *envfile.File) error {
	store := strings.TrimSpace(env.Unquoted("FLEET_COMMS_MEDIA_STORE"))
	switch store {
	case "":
		if env.Has("FLEET_COMMS_MEDIA_STORE") {
			return fmt.Errorf("invalid FLEET_COMMS_MEDIA_STORE=; expected seaweedfs or minio")
		}
		store = "seaweedfs"
		if err := env.Set("FLEET_COMMS_MEDIA_STORE", store); err != nil {
			return err
		}
	case "seaweedfs", "minio":
	default:
		return fmt.Errorf("invalid FLEET_COMMS_MEDIA_STORE=%s; expected seaweedfs or minio", store)
	}

	endpoint := "http://comms-seaweedfs:8333"
	if store == "minio" {
		endpoint = "http://comms-minio:9000"
	}
	if _, err := env.SetIfMissing("FLEET_COMMS_MEDIA_ENDPOINT", endpoint); err != nil {
		return err
	}
	if _, err := env.SetIfAbsent("FLEET_COMMS_MEDIA_BUCKET", "comms-journal"); err != nil {
		return err
	}
	if !env.IsConfigured("FLEET_COMMS_MEDIA_ACCESS_KEY") {
		ak, err := envfile.RandomHex(16)
		if err != nil {
			return err
		}
		if err := env.Set("FLEET_COMMS_MEDIA_ACCESS_KEY", ak); err != nil {
			return err
		}
	}
	if !env.IsConfigured("FLEET_COMMS_MEDIA_SECRET_KEY") {
		sk, err := envfile.RandomHex(24)
		if err != nil {
			return err
		}
		if err := env.Set("FLEET_COMMS_MEDIA_SECRET_KEY", sk); err != nil {
			return err
		}
	}
	if store == "seaweedfs" && !env.IsConfigured("FLEET_COMMS_SEAWEEDFS_SIGNING_KEY") {
		sig, err := envfile.RandomHex(32)
		if err != nil {
			return err
		}
		if err := env.Set("FLEET_COMMS_SEAWEEDFS_SIGNING_KEY", sig); err != nil {
			return err
		}
	}
	return nil
}

// EnsureShareStoreKeys generates non-placeholder MINIO_* credentials and, for SeaweedFS,
// the 64-hex FLEET_SHARE_SEAWEEDFS_SIGNING_KEY if missing.
func EnsureShareStoreKeys(env *envfile.File, store string) error {
	if !env.IsConfigured("MINIO_ACCESS_KEY") {
		ak, err := envfile.RandomHex(16)
		if err != nil {
			return err
		}
		if err := env.Set("MINIO_ACCESS_KEY", ak); err != nil {
			return err
		}
	}
	if !env.IsConfigured("MINIO_SECRET_KEY") {
		sk, err := envfile.RandomHex(24)
		if err != nil {
			return err
		}
		if err := env.Set("MINIO_SECRET_KEY", sk); err != nil {
			return err
		}
	}
	if store == "seaweedfs" && !env.IsConfigured("FLEET_SHARE_SEAWEEDFS_SIGNING_KEY") {
		sig, err := envfile.RandomHex(32)
		if err != nil {
			return err
		}
		if err := env.Set("FLEET_SHARE_SEAWEEDFS_SIGNING_KEY", sig); err != nil {
			return err
		}
	}
	return nil
}
