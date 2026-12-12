package browser

import (
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

func mapEnv(values map[string]string) func(string) string {
	return func(key string) string { return values[key] }
}

func TestCanOpen(t *testing.T) {
	cases := []struct {
		name string
		goos string
		env  map[string]string
		want bool
	}{
		{"darwin desktop", "darwin", nil, true},
		{"darwin over ssh", "darwin", map[string]string{"SSH_CONNECTION": "1.2.3.4 1 5.6.7.8 22"}, false},
		{"darwin in ci", "darwin", map[string]string{"CI": "true"}, false},
		{"windows desktop", "windows", nil, true},
		{"windows ssh tty", "windows", map[string]string{"SSH_TTY": "/dev/pts/0"}, false},
		{"linux headless", "linux", nil, false},
		{"linux x11", "linux", map[string]string{"DISPLAY": ":0"}, true},
		{"linux wayland", "linux", map[string]string{"WAYLAND_DISPLAY": "wayland-0"}, true},
		{"linux x11 over ssh", "linux", map[string]string{"DISPLAY": "localhost:10.0", "SSH_CLIENT": "1.2.3.4 1 22"}, false},
		{"unsupported os", "freebsd", map[string]string{"DISPLAY": ":0"}, false},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			if got := CanOpen(tc.goos, mapEnv(tc.env)); got != tc.want {
				t.Fatalf("CanOpen(%q, %v) = %v, want %v", tc.goos, tc.env, got, tc.want)
			}
		})
	}
}

func TestCommandFor(t *testing.T) {
	url := "http://localhost:3700/#signin=syntheticCodeValue123456"

	name, args, err := commandFor("darwin", url)
	if err != nil || name != "open" || len(args) != 1 || args[0] != url {
		t.Fatalf("darwin: got (%q, %v, %v)", name, args, err)
	}

	name, args, err = commandFor("linux", url)
	if err != nil || name != "xdg-open" || len(args) != 1 || args[0] != url {
		t.Fatalf("linux: got (%q, %v, %v)", name, args, err)
	}

	name, args, err = commandFor("windows", url)
	if err != nil || name != "rundll32" || len(args) != 2 || args[0] != "url.dll,FileProtocolHandler" || args[1] != url {
		t.Fatalf("windows: got (%q, %v, %v)", name, args, err)
	}

	if _, _, err := commandFor("plan9", url); err == nil {
		t.Fatal("expected unsupported OS error")
	}

	for _, bad := range []string{"javascript:alert(1)", "file:///etc/passwd", ""} {
		if _, _, err := commandFor("darwin", bad); err == nil {
			t.Fatalf("expected error for non-HTTP URL %q", bad)
		}
	}
}

// stubLauncher writes an executable that ignores its URL argument and runs script.
func stubLauncher(t *testing.T, script string) string {
	t.Helper()
	if runtime.GOOS == "windows" {
		t.Skip("shell stub launchers are POSIX-only")
	}
	path := filepath.Join(t.TempDir(), "xdg-open")
	if err := os.WriteFile(path, []byte("#!/bin/sh\n"+script+"\n"), 0o755); err != nil {
		t.Fatal(err)
	}
	return path
}

// #698 review: a launcher that starts and exits with an error is a failure, never "Opened".
func TestStartReportsALauncherThatExitsWithAnError(t *testing.T) {
	url := "http://localhost:3700/#signin=syntheticCodeValue123456"
	err := start(exec.Command(stubLauncher(t, "exit 3"), url), time.Second)
	if err == nil || !strings.Contains(err.Error(), "xdg-open failed (exit status 3)") {
		t.Fatalf("expected the launcher's exit status, got %v", err)
	}
	if strings.Contains(err.Error(), "signin") {
		t.Fatalf("the error must not carry the URL: %v", err)
	}
}

func TestStartAcceptsALauncherThatSucceedsOrKeepsRunning(t *testing.T) {
	url := "http://localhost:3700/"
	if err := start(exec.Command(stubLauncher(t, "exit 0"), url), time.Second); err != nil {
		t.Fatalf("a launcher that exits 0 succeeded, got %v", err)
	}
	cmd := exec.Command(stubLauncher(t, "sleep 5"), url)
	began := time.Now()
	if err := start(cmd, 100*time.Millisecond); err != nil {
		t.Fatalf("a launcher still running after the grace handed the URL over, got %v", err)
	}
	if elapsed := time.Since(began); elapsed > 2*time.Second {
		t.Fatalf("start blocked on a running launcher for %s", elapsed)
	}
	_ = cmd.Process.Kill()
}

func TestStartReportsALauncherThatCannotStart(t *testing.T) {
	err := start(exec.Command(filepath.Join(t.TempDir(), "missing-launcher"), "http://localhost:3700/"), time.Second)
	if err == nil || !strings.Contains(err.Error(), "could not start missing-launcher") {
		t.Fatalf("expected a start failure, got %v", err)
	}
}
