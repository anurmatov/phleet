package qdrant

import "testing"

func TestDecide(t *testing.T) {
	cases := []struct {
		name   string
		obs    Observation
		target string
		want   Decision
		allow  bool
	}{
		{"fresh empty target", Observation{Kind: ObservedFresh}, "", DecisionFresh, true},
		{"fresh valid target", Observation{Kind: ObservedFresh}, "v1.20.0", DecisionFresh, true},
		{"fresh bad target", Observation{Kind: ObservedFresh}, "latest", DecisionBadTarget, false},
		{"same version", Observation{Kind: ObservedContainer, RunningVersion: "v1.20.0"}, "v1.20.0", DecisionOK, true},
		{"patch upgrade", Observation{Kind: ObservedContainer, RunningVersion: "v1.20.0"}, "v1.20.3", DecisionOK, true},
		{"one minor step", Observation{Kind: ObservedContainer, RunningVersion: "v1.19.2"}, "v1.20.0", DecisionOK, true},
		{"two minor jump refused", Observation{Kind: ObservedContainer, RunningVersion: "v1.18.0"}, "v1.20.0", DecisionTooOld, false},
		{"major jump refused", Observation{Kind: ObservedContainer, RunningVersion: "v0.19.0"}, "v1.0.0", DecisionTooOld, false},
		{"patch downgrade refused", Observation{Kind: ObservedContainer, RunningVersion: "v1.20.2"}, "v1.20.1", DecisionNewer, false},
		{"minor downgrade refused", Observation{Kind: ObservedContainer, RunningVersion: "v1.21.0"}, "v1.20.0", DecisionNewer, false},
		{"unreadable label refused", Observation{Kind: ObservedContainer, RunningVersion: ""}, "v1.20.0", DecisionUnreadable, false},
		{"orphan volume refused", Observation{Kind: ObservedVolume}, "v1.20.0", DecisionVolume, false},
		{"missing target with container refused", Observation{Kind: ObservedContainer, RunningVersion: "v1.20.0"}, "", DecisionNoTarget, false},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got, allow := Decide(tc.obs, tc.target)
			if got != tc.want || allow != tc.allow {
				t.Fatalf("Decide(%+v, %q) = (%s, %v), want (%s, %v)", tc.obs, tc.target, got, allow, tc.want, tc.allow)
			}
		})
	}
}

func TestParseTargetFromImages(t *testing.T) {
	if got := ParseTargetFromImages("qdrant/qdrant:v1.20.0\n"); got != "v1.20.0" {
		t.Fatalf("got %q, want v1.20.0", got)
	}
	if got := ParseTargetFromImages("qdrant/qdrant:v1.19.0\nqdrant/qdrant:v1.20.0\n"); got != "" {
		t.Fatalf("expected empty on ambiguous images, got %q", got)
	}
}
