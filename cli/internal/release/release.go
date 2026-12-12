package release

import (
	"encoding/json"
	"fmt"
	"net/http"
	"regexp"
	"strings"
	"time"
)

const DefaultLatestURL = "https://api.github.com/repos/anurmatov/phleet/releases/latest"

var tagRe = regexp.MustCompile(`^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-rc\.(0|[1-9][0-9]*))?$`)

// ValidTag reports whether tag matches Phleet's release tag grammar (vX.Y.Z or vX.Y.Z-rc.N).
func ValidTag(tag string) bool {
	return tagRe.MatchString(strings.TrimSpace(tag))
}

// FetchLatest queries GitHub Releases for the latest non-draft, non-prerelease tag.
func FetchLatest(endpoint string) (string, error) {
	if endpoint == "" {
		endpoint = DefaultLatestURL
	}
	client := &http.Client{Timeout: 15 * time.Second}
	req, err := http.NewRequest(http.MethodGet, endpoint, nil)
	if err != nil {
		return "", err
	}
	req.Header.Set("Accept", "application/vnd.github+json")
	req.Header.Set("User-Agent", "phleet-cli")
	resp, err := client.Do(req)
	if err != nil {
		return "", fmt.Errorf("fetching latest release: %w", err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return "", fmt.Errorf("GitHub releases API returned HTTP %d", resp.StatusCode)
	}
	var payload struct {
		TagName    string `json:"tag_name"`
		Draft      bool   `json:"draft"`
		Prerelease bool   `json:"prerelease"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&payload); err != nil {
		return "", fmt.Errorf("parsing release response: %w", err)
	}
	if payload.Draft || payload.Prerelease || strings.Contains(payload.TagName, "-") || !ValidTag(payload.TagName) {
		return "", fmt.Errorf("latest release tag %q is not a stable release", payload.TagName)
	}
	return payload.TagName, nil
}
