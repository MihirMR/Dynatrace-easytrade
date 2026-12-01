package flag

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"testing"

	"github.com/gin-gonic/gin"
)

func init() {
	gin.SetMode(gin.TestMode)
}

func newTestRouter(svc *Service) *gin.Engine {
	r := gin.New()
	h := NewHandler(svc)
	r.GET("/v1/flags", h.GetAll)
	r.GET("/v1/flags/:flagId", h.GetByID)
	r.PUT("/v1/flags/:flagId", h.Update)
	return r
}

func TestGetByID_found_200(t *testing.T) {
	r := newTestRouter(NewService(testFlags()))
	w := httptest.NewRecorder()
	req, _ := http.NewRequest(http.MethodGet, "/v1/flags/FLAG_1", nil)
	r.ServeHTTP(w, req)
	if w.Code != http.StatusOK {
		t.Errorf("expected 200, got %d", w.Code)
	}
	var f Flag
	if err := json.Unmarshal(w.Body.Bytes(), &f); err != nil {
		t.Fatalf("failed to unmarshal response: %v", err)
	}
	if f.ID != "FLAG_1" {
		t.Errorf("expected FLAG_1, got %s", f.ID)
	}
}

func TestGetByID_notFound_404(t *testing.T) {
	r := newTestRouter(NewService(testFlags()))
	w := httptest.NewRecorder()
	req, _ := http.NewRequest(http.MethodGet, "/v1/flags/MISSING", nil)
	r.ServeHTTP(w, req)
	if w.Code != http.StatusNotFound {
		t.Errorf("expected 404, got %d", w.Code)
	}
}

func TestGetAll_noTag_200(t *testing.T) {
	r := newTestRouter(NewService(testFlags()))
	w := httptest.NewRecorder()
	req, _ := http.NewRequest(http.MethodGet, "/v1/flags", nil)
	r.ServeHTTP(w, req)
	if w.Code != http.StatusOK {
		t.Errorf("expected 200, got %d", w.Code)
	}
	var container FlagContainer
	if err := json.Unmarshal(w.Body.Bytes(), &container); err != nil {
		t.Fatalf("failed to unmarshal: %v", err)
	}
	if len(container.Results) != 3 {
		t.Errorf("expected 3 flags, got %d", len(container.Results))
	}
}

func TestGetAll_withTag_200(t *testing.T) {
	r := newTestRouter(NewService(testFlags()))
	w := httptest.NewRecorder()
	req, _ := http.NewRequest(http.MethodGet, "/v1/flags?tag=config", nil)
	r.ServeHTTP(w, req)
	if w.Code != http.StatusOK {
		t.Errorf("expected 200, got %d", w.Code)
	}
	var container FlagContainer
	if err := json.Unmarshal(w.Body.Bytes(), &container); err != nil {
		t.Fatalf("failed to unmarshal: %v", err)
	}
	if len(container.Results) != 2 {
		t.Errorf("expected 2 config flags, got %d", len(container.Results))
	}
}

func TestGetAll_unknownTag_200EmptyResults(t *testing.T) {
	r := newTestRouter(NewService(testFlags()))
	w := httptest.NewRecorder()
	req, _ := http.NewRequest(http.MethodGet, "/v1/flags?tag=no_such_tag", nil)
	r.ServeHTTP(w, req)
	if w.Code != http.StatusOK {
		t.Errorf("expected 200, got %d", w.Code)
	}
	var container FlagContainer
	if err := json.Unmarshal(w.Body.Bytes(), &container); err != nil {
		t.Fatalf("failed to unmarshal: %v", err)
	}
	if len(container.Results) != 0 {
		t.Errorf("expected 0 flags, got %d", len(container.Results))
	}
}

func TestUpdate_success_200(t *testing.T) {
	r := newTestRouter(NewService(testFlags()))
	w := httptest.NewRecorder()
	body := bytes.NewBufferString(`{"enabled": false}`)
	req, _ := http.NewRequest(http.MethodPut, "/v1/flags/FLAG_1", body)
	req.Header.Set("Content-Type", "application/json")
	r.ServeHTTP(w, req)
	if w.Code != http.StatusOK {
		t.Errorf("expected 200, got %d", w.Code)
	}
	var f Flag
	if err := json.Unmarshal(w.Body.Bytes(), &f); err != nil {
		t.Fatalf("failed to unmarshal: %v", err)
	}
	if f.Enabled != false {
		t.Error("expected enabled to be false")
	}
}

func TestUpdate_nonModifiable_400(t *testing.T) {
	r := newTestRouter(NewService(testFlags()))
	w := httptest.NewRecorder()
	body := bytes.NewBufferString(`{"enabled": false}`)
	req, _ := http.NewRequest(http.MethodPut, "/v1/flags/FLAG_3", body)
	req.Header.Set("Content-Type", "application/json")
	r.ServeHTTP(w, req)
	if w.Code != http.StatusBadRequest {
		t.Errorf("expected 400, got %d", w.Code)
	}
}

func TestUpdate_notFound_404(t *testing.T) {
	r := newTestRouter(NewService(testFlags()))
	w := httptest.NewRecorder()
	body := bytes.NewBufferString(`{"enabled": false}`)
	req, _ := http.NewRequest(http.MethodPut, "/v1/flags/MISSING", body)
	req.Header.Set("Content-Type", "application/json")
	r.ServeHTTP(w, req)
	if w.Code != http.StatusNotFound {
		t.Errorf("expected 404, got %d", w.Code)
	}
}

func hyphenatedIDTestFlags() map[string]*Flag {
	return map[string]*Flag{
		"portfolio-insights-enabled": {ID: "portfolio-insights-enabled", Enabled: false, Name: "Portfolio insights", Description: "Test portfolio insights flag", IsModifiable: true, Tag: "feature"},
	}
}

func TestGetByID_hyphenatedID_200(t *testing.T) {
	r := newTestRouter(NewService(hyphenatedIDTestFlags()))
	w := httptest.NewRecorder()
	req, _ := http.NewRequest(http.MethodGet, "/v1/flags/portfolio-insights-enabled", nil)
	r.ServeHTTP(w, req)
	if w.Code != http.StatusOK {
		t.Errorf("expected 200, got %d", w.Code)
	}
	var f Flag
	if err := json.Unmarshal(w.Body.Bytes(), &f); err != nil {
		t.Fatalf("failed to unmarshal response: %v", err)
	}
	if f.ID != "portfolio-insights-enabled" {
		t.Errorf("expected portfolio-insights-enabled, got %s", f.ID)
	}
}

// hyphenatedIDToggleRequest serves one request for portfolio-insights-enabled
// on r and returns the decoded flag. A JSON body is sent when body is not
// empty. It stops the test on a non-200 status, an undecodable body or another
// flag id, because every later step of the toggle sequence builds on this one.
func hyphenatedIDToggleRequest(t *testing.T, r *gin.Engine, step, method, body string) Flag {
	t.Helper()
	req, err := http.NewRequest(method, "/v1/flags/portfolio-insights-enabled", bytes.NewBufferString(body))
	if err != nil {
		t.Fatalf("%s: building the request: %v", step, err)
	}
	if body != "" {
		req.Header.Set("Content-Type", "application/json")
	}
	w := httptest.NewRecorder()
	r.ServeHTTP(w, req)
	if w.Code != http.StatusOK {
		t.Fatalf("%s: expected 200, got %d (body %q)", step, w.Code, w.Body.String())
	}
	var f Flag
	if err := json.Unmarshal(w.Body.Bytes(), &f); err != nil {
		t.Fatalf("%s: failed to unmarshal %q: %v", step, w.Body.String(), err)
	}
	if f.ID != "portfolio-insights-enabled" {
		t.Fatalf("%s: expected id portfolio-insights-enabled, got %q", step, f.ID)
	}
	return f
}

func TestUpdate_hyphenatedID_200(t *testing.T) {
	// The shipped startup settings, whatever the host sets: the flag starts
	// disabled and is modifiable.
	t.Setenv("ENABLE_PORTFOLIO_INSIGHTS", "")
	t.Setenv("ENABLE_MODIFY", "")
	r := newTestRouter(NewService(InitFlags()))

	initial := hyphenatedIDToggleRequest(t, r, "step 1 GET at startup", http.MethodGet, "")
	if initial.Enabled || initial.EnabledAt != nil {
		t.Fatalf("step 1 GET at startup: expected enabled false and no enabledAt, got enabled %t, enabledAt %v", initial.Enabled, initial.EnabledAt)
	}

	enabled := hyphenatedIDToggleRequest(t, r, "step 2 PUT true", http.MethodPut, `{"enabled": true}`)
	if !enabled.Enabled {
		t.Error("step 2 PUT true: expected enabled true in the response")
	}

	afterEnable := hyphenatedIDToggleRequest(t, r, "step 3 GET after PUT true", http.MethodGet, "")
	if !afterEnable.Enabled || afterEnable.EnabledAt == nil {
		t.Errorf("step 3 GET after PUT true: expected enabled true and an enabledAt, got enabled %t, enabledAt %v", afterEnable.Enabled, afterEnable.EnabledAt)
	}

	disabled := hyphenatedIDToggleRequest(t, r, "step 4 PUT false", http.MethodPut, `{"enabled": false}`)
	if disabled.Enabled {
		t.Error("step 4 PUT false: expected enabled false in the response")
	}

	afterDisable := hyphenatedIDToggleRequest(t, r, "step 5 GET after PUT false", http.MethodGet, "")
	if afterDisable.Enabled || afterDisable.EnabledAt != nil {
		t.Errorf("step 5 GET after PUT false: expected enabled false and no enabledAt, got enabled %t, enabledAt %v", afterDisable.Enabled, afterDisable.EnabledAt)
	}
}

func TestGetByTag_feature_listsPortfolioInsights(t *testing.T) {
	r := newTestRouter(NewService(InitFlags()))
	w := httptest.NewRecorder()
	req, _ := http.NewRequest(http.MethodGet, "/v1/flags?tag=feature", nil)
	r.ServeHTTP(w, req)
	if w.Code != http.StatusOK {
		t.Errorf("expected 200, got %d", w.Code)
	}
	var container FlagContainer
	if err := json.Unmarshal(w.Body.Bytes(), &container); err != nil {
		t.Fatalf("failed to unmarshal: %v", err)
	}
	if len(container.Results) != 1 {
		t.Fatalf("expected 1 feature flag, got %d", len(container.Results))
	}
	if container.Results[0].ID != "portfolio-insights-enabled" {
		t.Errorf("expected portfolio-insights-enabled, got %s", container.Results[0].ID)
	}
}
