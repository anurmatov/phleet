package browser

import (
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"time"
)

// CanOpenHost reports whether the current process appears to be running in a local desktop
// session capable of launching a web browser (not SSH, not CI, and with a display on Linux).
func CanOpenHost() bool {
	return CanOpen(runtime.GOOS, os.Getenv)
}

// CanOpen determines whether a browser should be opened automatically for the given OS and env.
func CanOpen(goos string, getenv func(string) string) bool {
	for _, key := range []string{"SSH_CONNECTION", "SSH_CLIENT", "SSH_TTY", "CI"} {
		if strings.TrimSpace(getenv(key)) != "" {
			return false
		}
	}
	switch goos {
	case "darwin", "windows":
		return true
	case "linux":
		return strings.TrimSpace(getenv("DISPLAY")) != "" || strings.TrimSpace(getenv("WAYLAND_DISPLAY")) != ""
	default:
		return false
	}
}

// launchGrace is how long Open waits on the launcher. One that exits with an error within it did
// not hand the URL to a browser; one still running then has (xdg-open may stay with the browser).
const launchGrace = 2 * time.Second

// Open launches url in the user's default web browser. A launcher that fails at once is an error.
func Open(url string) error {
	name, args, err := commandFor(runtime.GOOS, url)
	if err != nil {
		return err
	}
	return start(exec.Command(name, args...), launchGrace)
}

// start runs cmd and reports an exit with an error within grace. The error names the launcher
// only: its arguments carry the URL, which may hold a one-time sign-in code.
func start(cmd *exec.Cmd, grace time.Duration) error {
	launcher := filepath.Base(cmd.Path)
	if err := cmd.Start(); err != nil {
		return fmt.Errorf("could not start %s", launcher)
	}
	done := make(chan error, 1)
	go func() { done <- cmd.Wait() }()
	select {
	case err := <-done:
		if err != nil {
			return fmt.Errorf("%s failed (%s)", launcher, exitDescription(err))
		}
		return nil
	case <-time.After(grace):
		return nil
	}
}

func exitDescription(err error) string {
	var exitErr *exec.ExitError
	if errors.As(err, &exitErr) {
		return exitErr.ProcessState.String()
	}
	return "did not complete"
}

func commandFor(goos, rawURL string) (string, []string, error) {
	if !strings.HasPrefix(rawURL, "http://") && !strings.HasPrefix(rawURL, "https://") {
		return "", nil, fmt.Errorf("refusing to open non-HTTP URL")
	}
	switch goos {
	case "darwin":
		return "open", []string{rawURL}, nil
	case "windows":
		// rundll32 passes the URL directly without cmd.exe metacharacter interpretation.
		return "rundll32", []string{"url.dll,FileProtocolHandler", rawURL}, nil
	case "linux":
		return "xdg-open", []string{rawURL}, nil
	default:
		return "", nil, fmt.Errorf("unsupported OS for opening a browser: %s", goos)
	}
}
