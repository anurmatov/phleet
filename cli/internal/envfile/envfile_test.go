package envfile

import (
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

func TestLoadSetSaveRoundTripPreservesCommentsAndOrder(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, ".env")
	initial := "# header comment\nFOO=bar\n# keep me\nBAZ=old\n"
	if err := os.WriteFile(path, []byte(initial), 0o600); err != nil {
		t.Fatal(err)
	}

	f, err := Load(path)
	if err != nil {
		t.Fatal(err)
	}
	if err := f.Set("BAZ", "new"); err != nil {
		t.Fatal(err)
	}
	if err := f.Set("ADDED", "123"); err != nil {
		t.Fatal(err)
	}
	if err := f.Save(path); err != nil {
		t.Fatal(err)
	}

	gotBytes, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	want := "# header comment\nFOO=bar\n# keep me\nBAZ=new\nADDED=123\n"
	if string(gotBytes) != want {
		t.Fatalf("got:\n%s\nwant:\n%s", string(gotBytes), want)
	}
}

func TestRejectsNewlinesAndInvalidKeys(t *testing.T) {
	f := &File{vals: map[string]string{}}
	if err := f.Set("bad-key", "v"); err == nil {
		t.Fatal("expected invalid key error")
	}
	if err := f.Set("GOOD_KEY", "line1\nline2"); err == nil {
		t.Fatal("expected newline rejection")
	}
}

func TestParseBoolStrict(t *testing.T) {
	valid := []struct {
		in   string
		want bool
	}{
		{"", false},
		{"false", false},
		{"FALSE", false},
		{"true", true},
		{"TRUE", true},
		{"True", true},
		{`"true"`, true},
		{`'TRUE'`, true},
		{"  true \r", true},
	}
	for _, tc := range valid {
		got, err := ParseBoolStrict(tc.in)
		if err != nil || got != tc.want {
			t.Fatalf("ParseBoolStrict(%q) = (%v, %v), want (%v, nil)", tc.in, got, err, tc.want)
		}
	}
	for _, bad := range []string{"yes", "1", "on", "tru", `"true`, "true # note", "truefalse"} {
		if _, err := ParseBoolStrict(bad); err == nil {
			t.Fatalf("ParseBoolStrict(%q) expected error", bad)
		}
	}
}

func TestRandomHelpers(t *testing.T) {
	h, err := RandomHex(32)
	if err != nil || len(h) != 64 {
		t.Fatalf("RandomHex(32) = %q, %v", h, err)
	}
	b, err := RandomBase64URL(48)
	if err != nil || len(b) != 64 || strings.Contains(b, "=") {
		t.Fatalf("RandomBase64URL(48) = %q, %v", b, err)
	}
}

func TestExistingEnvWriteKeepsInodeAndMakesFilePrivate(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Unix permissions")
	}
	path := filepath.Join(t.TempDir(), "fixture")
	if err := os.WriteFile(path, []byte("EXAMPLE=fixture\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.Chmod(path, 0o644); err != nil {
		t.Fatal(err)
	}
	before, err := os.Stat(path)
	if err != nil {
		t.Fatal(err)
	}
	env, err := Load(path)
	if err != nil {
		t.Fatal(err)
	}
	if err := env.Set("EXAMPLE", "updated"); err != nil {
		t.Fatal(err)
	}
	err = env.Save(path)
	if err != nil {
		t.Fatal(err)
	}
	after, err := os.Stat(path)
	if err != nil {
		t.Fatal(err)
	}
	if !os.SameFile(before, after) || after.Mode().Perm() != 0o600 {
		t.Fatalf("file replaced or too permissive: %v", after.Mode().Perm())
	}
}
