package profiles

import (
	"os"
	"path/filepath"
	"reflect"
	"testing"

	"github.com/anurmatov/phleet/cli/internal/envfile"
)

func loadFromString(t *testing.T, content string) *envfile.File {
	t.Helper()
	p := filepath.Join(t.TempDir(), ".env")
	if err := os.WriteFile(p, []byte(content), 0o600); err != nil {
		t.Fatal(err)
	}
	f, err := envfile.Load(p)
	if err != nil {
		t.Fatal(err)
	}
	return f
}

func TestResolveProfiles(t *testing.T) {
	cases := []struct {
		name    string
		env     string
		want    []string
		wantErr bool
	}{
		{name: "empty", env: "", want: nil},
		{name: "comms disabled ignores invalid media store", env: "FLEET_COMMS_ENABLED=false\nFLEET_COMMS_MEDIA_ENDPOINT=http://x\nFLEET_COMMS_MEDIA_STORE=bad\n", want: nil},
		{name: "comms text only", env: "FLEET_COMMS_ENABLED=true\nFLEET_COMMS_MEDIA_STORE=invalid\n", want: []string{"comms"}},
		{name: "comms seaweedfs", env: "FLEET_COMMS_ENABLED=true\nFLEET_COMMS_MEDIA_ENDPOINT=http://store\nFLEET_COMMS_MEDIA_STORE=seaweedfs\n", want: []string{"comms", "comms-media-seaweedfs"}},
		{name: "comms minio", env: "FLEET_COMMS_ENABLED=true\nFLEET_COMMS_MEDIA_ENDPOINT=http://store\nFLEET_COMMS_MEDIA_STORE=minio\n", want: []string{"comms", "comms-media"}},
		{name: "comms invalid media store", env: "FLEET_COMMS_ENABLED=true\nFLEET_COMMS_MEDIA_ENDPOINT=http://store\nFLEET_COMMS_MEDIA_STORE=bad\n", wantErr: true},
		{name: "secrets strict true", env: "FLEET_SECRETS_ENABLED='TRUE'\n", want: []string{"secrets"}},
		{name: "secrets invalid refused", env: "FLEET_SECRETS_ENABLED=yes\n", wantErr: true},
		{name: "extra profiles", env: "FLEET_COMMS_ENABLED=true\nFLEET_PROFILES=telegram,voice,browser\n", want: []string{"comms", "telegram", "voice", "browser"}},
		{name: "unknown profile refused", env: "FLEET_PROFILES=bogus\n", wantErr: true},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			f := loadFromString(t, tc.env)
			got, err := Resolve(f)
			if tc.wantErr {
				if err == nil {
					t.Fatalf("expected error, got %v", got)
				}
				return
			}
			if err != nil {
				t.Fatalf("unexpected error: %v", err)
			}
			if !reflect.DeepEqual(got, tc.want) {
				t.Fatalf("got %v, want %v", got, tc.want)
			}
		})
	}
}

func TestBackfillAndEnableMedia(t *testing.T) {
	legacy := loadFromString(t, "FLEET_COMMS_MEDIA_ENDPOINT=http://comms-minio:9000\n")
	changed, err := BackfillMediaStore(legacy)
	if err != nil || !changed || legacy.Get("FLEET_COMMS_MEDIA_STORE") != "minio" {
		t.Fatalf("backfill failed: changed=%v err=%v val=%q", changed, err, legacy.Get("FLEET_COMMS_MEDIA_STORE"))
	}

	fresh := loadFromString(t, "")
	if err := Enable(fresh, "comms-media"); err != nil {
		t.Fatal(err)
	}
	if fresh.Get("FLEET_COMMS_MEDIA_STORE") != "seaweedfs" ||
		fresh.Get("FLEET_COMMS_MEDIA_ENDPOINT") != "http://comms-seaweedfs:8333" ||
		fresh.Get("FLEET_COMMS_SEAWEEDFS_SIGNING_KEY") == "" ||
		fresh.Get("FLEET_COMMS_CONVERSATION_DB") == "" {
		t.Fatalf("expected seaweedfs + comms keys to be populated")
	}
}

func TestEnableDisableOptionalProfiles(t *testing.T) {
	f := loadFromString(t, "")
	if err := Enable(f, "voice"); err != nil {
		t.Fatal(err)
	}
	if err := Enable(f, "telegram"); err != nil {
		t.Fatal(err)
	}
	if got := f.Get("FLEET_PROFILES"); got != "telegram,voice" {
		t.Fatalf("got %q, want telegram,voice", got)
	}
	if err := Disable(f, "voice"); err != nil {
		t.Fatal(err)
	}
	if got := f.Get("FLEET_PROFILES"); got != "telegram" {
		t.Fatalf("got %q, want telegram", got)
	}
}
