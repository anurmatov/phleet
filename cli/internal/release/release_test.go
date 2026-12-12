package release

import (
	"net/http"
	"net/http/httptest"
	"testing"
)

func TestValidTag(t *testing.T) {
	for _, ok := range []string{"v0.1.0", "v1.2.3", "v0.1.0-rc.1", "v10.0.2-rc.0"} {
		if !ValidTag(ok) {
			t.Fatalf("expected %q to be valid", ok)
		}
	}
	for _, bad := range []string{"", "0.1.0", "v01.0.0", "latest", "v1.0.0-alpha.1", "v1.0"} {
		if ValidTag(bad) {
			t.Fatalf("expected %q to be invalid", bad)
		}
	}
}

func TestFetchLatest(t *testing.T) {
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_, _ = w.Write([]byte(`{"tag_name":"v0.2.0","draft":false,"prerelease":false}`))
	}))
	defer srv.Close()
	got, err := FetchLatest(srv.URL)
	if err != nil || got != "v0.2.0" {
		t.Fatalf("FetchLatest = (%q, %v), want (v0.2.0, nil)", got, err)
	}
}
