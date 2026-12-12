package qdrant

import (
	"fmt"
	"regexp"
	"strconv"
	"strings"
)

// Decision is the result of checking whether Qdrant can safely move from
// the host's observed version to the target release pinned by Compose.
type Decision string

const (
	DecisionOK         Decision = "ok"
	DecisionFresh      Decision = "fresh"
	DecisionNoTarget   Decision = "no_target"
	DecisionBadTarget  Decision = "bad_target"
	DecisionUnreadable Decision = "unreadable"
	DecisionVolume     Decision = "volume"
	DecisionTooOld     Decision = "too_old"
	DecisionNewer      Decision = "newer"
)

// ObservationKind describes what Qdrant state currently exists on the Docker host.
type ObservationKind string

const (
	ObservedFresh     ObservationKind = "fresh"
	ObservedVolume    ObservationKind = "volume"
	ObservedContainer ObservationKind = "container"
)

// Observation is what Docker currently reports for Qdrant.
type Observation struct {
	Kind           ObservationKind
	RunningVersion string // populated when Kind == ObservedContainer
}

var semverRe = regexp.MustCompile(`^v?([0-9]+)\.([0-9]+)\.([0-9]+)$`)

func parseVersion(raw string) (major, minor, patch int, ok bool) {
	m := semverRe.FindStringSubmatch(strings.TrimSpace(raw))
	if m == nil {
		return 0, 0, 0, false
	}
	maj, err1 := strconv.Atoi(m[1])
	min, err2 := strconv.Atoi(m[2])
	pat, err3 := strconv.Atoi(m[3])
	if err1 != nil || err2 != nil || err3 != nil {
		return 0, 0, 0, false
	}
	return maj, min, pat, true
}

// ParseTargetFromImages extracts the single qdrant/qdrant:<tag> tag from
// `docker compose config --images qdrant` output. Returns "" if absent or ambiguous.
func ParseTargetFromImages(output string) string {
	var found string
	count := 0
	for _, rawLine := range strings.Split(output, "\n") {
		line := strings.TrimSpace(strings.TrimRight(rawLine, "\r"))
		if strings.HasPrefix(line, "qdrant/qdrant:") {
			if line != found {
				found = line
				count++
			}
		}
	}
	if count != 1 {
		return ""
	}
	return strings.TrimPrefix(found, "qdrant/qdrant:")
}

// Decide enforces Qdrant's upgrade rules: at most +1 minor step, never backwards,
// fail closed when host state exists and either side is unreadable.
func Decide(obs Observation, target string) (Decision, bool) {
	target = strings.TrimSpace(target)
	if target == "" {
		if obs.Kind == ObservedFresh {
			return DecisionFresh, true
		}
		return DecisionNoTarget, false
	}

	tMaj, tMin, tPat, ok := parseVersion(target)
	if !ok {
		return DecisionBadTarget, false
	}

	switch obs.Kind {
	case ObservedFresh:
		return DecisionFresh, true
	case ObservedVolume:
		return DecisionVolume, false
	case ObservedContainer:
	default:
		return DecisionUnreadable, false
	}

	rMaj, rMin, rPat, ok := parseVersion(obs.RunningVersion)
	if !ok {
		return DecisionUnreadable, false
	}

	if rMaj > tMaj {
		return DecisionNewer, false
	}
	if rMaj < tMaj {
		return DecisionTooOld, false
	}
	if rMin > tMin {
		return DecisionNewer, false
	}
	if rMin == tMin {
		if rPat > tPat {
			return DecisionNewer, false
		}
		return DecisionOK, true
	}
	if rMin == tMin-1 {
		return DecisionOK, true
	}
	return DecisionTooOld, false
}

// RefusalMessage produces an actionable operator explanation when Decide returns false.
func RefusalMessage(dec Decision, obs Observation, target, project string) string {
	var b strings.Builder
	switch dec {
	case DecisionNoTarget:
		fmt.Fprintf(&b, "This host has a Qdrant container or storage, and 'docker compose config' did not name a Qdrant release.\n")
	case DecisionBadTarget:
		fmt.Fprintf(&b, "The next start would run qdrant/qdrant:%s, which is not one full release (expected e.g. v1.20.0).\n", target)
	case DecisionTooOld:
		fmt.Fprintf(&b, "Qdrant on this host is %s and the next start would run %s.\n", obs.RunningVersion, target)
		fmt.Fprintf(&b, "Qdrant moves one minor release at a time. Set FLEET_QDRANT_VERSION in .env to the next minor after %s, run phleet upgrade, and repeat until it reaches the pin.\n", obs.RunningVersion)
	case DecisionNewer:
		fmt.Fprintf(&b, "Qdrant on this host is %s and the next start would run %s, which is older.\n", obs.RunningVersion, target)
		fmt.Fprintf(&b, "Qdrant does not downgrade. Set FLEET_QDRANT_VERSION=%s in .env and run again.\n", obs.RunningVersion)
	case DecisionUnreadable:
		fmt.Fprintf(&b, "A qdrant container exists, but its image label org.opencontainers.image.version is %q, and the next start would run %s.\n", obs.RunningVersion, target)
	case DecisionVolume:
		fmt.Fprintf(&b, "Qdrant storage exists (volume %s_qdrant_data) without a qdrant container, so the version that wrote it cannot be checked before starting %s.\n", project, target)
	}
	if dec == DecisionUnreadable || dec == DecisionVolume {
		fmt.Fprintf(&b, "Or drop the vector index and let fleet-memory rebuild it from memories/: docker rm -f qdrant; docker volume rm %s_qdrant_data\n", project)
	}
	b.WriteString("Nothing was stopped or started. See docs/upgrading/internal-ports-loopback.md.")
	return b.String()
}
