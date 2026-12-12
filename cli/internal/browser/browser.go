package browser

import (
	"fmt"
	"os"
	"os/exec"
	"runtime"
	"strings"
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

// Open launches url in the user's default web browser without blocking on the browser process.
func Open(url string) error {
	name, args, err := commandFor(runtime.GOOS, url)
	if err != nil {
		return err
	}
	cmd := exec.Command(name, args...)
	return cmd.Start()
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
