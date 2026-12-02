package sql

import (
	"bytes"
	"context"
	dbsql "database/sql"
	"database/sql/driver"
	"encoding/binary"
	"errors"
	"flag"
	"fmt"
	"io"
	stdlog "log"
	"net"
	"runtime"
	"slices"
	"strings"
	"sync"
	"testing"
	"time"
	"unicode/utf16"

	"github.com/dynatrace/easytrade/dbadapter/config"
	"github.com/dynatrace/easytrade/dbadapter/db"
	pb "github.com/dynatrace/easytrade/dbadapter/proto"
	"github.com/dynatrace/easytrade/dbadapter/repository"
	"github.com/dynatrace/easytrade/dbadapter/server"
	"github.com/google/uuid"
	mssql "github.com/microsoft/go-mssqldb"
	log "github.com/sirupsen/logrus"
	logtest "github.com/sirupsen/logrus/hooks/test"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/types/known/timestamppb"
	"google.golang.org/protobuf/types/known/wrapperspb"
	"gorm.io/driver/postgres"
	"gorm.io/driver/sqlserver"
	"gorm.io/gorm"
	"gorm.io/gorm/logger"
)

// The real-database cases opt in through a test-binary flag rather than an environment variable, so
// no test-only setting needs a place in the deployment manifests. They reuse DB_TYPE and DB_URL.
// Every case that connects through alertTestBackend, the AlertServer handler over the real backend
// included, is named TestAlertRepository_*, so this command runs them all:
//
//	go test ./repository/sql/ -run TestAlertRepository -args -integration
var integration = flag.Bool("integration", false, "run alert repository tests against the database in DB_TYPE/DB_URL")

const (
	// Seeded INTERNAL owner account and first instrument, identical on both dialects. The account is
	// seeded with no holdings, but an evaluator checks TARGET_PRICE alerts without consulting holdings
	testOwnerAccountID = "a0000000-0000-4000-8000-000000000000"
	testInstrumentID   = "c0000000-0000-4000-8000-000000000001"
	// The threshold domain maximum: the largest accepted threshold and the DECIMAL(18, 8) maximum. It
	// bounds thresholds, not observed prices, so a TARGET_PRICE ABOVE it only makes a stray trigger
	// unlikely. The rows these tests create are isolated from a live evaluator only while no broker
	// evaluates this database's alerts: no broker-service uses the database, or
	// portfolio-insights-enabled stays off for the whole run and every evaluation cycle that started
	// while it was on has finished. A broker checks the flag only as a cycle starts, and a cycle past
	// that check still lists armed alerts and triggers the crossed ones after the flag is switched off
	thresholdDomainMax = "9999999999.99999999"
)

var (
	alertBackendOnce sync.Once
	alertBackend     *sqlBackend
	alertBackendErr  error
)

// alertTestBackend connects once per test binary. Skip and Fatal stay outside the Once: both end the
// goroutine, which would mark the Once done and leave every later test with a nil backend.
func alertTestBackend(t *testing.T) *sqlBackend {
	t.Helper()
	if !*integration {
		t.Skip("needs -integration and DB_TYPE/DB_URL")
	}
	alertBackendOnce.Do(func() {
		alertBackend, alertBackendErr = connectAlertTestBackend(context.Background(), config.Load().Database)
	})
	// With the flag set, a missing or unreachable database fails the run instead of skipping it. The
	// error names the setting or the stage that failed and never carries DB_URL or a parser message
	if alertBackendErr != nil {
		t.Fatalf("alert repository tests need a database: %v", alertBackendErr)
	}
	return alertBackend
}

// connectAlertTestBackend validates the settings, connects to the DB_URL database and builds the backend
// for DB_TYPE over that connection. The wait for the database ends at DB_CONNECT_TIMEOUT or when ctx
// ends, whichever comes first. Its errors name a setting or a stage, never the DB_URL value
func connectAlertTestBackend(ctx context.Context, cfg config.DatabaseConfig) (*sqlBackend, error) {
	if cfg.Url == "" {
		return nil, errors.New("DB_URL is not set")
	}
	// db.Connect hands the interval to time.NewTicker, which panics on the zero and negative durations
	// the shared loader accepts
	if cfg.RetryInterval <= 0 {
		return nil, fmt.Errorf("DB_RETRY_INTERVAL must be a positive duration, got %s", cfg.RetryInterval)
	}
	// Each pool is opened from the connection string NewPostgresBackend or NewMSSQLBackend opens, by the
	// same driver, and onPool is the same dialector over that pool. ready is one readiness attempt
	// against that database, which ends when its context ends
	var pool *dbsql.DB
	var ready func(context.Context) error
	var onPool func(*dbsql.DB) gorm.Dialector
	var err error
	switch cfg.Type {
	case "postgres":
		pool, err = openAlertTestPool(cfg.Type, postgres.Open(cfg.Url))
		// pgx's default context watcher ends a connect or a ping when its context ends, by moving the
		// socket's deadline to that moment
		ready = func(ctx context.Context) error { return pool.PingContext(ctx) }
		onPool = func(pool *dbsql.DB) gorm.Dialector { return postgres.New(postgres.Config{Conn: pool}) }
	case "mssql":
		pool, ready, err = openMSSQLAlertTestPool(withGuidConversion(cfg.Url))
		onPool = func(pool *dbsql.DB) gorm.Dialector { return sqlserver.New(sqlserver.Config{Conn: pool}) }
	default:
		return nil, fmt.Errorf("unsupported DB_TYPE %q", cfg.Type)
	}
	if err != nil {
		return nil, err
	}
	sb, err := connectAlertTestPool(ctx, cfg, ready, onPool(pool))
	if err != nil {
		err = fmt.Errorf("connecting with DB_TYPE=%s within DB_CONNECT_TIMEOUT=%s: %w", cfg.Type, cfg.ConnectTimeout, err)
		if closeErr := pool.Close(); closeErr != nil {
			err = errors.Join(err, fmt.Errorf("closing the DB_URL pool for DB_TYPE=%s: %w", cfg.Type, classifyConnectError(closeErr)))
		}
		return nil, err
	}
	return sb, nil
}

// invalidDBURLError reports a DB_URL its driver's parser rejected. A parser error can echo the
// connection string and its password: pgx redacts on a best-effort basis and go-mssqldb repeats
// rejected values, so the error reports neither
func invalidDBURLError(dbType string) error {
	return fmt.Errorf("checking DB_URL for DB_TYPE=%s: the connection string is invalid (value and parser message withheld: either can contain the password)", dbType)
}

// openAlertTestPool parses DB_URL, the only time it is parsed, through the probe dialector into a pool,
// without connecting or logging
func openAlertTestPool(dbType string, probe gorm.Dialector) (*dbsql.DB, error) {
	opened, err := gorm.Open(probe, &gorm.Config{Logger: logger.Discard, DisableAutomaticPing: true})
	if err != nil {
		return nil, invalidDBURLError(dbType)
	}
	pool, err := opened.DB()
	if err != nil {
		return nil, fmt.Errorf("checking DB_URL for DB_TYPE=%s: %w", dbType, err)
	}
	return pool, nil
}

// openMSSQLAlertTestPool parses DB_URL, the only time it is parsed, with the parser and driver instance
// sqlserver.Open's pool uses, into a pool whose connection attempts end with their context, without
// connecting or logging. It returns with the pool the readiness attempt over the same connector
func openMSSQLAlertTestPool(dsn string) (*dbsql.DB, func(context.Context) error, error) {
	connector, err := mssql.NewConnector(dsn)
	if err != nil {
		return nil, nil, invalidDBURLError("mssql")
	}
	// go-mssqldb's default dialer, with the driver's default keep-alive; a keepAlive in DB_URL only
	// paces probes on an idle connection and is not applied
	connector.Dialer = &attemptDialer{Dialer: net.Dialer{KeepAlive: 30 * time.Second}}
	bound := attemptBoundConnector{connector}
	return dbsql.OpenDB(bound), bound.ready, nil
}

// attemptBoundConnector is a go-mssqldb connector, dialing through attemptDialer, whose connection
// attempts end when their context ends, as pgx attempts do. go-mssqldb uses the context for dialing
// only, so an attempt that a server accepts and never answers blocks in the pre-login handshake past
// DB_CONNECT_TIMEOUT and past cancellation. A connection already made outlives its context
type attemptBoundConnector struct{ driver.Connector }

func (c attemptBoundConnector) Connect(ctx context.Context) (driver.Conn, error) {
	attempt := &attemptConns{}
	stop := context.AfterFunc(ctx, attempt.closeAll)
	conn, err := c.Connector.Connect(context.WithValue(ctx, attemptConnsKey{}, attempt))
	if stop() {
		return conn, err
	}
	// ctx ended during the attempt, and closeAll closes every connection the attempt dialed
	if err != nil {
		return nil, fmt.Errorf("%w: %w", ctx.Err(), err)
	}
	// closeAll closes the session's socket, so its close error carries nothing
	_ = conn.Close()
	return nil, ctx.Err()
}

// ready is one readiness attempt: it opens a session, pings it and closes it, and closes the session's
// socket as soon as ctx ends, the ping included. go-mssqldb answers a query whose context ends by
// sending ATTENTION and waiting up to its cancelDrainTimeout, 5 s, for the server to confirm, so a
// server that completes the login and then stops answering would hold a ping past ctx on a socket
// that outlived its Connect. A closed socket fails that wait at once. The session is opened for the
// attempt and never taken from the pool, so the attempt tracks its socket
func (c attemptBoundConnector) ready(ctx context.Context) error {
	attempt := &attemptConns{}
	stop := context.AfterFunc(ctx, attempt.closeAll)
	defer stop()
	// The attempt keeps no connection: every socket it dialed is closed when it returns, including that
	// of a session whose Connect failed after dialing
	defer attempt.closeAll()
	ctx = context.WithValue(ctx, attemptConnsKey{}, attempt)
	conn, err := c.Connector.Connect(ctx)
	if err != nil {
		return err
	}
	// The ping decides the attempt, and closeAll closes the socket in any case, so the close error
	// carries nothing
	defer func() { _ = conn.Close() }()
	pinger, ok := conn.(driver.Pinger)
	if !ok {
		return fmt.Errorf("a go-mssqldb session is a %T, which does not answer pings", conn)
	}
	return pinger.Ping(ctx)
}

// attemptConnsKey is the context key under which attemptBoundConnector hands each connection attempt's
// *attemptConns to attemptDialer
type attemptConnsKey struct{}

// attemptConns holds the connections one connection attempt dialed. closeAll closes them, and add
// closes every connection the attempt dials after that
type attemptConns struct {
	mu     sync.Mutex
	conns  []net.Conn
	closed bool
}

// add records conn, or closes it once closeAll has run. A close error carries nothing: it can only
// report a socket already closed
func (a *attemptConns) add(conn net.Conn) {
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.closed {
		_ = conn.Close()
		return
	}
	a.conns = append(a.conns, conn)
}

// closeAll ends the attempt by closing its connections, which fails the driver's blocked read or write
func (a *attemptConns) closeAll() {
	a.mu.Lock()
	defer a.mu.Unlock()
	a.closed = true
	for _, conn := range a.conns {
		_ = conn.Close()
	}
}

// attemptDialer dials as its net.Dialer does and records each connection in the attempt that dialed it
type attemptDialer struct{ net.Dialer }

func (d *attemptDialer) DialContext(ctx context.Context, network, addr string) (net.Conn, error) {
	conn, err := d.Dialer.DialContext(ctx, network, addr)
	if err != nil {
		return nil, err
	}
	if attempt, ok := ctx.Value(attemptConnsKey{}).(*attemptConns); ok {
		attempt.add(conn)
	}
	return conn, nil
}

// connectAlertTestPool waits until a ready attempt succeeds, then builds the backend NewPostgresBackend
// or NewMSSQLBackend builds: newSQLBackend over GORM, with dialector on the pool DB_URL was parsed into
// once and the backend's naming strategy. No attempt parses DB_URL again, so db.Connect's retry log and
// error carry connection failures only, and each failed attempt is logged and returned as its
// classification only: a driver's error can name the user, database and host and repeat the server's
// login message. The driver's error stays reachable through errors.Is and errors.As, so an attempt
// that ended with ctx still matches ctx's error. db.Connect checks its deadline only between attempts,
// so every attempt runs under, and ends with, one shared deadline: DB_CONNECT_TIMEOUT from the start of
// the wait, or the end of ctx if that comes sooner. GORM's automatic ping takes no context, so it is
// disabled: the bounded wait has already reached the database
func connectAlertTestPool(ctx context.Context, cfg config.DatabaseConfig, ready func(context.Context) error, dialector gorm.Dialector) (*sqlBackend, error) {
	ctx, cancel := context.WithTimeout(ctx, cfg.ConnectTimeout)
	defer cancel()
	if _, err := db.Connect(ctx, db.ConnectOptions{
		Timeout:       cfg.ConnectTimeout,
		RetryInterval: cfg.RetryInterval,
	}, func() (struct{}, error) {
		// Classified before db.Connect logs it and before ctx's error is wrapped around it
		err := classifyConnectError(ready(ctx))
		// pgx's database/sql ping reports every failure, the end of its context included, as
		// driver.ErrBadConn, so an attempt that failed once ctx ended carries ctx's error itself
		if err != nil && ctx.Err() != nil && !errors.Is(err, ctx.Err()) {
			err = fmt.Errorf("%w: %w", ctx.Err(), err)
		}
		return struct{}{}, err
	}); err != nil {
		return nil, err
	}
	gormDB, err := gorm.Open(dialector, &gorm.Config{NamingStrategy: dbNamer{}, DisableAutomaticPing: true})
	if err != nil {
		return nil, fmt.Errorf("building the backend for DB_TYPE=%s: %w", cfg.Type, err)
	}
	backend := newSQLBackend(gormDB)
	sb, ok := backend.(*sqlBackend)
	if !ok {
		return nil, fmt.Errorf("DB_TYPE %q gave a %T backend, not *sqlBackend", cfg.Type, backend)
	}
	return sb, nil
}

// createTestAlert creates an alert on the seeded owner account and instrument and deletes it when the
// test ends. Cleanup uses context.Background because t.Context is cancelled before cleanups run.
func createTestAlert(t *testing.T, repo repository.AlertRepository, typ, direction, threshold string) *pb.AlertMessage {
	t.Helper()
	return createAccountTestAlert(t, repo, testOwnerAccountID, typ, direction, threshold)
}

// createAccountTestAlert creates, as createTestAlert does, an alert on the seeded instrument, but on
// the account accountID, and deletes it by id when the test ends
func createAccountTestAlert(t *testing.T, repo repository.AlertRepository, accountID, typ, direction, threshold string) *pb.AlertMessage {
	t.Helper()
	alert, err := repo.Create(context.Background(), &pb.CreateAlertRequest{
		AccountId:    accountID,
		Type:         typ,
		InstrumentId: testInstrumentID,
		Direction:    direction,
		Threshold:    threshold,
	})
	if err != nil {
		t.Fatalf("Create(%s %s %s) on account %s: %v", typ, direction, threshold, accountID, err)
	}
	t.Cleanup(func() {
		if _, err := repo.Delete(context.Background(), alert.Id); err != nil && !errors.Is(err, repository.ErrNotFound) {
			t.Errorf("cleanup Delete(%s): %v", alert.Id, err)
		}
	})
	return alert
}

// createArmedTestAlert creates an armed TARGET_PRICE ABOVE alert at the threshold domain maximum. Only
// the test itself triggers it while no broker-service uses the database, or while
// portfolio-insights-enabled stays off for the whole run and every evaluation cycle that started while
// it was on has finished (see thresholdDomainMax)
func createArmedTestAlert(t *testing.T, repo repository.AlertRepository) *pb.AlertMessage {
	t.Helper()
	return createTestAlert(t, repo, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, thresholdDomainMax)
}

func getTestAlert(t *testing.T, repo repository.AlertRepository, id string) *pb.AlertMessage {
	t.Helper()
	alert, err := repo.GetByID(context.Background(), id)
	if err != nil {
		t.Fatalf("GetByID(%s): %v", id, err)
	}
	return alert
}

func mustTrigger(t *testing.T, repo repository.AlertRepository, id string, armingRevision int32, triggerValue string) {
	t.Helper()
	triggered, err := repo.Trigger(context.Background(), id, armingRevision, triggerValue)
	if err != nil {
		t.Fatalf("Trigger(%s, %d, %s): %v", id, armingRevision, triggerValue, err)
	}
	if !triggered {
		t.Fatalf("Trigger(%s, %d, %s) = false, want true", id, armingRevision, triggerValue)
	}
}

func mustUpdateEnabled(t *testing.T, repo repository.AlertRepository, id string, enabled bool) *pb.AlertMessage {
	t.Helper()
	snapshot, err := repo.UpdateEnabled(context.Background(), id, enabled)
	if err != nil {
		t.Fatalf("UpdateEnabled(%s, %t): %v", id, enabled, err)
	}
	return snapshot
}

// listOwnAlertIDs lists with req and keeps only the given ids, in the order returned, because other
// rows (a running stack's, another test run's) may share the table
func listOwnAlertIDs(t *testing.T, repo repository.AlertRepository, req *pb.ListAlertsRequest, own ...string) []string {
	t.Helper()
	alerts, err := repo.List(context.Background(), req)
	if err != nil {
		t.Fatalf("List(%v): %v", req, err)
	}
	ids := []string{}
	for _, alert := range alerts {
		if slices.Contains(own, alert.Id) {
			ids = append(ids, alert.Id)
		}
	}
	return ids
}

func sortedIDs(ids ...string) []string {
	sorted := slices.Clone(ids)
	slices.Sort(sorted)
	return sorted
}

func cloneAlert(alert *pb.AlertMessage) *pb.AlertMessage {
	return proto.Clone(alert).(*pb.AlertMessage)
}

// deleteAlertAtCleanup deletes the alert by id when the test ends; a row already absent is clean
func deleteAlertAtCleanup(t *testing.T, repo repository.AlertRepository, id string) {
	t.Helper()
	t.Cleanup(func() {
		if _, err := repo.Delete(context.Background(), id); err != nil && !errors.Is(err, repository.ErrNotFound) {
			t.Errorf("cleanup Delete(%s): %v", id, err)
		}
	})
}

// insertRawAlert inserts an alert on the seeded owner account and instrument with a plain INSERT
// and deletes it by id when the test ends. It bypasses the repository and its validation, so only
// the table's own constraints judge the values; the caller's id and CreatedAt let a test read the
// row back and fix the creation order.
func insertRawAlert(t *testing.T, b *sqlBackend, id, typ, direction string, createdAt time.Time) error {
	t.Helper()
	deleteAlertAtCleanup(t, b.Alert(), id)
	columns := []string{
		repository.ColID, repository.ColAccountID, repository.ColType, repository.ColInstrumentID,
		repository.ColDirection, repository.ColThreshold, repository.ColEnabled, repository.ColArmingRevision,
		repository.ColAcknowledged, repository.ColCreatedAt,
	}
	quoted := make([]string, len(columns))
	for i, column := range columns {
		quoted[i] = q(column)
	}
	insertSQL := "INSERT INTO " + q(repository.TableAlerts) + " (" + strings.Join(quoted, ", ") + ")" +
		" VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)"
	return b.gormDB.WithContext(context.Background()).Exec(insertSQL,
		id, testOwnerAccountID, typ, testInstrumentID, direction, "1", true, 1, false, createdAt,
	).Error
}

const (
	// Seeded Starter package, identical on both dialects
	testPackageID = "a0000000-0000-4000-8000-000000000001"
	// Starts the Origin, Username and Email of every account createDisposableAccount creates, so a
	// leftover one is found by this prefix. A fresh UUID follows it, which makes each one unique
	disposableAccountPrefix = "alert-repository-test-"
)

// createDisposableAccount creates, through the account repository, an account that only the calling
// test uses, and when the test ends deletes every alert on it by id and then the account by id. Its
// Origin, Username and Email are unique to it, so a purge by its Origin reaches no other account and
// every alert on it is the test's own. Deleting the alerts first removes the account whether or not
// FK_Alerts_Accounts cascades, and an account a purge already removed is clean
func createDisposableAccount(t *testing.T, b *sqlBackend) *pb.AccountMessage {
	t.Helper()
	name := disposableAccountPrefix + uuid.NewString()
	// An hour in the past, so a purge of accounts created before now reaches it, and in whole seconds,
	// which SQL Server's datetimeoffset(0) CreationDate keeps unchanged
	createdAt := time.Now().UTC().Add(-time.Hour).Truncate(time.Second)
	account, err := b.Account().Create(context.Background(), &pb.CreateAccountRequest{
		PackageId: testPackageID,
		FirstName: "Alert",
		LastName:  "Test",
		Username:  name,
		Email:     name + "@example.invalid",
		// The account never logs in, so it holds a fixed placeholder rather than a password hash
		Password:              "unused",
		Origin:                name,
		Address:               "",
		CreationDate:          timestamppb.New(createdAt),
		PackageActivationDate: timestamppb.New(createdAt),
		AccountActive:         true,
	})
	if err != nil {
		t.Fatalf("Create account %s: %v", name, err)
	}
	if _, err := uuid.Parse(account.Id); err != nil {
		t.Fatalf("Create account %s returned id %q, want a database-generated UUID: %v", name, account.Id, err)
	}
	t.Cleanup(func() {
		ctx := context.Background()
		alerts, err := b.Alert().List(ctx, &pb.ListAlertsRequest{AccountId: account.Id})
		if err != nil {
			t.Errorf("cleanup List(%s): %v", account.Id, err)
		}
		for _, alert := range alerts {
			if _, err := b.Alert().Delete(ctx, alert.Id); err != nil && !errors.Is(err, repository.ErrNotFound) {
				t.Errorf("cleanup Delete(%s): %v", alert.Id, err)
			}
		}
		if err := b.gormDB.WithContext(ctx).Where(q(repository.ColID)+" = ?", account.Id).Delete(&Account{}).Error; err != nil {
			t.Errorf("cleanup delete account %s: %v", account.Id, err)
		}
	})
	return account
}

// pgDriverError and mssqlDriverError hold the methods of the drivers' error types: SQLState of
// pgconn.PgError and SQLErrorNumber of mssql.Error. A rejection is classified through those
// methods rather than through the concrete error types.
type pgDriverError interface {
	error
	SQLState() string
}

type mssqlDriverError interface {
	error
	SQLErrorNumber() int32
}

// dialectError is one kind of database rejection as each dialect reports it. An error matches when
// its driver's code is listed for that dialect and its message contains every listed fragment.
type dialectError struct {
	name         string
	pgStates     []string
	pgText       []string
	mssqlNumbers []int32
	mssqlText    []string
}

func (want dialectError) matches(err error) bool {
	var pgErr pgDriverError
	if errors.As(err, &pgErr) {
		return slices.Contains(want.pgStates, pgErr.SQLState()) && containsAll(pgErr.Error(), want.pgText)
	}
	var mssqlErr mssqlDriverError
	if errors.As(err, &mssqlErr) {
		return slices.Contains(want.mssqlNumbers, mssqlErr.SQLErrorNumber()) && containsAll(mssqlErr.Error(), want.mssqlText)
	}
	return false
}

func containsAll(s string, fragments []string) bool {
	for _, fragment := range fragments {
		if !strings.Contains(s, fragment) {
			return false
		}
	}
	return true
}

// checkViolation is the rejection by a column's CHECK. PostgreSQL names an unnamed column CHECK
// <table>_<column>_check; SQL Server generates the name and gives the column in the message.
func checkViolation(column string) dialectError {
	return dialectError{
		name:         "CHECK violation on " + column,
		pgStates:     []string{"23514"},
		pgText:       []string{`"` + repository.TableAlerts + "_" + column + `_check"`},
		mssqlNumbers: []int32{547},
		mssqlText:    []string{"CHECK constraint", "column '" + column + "'"},
	}
}

// foreignKeyViolation is the rejection by a named FOREIGN KEY. SQL Server reports CHECK and FOREIGN
// KEY conflicts under one number, so its message decides which.
func foreignKeyViolation(constraint string) dialectError {
	return dialectError{
		name:         "FOREIGN KEY violation on " + constraint,
		pgStates:     []string{"23503"},
		pgText:       []string{`"` + constraint + `"`},
		mssqlNumbers: []int32{547},
		mssqlText:    []string{"FOREIGN KEY constraint", `"` + constraint + `"`},
	}
}

var (
	// A value longer than its column; SQL Server reports 8152, or 2628 from compatibility level 150
	stringTruncation = dialectError{name: "string truncation", pgStates: []string{"22001"}, mssqlNumbers: []int32{8152, 2628}}
	// Text that does not convert to uuid or uniqueidentifier
	invalidUUIDText = dialectError{name: "invalid uuid text", pgStates: []string{"22P02"}, mssqlNumbers: []int32{8169}}
)

// stampedBetween reports whether ts is set and lies within [before, after], both ends included: the
// adapter truncates its clock to microseconds, and two reads of the wall clock can return one instant
func stampedBetween(ts *timestamppb.Timestamp, before, after time.Time) bool {
	return ts != nil && !ts.AsTime().Before(before) && !ts.AsTime().After(after)
}

func TestAlertRepository_createAndGet_roundTrip(t *testing.T) {
	repo := alertTestBackend(t).Alert()

	// Every type with each direction, so a stored value that is not the request's fails a row
	cases := []struct {
		name      string
		typ       string
		direction string
		threshold string
	}{
		{"targetPriceAbove", repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, "123.45"},
		{"targetPriceBelow", repository.AlertTypeTargetPrice, repository.AlertDirectionBelow, "123.45"},
		{"profitLossAbove", repository.AlertTypeProfitLoss, repository.AlertDirectionAbove, "-12.5"},
		{"profitLossBelow", repository.AlertTypeProfitLoss, repository.AlertDirectionBelow, "-12.5"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			// Truncated as the adapter clock is, so a stamp taken in the same microsecond is in bounds
			before := time.Now().UTC().Truncate(time.Microsecond)
			created := createTestAlert(t, repo, tc.typ, tc.direction, tc.threshold)
			after := time.Now().UTC()

			if _, err := uuid.Parse(created.Id); err != nil {
				t.Fatalf("Create returned id %q, want a database-generated UUID: %v", created.Id, err)
			}
			if !stampedBetween(created.CreatedAt, before, after) {
				t.Fatalf("Create returned CreatedAt %v, want the adapter's UTC clock within [%v, %v]",
					created.CreatedAt.AsTime(), before, after)
			}
			want := &pb.AlertMessage{
				Id:             created.Id,
				AccountId:      testOwnerAccountID,
				Type:           tc.typ,
				InstrumentId:   testInstrumentID,
				Direction:      tc.direction,
				Threshold:      tc.threshold,
				Enabled:        true,
				ArmingRevision: 1,
				Acknowledged:   false,
				CreatedAt:      created.CreatedAt,
			}
			if !proto.Equal(created, want) {
				t.Errorf("Create = %v, want %v", created, want)
			}
			if got := getTestAlert(t, repo, created.Id); !proto.Equal(got, want) {
				t.Errorf("GetByID = %v, want %v", got, want)
			}
		})
	}
}

func TestAlertRepository_decimalBoundaries_roundTripExact(t *testing.T) {
	repo := alertTestBackend(t).Alert()

	thresholds := []struct {
		name      string
		typ       string
		direction string
		threshold string
	}{
		{"smallestTargetPrice", repository.AlertTypeTargetPrice, repository.AlertDirectionBelow, "0.00000001"},
		{"largestTargetPrice", repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, "9999999999.99999999"},
		{"mostNegativeProfitLoss", repository.AlertTypeProfitLoss, repository.AlertDirectionBelow, "-9999999999.99999999"},
		// The column returns 1.50000000; normalisation must give back the text the broker sent
		{"fixedScaleNormalized", repository.AlertTypeTargetPrice, repository.AlertDirectionBelow, "1.5"},
	}
	for _, tc := range thresholds {
		t.Run("threshold/"+tc.name, func(t *testing.T) {
			created := createTestAlert(t, repo, tc.typ, tc.direction, tc.threshold)

			if got := getTestAlert(t, repo, created.Id).Threshold; got != tc.threshold {
				t.Errorf("Threshold read back as %q, want %q", got, tc.threshold)
			}
		})
	}

	triggerValues := []struct {
		name  string
		value string
	}{
		{"largest", "99999999999999999999.99999999"},
		{"mostNegative", "-99999999999999999999.99999999"},
	}
	for _, tc := range triggerValues {
		t.Run("triggerValue/"+tc.name, func(t *testing.T) {
			created := createArmedTestAlert(t, repo)
			mustTrigger(t, repo, created.Id, 1, tc.value)

			if got := getTestAlert(t, repo, created.Id).TriggerValue; got != tc.value {
				t.Errorf("TriggerValue read back as %q, want %q", got, tc.value)
			}
		})
	}
}

// The RPC pattern accepts "-0" for PROFIT_LOSS and the adapter binds it unchanged; the reply to Create
// and every later read must both give the canonical "0"
func TestAlertRepository_createNegativeZeroThreshold_canonicalZero(t *testing.T) {
	repo := alertTestBackend(t).Alert()

	created := createTestAlert(t, repo, repository.AlertTypeProfitLoss, repository.AlertDirectionBelow, "-0")

	read := getTestAlert(t, repo, created.Id)
	if created.Threshold != "0" || read.Threshold != "0" {
		t.Errorf("Threshold from Create %q and GetByID %q, want both %q", created.Threshold, read.Threshold, "0")
	}
}

// utcInstant reports whether got is want's instant, to the nanosecond, in the UTC location itself
func utcInstant(got, want time.Time) bool { return got.Location() == time.UTC && got.Equal(want) }

// pgx gives a scanned timestamptz the process zone, time.Local, and go-mssqldb gives a datetimeoffset
// its stored offset. Both are made non-UTC here, so only the alert read path can return UTC. Setting
// time.Local is why this test must not run in parallel with another
func TestAlertRepository_readInNonUTCZone_timestampsUTC(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	session := repo.(*AlertRepository).db
	ctx := context.Background()
	processLocal := time.Local
	time.Local = time.FixedZone("UTC+05:30", 5*60*60+30*60)
	t.Cleanup(func() { time.Local = processLocal })

	alert := createArmedTestAlert(t, repo)
	wantCreatedAt := alert.CreatedAt.AsTime()
	// The trigger statement with a known instant in a third zone, at the microseconds both columns hold
	wantTriggeredAt := time.Date(2025, time.March, 30, 1, 2, 3, 456789000, time.FixedZone("UTC-03:30", -(3*60*60+30*60)))
	res := session.WithContext(ctx).Exec(alertTriggerSQL,
		wantTriggeredAt, decimalText{Text: "5", Valid: true}, false, alert.Id, alert.ArmingRevision, true)
	if res.Error != nil || res.RowsAffected != 1 {
		t.Fatalf("trigger at %v = (%d rows, %v), want (1 row, nil)", wantTriggeredAt, res.RowsAffected, res.Error)
	}

	byID := func() *gorm.DB { return session.WithContext(ctx).Where(q(repository.ColID)+" = ?", alert.Id) }
	model := func(a *Alert) *Alert { return a }
	reads := []struct {
		name string
		read func() (*Alert, error)
	}{
		// GetByID and UpdateEnabled's in-transaction snapshot read one row through First
		{"first", func() (*Alert, error) { return firstOptional(byID(), model) }},
		// List reads its rows through Find
		{"find", func() (*Alert, error) {
			alerts, err := findAndMapAll(byID(), model)
			if err != nil {
				return nil, err
			}
			if len(alerts) != 1 {
				return nil, fmt.Errorf("found %d rows, want 1", len(alerts))
			}
			return alerts[0], nil
		}},
	}
	for _, tc := range reads {
		t.Run(tc.name, func(t *testing.T) {
			got, err := tc.read()
			if err != nil {
				t.Fatalf("reading alert %s: %v", alert.Id, err)
			}

			if !utcInstant(got.CreatedAt, wantCreatedAt) || got.TriggeredAt == nil || !utcInstant(*got.TriggeredAt, wantTriggeredAt) {
				t.Errorf("read CreatedAt %v and TriggeredAt %v, want %v and %v, both in UTC",
					got.CreatedAt, got.TriggeredAt, wantCreatedAt.UTC(), wantTriggeredAt.UTC())
			}
		})
	}
}

func TestAlertRepository_list_newestFirst(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()

	// The fixture sets each CreatedAt, one second apart in the past, so the order owes nothing to the
	// adapter clock. The rows go in newer first in one case and older first in the other, so a list
	// in insertion order, or in its reverse, fails one of them
	orders := []struct {
		name             string
		insertNewerFirst bool
	}{
		{"olderInsertedFirst", false},
		{"newerInsertedFirst", true},
	}
	for _, tc := range orders {
		t.Run(tc.name, func(t *testing.T) {
			newerCreatedAt := alertNow().Add(-time.Second)
			olderCreatedAt := newerCreatedAt.Add(-time.Second)
			var older, newer *pb.AlertMessage
			if tc.insertNewerFirst {
				newer = insertArmedTestAlertCreatedAt(t, b, newerCreatedAt)
				older = insertArmedTestAlertCreatedAt(t, b, olderCreatedAt)
			} else {
				older = insertArmedTestAlertCreatedAt(t, b, olderCreatedAt)
				newer = insertArmedTestAlertCreatedAt(t, b, newerCreatedAt)
			}

			alerts, err := repo.List(context.Background(), &pb.ListAlertsRequest{AccountId: testOwnerAccountID})
			if err != nil {
				t.Fatalf("List: %v", err)
			}
			var own []*pb.AlertMessage
			for _, alert := range alerts {
				if alert.Id == older.Id || alert.Id == newer.Id {
					own = append(own, alert)
				}
			}
			if len(own) != 2 || own[0].Id != newer.Id || own[1].Id != older.Id {
				t.Fatalf("List returned own alerts %v, want [%s %s]", own, newer.Id, older.Id)
			}
			if !own[0].CreatedAt.AsTime().After(own[1].CreatedAt.AsTime()) {
				t.Errorf("newest CreatedAt %v is not after %v", own[0].CreatedAt.AsTime(), own[1].CreatedAt.AsTime())
			}
		})
	}
}

// createOtherAccountArmedTestAlert creates, as createArmedTestAlert does, an armed TARGET_PRICE ABOVE
// alert at the threshold domain maximum, but on the seeded account james_norton, and deletes it by id
// when the test ends. Only the owner account has the same fixed id on both dialects, so the other
// account's id is read through the adapter's account repository
func createOtherAccountArmedTestAlert(t *testing.T, b *sqlBackend) *pb.AlertMessage {
	t.Helper()
	other, err := b.Account().GetByUsername(context.Background(), "james_norton")
	if err != nil {
		t.Fatalf("GetByUsername(james_norton): %v", err)
	}
	if other.Id == testOwnerAccountID {
		t.Fatalf("seeded account james_norton has the owner account id %s, want a second account", other.Id)
	}
	alert, err := b.Alert().Create(context.Background(), &pb.CreateAlertRequest{
		AccountId:    other.Id,
		Type:         repository.AlertTypeTargetPrice,
		InstrumentId: testInstrumentID,
		Direction:    repository.AlertDirectionAbove,
		Threshold:    thresholdDomainMax,
	})
	if err != nil {
		t.Fatalf("Create on account %s: %v", other.Id, err)
	}
	deleteAlertAtCleanup(t, b.Alert(), alert.Id)
	return alert
}

// insertArmedTestAlertCreatedAt inserts through insertRawAlertValues an armed TARGET_PRICE ABOVE alert
// at the threshold domain maximum on the owner account, with a CreatedAt no repository call can set,
// and returns the row as read back. insertRawAlertValues deletes it by id when the test ends
func insertArmedTestAlertCreatedAt(t *testing.T, b *sqlBackend, createdAt time.Time) *pb.AlertMessage {
	t.Helper()
	id := uuid.New().String()
	if err := insertRawAlertValues(t, b, id, map[string]any{
		repository.ColThreshold:    thresholdDomainMax,
		repository.ColTriggerValue: nil,
		repository.ColCreatedAt:    createdAt,
		repository.ColTriggeredAt:  nil,
	}); err != nil {
		t.Fatalf("insert alert %s created at %v: %v", id, createdAt, err)
	}
	alert := getTestAlert(t, b.Alert(), id)
	if !alert.CreatedAt.AsTime().Equal(createdAt) {
		t.Fatalf("alert %s CreatedAt read back as %v, want %v", id, alert.CreatedAt.AsTime(), createdAt)
	}
	return alert
}

// insertTriggeredTestAlert inserts, as insertArmedTestAlertCreatedAt does, a TARGET_PRICE ABOVE alert
// at the threshold domain maximum on the owner account, but one triggered at revision 1 with
// triggerValue and not acknowledged, with a CreatedAt and a TriggeredAt no repository call can set.
// It returns the row as read back; insertRawAlertValues deletes it by id when the test ends
func insertTriggeredTestAlert(t *testing.T, b *sqlBackend, createdAt, triggeredAt time.Time, triggerValue string) *pb.AlertMessage {
	t.Helper()
	id := uuid.New().String()
	if err := insertRawAlertValues(t, b, id, map[string]any{
		repository.ColThreshold:    thresholdDomainMax,
		repository.ColTriggerValue: triggerValue,
		repository.ColCreatedAt:    createdAt,
		repository.ColTriggeredAt:  triggeredAt,
	}); err != nil {
		t.Fatalf("insert alert %s created at %v, triggered at %v: %v", id, createdAt, triggeredAt, err)
	}
	alert := getTestAlert(t, b.Alert(), id)
	if !alert.CreatedAt.AsTime().Equal(createdAt) || alert.TriggeredAt == nil ||
		!alert.TriggeredAt.AsTime().Equal(triggeredAt) || alert.TriggerValue != triggerValue {
		t.Fatalf("alert %s read back as CreatedAt %v TriggeredAt %v TriggerValue %q, want %v %v %q",
			id, alert.CreatedAt.AsTime(), alert.TriggeredAt, alert.TriggerValue, createdAt, triggeredAt, triggerValue)
	}
	return alert
}

func TestAlertRepository_listFilters_apply(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()
	ctx := context.Background()

	armed := createArmedTestAlert(t, repo)
	// The fixture sets both timestamps of triggered and acknowledged, in the past, so neither order
	// owes anything to the adapter clock. acknowledged is created one second after triggered, and
	// both are created before either trigger, which runs in the opposite order, acknowledged one
	// second before triggered. Their CreatedAt DESC order is therefore acknowledged, triggered and
	// their TriggeredAt DESC order triggered, acknowledged, with no tie in either for the Id
	// tie-break to decide
	triggeredCreatedAt := alertNow().Add(-4 * time.Second)
	triggered := insertTriggeredTestAlert(t, b, triggeredCreatedAt, triggeredCreatedAt.Add(3*time.Second), "6")
	acknowledged := insertTriggeredTestAlert(t, b, triggeredCreatedAt.Add(time.Second), triggeredCreatedAt.Add(2*time.Second), "5")
	disabled := createArmedTestAlert(t, repo)
	otherAccountArmed := createOtherAccountArmedTestAlert(t, b)
	if n, err := repo.Acknowledge(ctx, acknowledged.Id); err != nil || n != 1 {
		t.Fatalf("Acknowledge(%s) = (%d, %v), want (1, nil)", acknowledged.Id, n, err)
	}
	mustUpdateEnabled(t, repo, disabled.Id, false)
	owner := []string{armed.Id, triggered.Id, acknowledged.Id, disabled.Id}
	own := append(slices.Clone(owner), otherAccountArmed.Id)

	sets := []struct {
		name string
		req  *pb.ListAlertsRequest
		want []string
	}{
		{"armedOnly", &pb.ListAlertsRequest{AccountId: testOwnerAccountID, ArmedOnly: true}, []string{armed.Id}},
		// The evaluator's read: an empty account id lists the armed alerts of every account
		{"armedOnlyAllAccounts", &pb.ListAlertsRequest{ArmedOnly: true}, []string{armed.Id, otherAccountArmed.Id}},
		{
			"triggeredUnacknowledged",
			&pb.ListAlertsRequest{AccountId: testOwnerAccountID, TriggeredOnly: true, UnacknowledgedOnly: true},
			[]string{triggered.Id},
		},
		{
			"unacknowledgedOnly",
			&pb.ListAlertsRequest{AccountId: testOwnerAccountID, UnacknowledgedOnly: true},
			[]string{armed.Id, triggered.Id, disabled.Id},
		},
		{"account", &pb.ListAlertsRequest{AccountId: testOwnerAccountID}, owner},
		{"allAccounts", &pb.ListAlertsRequest{}, own},
		{"otherAccount", &pb.ListAlertsRequest{AccountId: otherAccountArmed.AccountId}, []string{otherAccountArmed.Id}},
		{"unknownAccount", &pb.ListAlertsRequest{AccountId: uuid.New().String()}, []string{}},
	}
	for _, tc := range sets {
		t.Run(tc.name, func(t *testing.T) {
			got := listOwnAlertIDs(t, repo, tc.req, own...)

			if !slices.Equal(sortedIDs(got...), sortedIDs(tc.want...)) {
				t.Errorf("List(%v) own ids = %v, want %v", tc.req, got, tc.want)
			}
		})
	}

	// The control for the next case: the default CreatedAt DESC order lists acknowledged first, so a
	// triggered-only list left in that order fails the next case
	t.Run("accountNewestCreatedFirst", func(t *testing.T) {
		req := &pb.ListAlertsRequest{AccountId: testOwnerAccountID}

		got := listOwnAlertIDs(t, repo, req, triggered.Id, acknowledged.Id)

		if want := []string{acknowledged.Id, triggered.Id}; !slices.Equal(got, want) {
			t.Errorf("List(%v) own ids = %v, want %v", req, got, want)
		}
	})

	t.Run("triggeredOnlyNewestTriggerFirst", func(t *testing.T) {
		req := &pb.ListAlertsRequest{AccountId: testOwnerAccountID, TriggeredOnly: true}

		got := listOwnAlertIDs(t, repo, req, own...)

		if want := []string{triggered.Id, acknowledged.Id}; !slices.Equal(got, want) {
			t.Errorf("List(%v) own ids = %v, want %v", req, got, want)
		}
	})
}

func TestAlertRepository_triggerTwice_secondNotTriggered(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	alert := createArmedTestAlert(t, repo)
	mustTrigger(t, repo, alert.Id, 1, "5")
	first := getTestAlert(t, repo, alert.Id)

	triggered, err := repo.Trigger(context.Background(), alert.Id, 1, "6")

	if err != nil || triggered {
		t.Fatalf("second Trigger = (%t, %v), want (false, nil)", triggered, err)
	}
	if got := getTestAlert(t, repo, alert.Id); !proto.Equal(got, first) {
		t.Errorf("row after second Trigger = %v, want it unchanged from %v", got, first)
	}
}

func TestAlertRepository_trigger_recordsUnacknowledgedNotification(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	alert := createArmedTestAlert(t, repo)

	// Truncated as the adapter clock is, so a stamp taken in the same microsecond is in bounds
	before := time.Now().UTC().Truncate(time.Microsecond)
	mustTrigger(t, repo, alert.Id, alert.ArmingRevision, "12.5")
	after := time.Now().UTC()

	got := getTestAlert(t, repo, alert.Id)
	if !stampedBetween(got.TriggeredAt, before, after) {
		t.Fatalf("TriggeredAt after Trigger = %v, want the adapter's UTC clock within [%v, %v]",
			got.TriggeredAt.AsTime(), before, after)
	}
	// The created row plus its notification: still enabled at the same arming revision, and a new
	// notification is unacknowledged
	want := cloneAlert(alert)
	want.TriggeredAt = got.TriggeredAt
	want.TriggerValue = "12.5"
	want.Acknowledged = false
	if !proto.Equal(got, want) {
		t.Errorf("row after Trigger = %v, want %v", got, want)
	}
}

func TestAlertRepository_triggerDisabled_notTriggered(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	alert := createArmedTestAlert(t, repo)
	mustUpdateEnabled(t, repo, alert.Id, false)

	triggered, err := repo.Trigger(context.Background(), alert.Id, 1, "5")

	if err != nil || triggered {
		t.Fatalf("Trigger on a disabled alert = (%t, %v), want (false, nil)", triggered, err)
	}
	if got := getTestAlert(t, repo, alert.Id); got.TriggeredAt != nil || got.TriggerValue != "" {
		t.Errorf("disabled alert has TriggeredAt %v, TriggerValue %q; want no trigger", got.TriggeredAt, got.TriggerValue)
	}
}

// createAcknowledgedTriggerTestAlert creates an armed alert, triggers it at revision 1 with 12.5,
// acknowledges it and returns the row as read back. Each caller gets its own row, so a case that
// changes it leaves every other case's starting state intact
func createAcknowledgedTriggerTestAlert(t *testing.T, repo repository.AlertRepository) *pb.AlertMessage {
	t.Helper()
	alert := createArmedTestAlert(t, repo)
	mustTrigger(t, repo, alert.Id, 1, "12.5")
	if n, err := repo.Acknowledge(context.Background(), alert.Id); err != nil || n != 1 {
		t.Fatalf("Acknowledge(%s) = (%d, %v), want (1, nil)", alert.Id, n, err)
	}
	notified := getTestAlert(t, repo, alert.Id)
	if !notified.Enabled || notified.TriggeredAt == nil || notified.TriggerValue != "12.5" || !notified.Acknowledged || notified.ArmingRevision != 1 {
		t.Fatalf("setup row = %v, want an enabled, acknowledged trigger of 12.5 at revision 1", notified)
	}
	return notified
}

func TestAlertRepository_updateEnabled_appliesRules(t *testing.T) {
	repo := alertTestBackend(t).Alert()

	t.Run("disableKeepsTriggerData", func(t *testing.T) {
		notified := createAcknowledgedTriggerTestAlert(t, repo)
		want := cloneAlert(notified)
		want.Enabled = false

		snapshot := mustUpdateEnabled(t, repo, notified.Id, false)

		if !proto.Equal(snapshot, want) {
			t.Errorf("UpdateEnabled(false) = %v, want %v", snapshot, want)
		}
		if got := getTestAlert(t, repo, notified.Id); !proto.Equal(snapshot, got) {
			t.Errorf("UpdateEnabled(false) snapshot %v differs from the row %v", snapshot, got)
		}
	})

	t.Run("enableRearmsWithNextRevision", func(t *testing.T) {
		notified := createAcknowledgedTriggerTestAlert(t, repo)
		want := cloneAlert(notified)
		want.Enabled = true
		want.TriggeredAt = nil
		want.TriggerValue = ""
		want.Acknowledged = false
		want.ArmingRevision = 2

		snapshot := mustUpdateEnabled(t, repo, notified.Id, true)

		if !proto.Equal(snapshot, want) {
			t.Errorf("UpdateEnabled(true) = %v, want %v", snapshot, want)
		}
		if got := getTestAlert(t, repo, notified.Id); !proto.Equal(snapshot, got) {
			t.Errorf("UpdateEnabled(true) snapshot %v differs from the row %v", snapshot, got)
		}
	})
}

func TestAlertRepository_acknowledge_onlyTriggeredArming(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	ctx := context.Background()

	t.Run("triggered", func(t *testing.T) {
		alert := createArmedTestAlert(t, repo)
		mustTrigger(t, repo, alert.Id, 1, "5")

		n, err := repo.Acknowledge(ctx, alert.Id)

		if err != nil || n != 1 {
			t.Fatalf("Acknowledge = (%d, %v), want (1, nil)", n, err)
		}
		if !getTestAlert(t, repo, alert.Id).Acknowledged {
			t.Errorf("triggered alert is not acknowledged after Acknowledge")
		}
	})

	t.Run("notTriggered", func(t *testing.T) {
		alert := createArmedTestAlert(t, repo)
		before := getTestAlert(t, repo, alert.Id)

		n, err := repo.Acknowledge(ctx, alert.Id)

		if err != nil || n != 0 {
			t.Fatalf("Acknowledge = (%d, %v), want (0, nil)", n, err)
		}
		if got := getTestAlert(t, repo, alert.Id); !proto.Equal(got, before) {
			t.Errorf("row after Acknowledge = %v, want it unchanged from %v", got, before)
		}
	})
}

func TestAlertRepository_delete_removesRow(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	alert := createArmedTestAlert(t, repo)

	n, err := repo.Delete(context.Background(), alert.Id)

	if err != nil || n != 1 {
		t.Fatalf("Delete = (%d, %v), want (1, nil)", n, err)
	}
	if _, err := repo.GetByID(context.Background(), alert.Id); !errors.Is(err, repository.ErrNotFound) {
		t.Errorf("GetByID after Delete: err = %v, want ErrNotFound", err)
	}
}

func TestAlertRepository_unknownID_notFound(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	ctx := context.Background()
	id := uuid.New().String()

	calls := []struct {
		name string
		call func() error
	}{
		{"GetByID", func() error { _, err := repo.GetByID(ctx, id); return err }},
		{"UpdateEnabledTrue", func() error { _, err := repo.UpdateEnabled(ctx, id, true); return err }},
		{"UpdateEnabledFalse", func() error { _, err := repo.UpdateEnabled(ctx, id, false); return err }},
		{"Delete", func() error { _, err := repo.Delete(ctx, id); return err }},
		{"Acknowledge", func() error { _, err := repo.Acknowledge(ctx, id); return err }},
	}
	for _, tc := range calls {
		t.Run(tc.name, func(t *testing.T) {
			if err := tc.call(); !errors.Is(err, repository.ErrNotFound) {
				t.Errorf("%s(unknown id): err = %v, want ErrNotFound", tc.name, err)
			}
		})
	}

	t.Run("Trigger", func(t *testing.T) {
		triggered, err := repo.Trigger(ctx, id, 1, "5")

		if err != nil || triggered {
			t.Errorf("Trigger(unknown id) = (%t, %v), want (false, nil)", triggered, err)
		}
	})
}

func TestAlertRepository_inexactEnum_rejectedByCheck(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()
	// The raw insert bypasses the adapter's validation, so only the table's CHECKs stand between it
	// and an inexact value
	storedExactly := func(t *testing.T, id string) {
		t.Helper()
		got := getTestAlert(t, repo, id)
		if got.Type != repository.AlertTypeTargetPrice || got.Direction != repository.AlertDirectionAbove {
			t.Errorf("stored Type %q Direction %q, want exactly %q %q",
				got.Type, got.Direction, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove)
		}
	}

	// The same INSERT with exact values succeeds, so each rejection below is its value's alone
	t.Run("exactValuesControl", func(t *testing.T) {
		id := uuid.New().String()

		if err := insertRawAlert(t, b, id, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, alertNow()); err != nil {
			t.Fatalf("insert of exact Type and Direction: %v", err)
		}
		storedExactly(t, id)
	})

	rejected := []struct {
		name      string
		typ       string
		direction string
		column    string
	}{
		{"lowercaseType", "target_price", repository.AlertDirectionAbove, repository.ColType},
		{"lowercaseDirection", repository.AlertTypeTargetPrice, "above", repository.ColDirection},
		// Fits varchar(12), so only the CHECK can refuse it; SQL Server's = ignores trailing spaces
		{"trailingSpaceTypeWithinWidth", "PROFIT_LOSS ", repository.AlertDirectionAbove, repository.ColType},
	}
	for _, tc := range rejected {
		t.Run(tc.name, func(t *testing.T) {
			err := insertRawAlert(t, b, uuid.New().String(), tc.typ, tc.direction, alertNow())

			if want := checkViolation(tc.column); !want.matches(err) {
				t.Errorf("insert of Type %q Direction %q: err = %v, want the %s", tc.typ, tc.direction, err, want.name)
			}
		})
	}

	// One space beyond the column width: PostgreSQL truncates excess spaces before the CHECK, and SQL
	// Server does too at its default settings. The value is refused by its column's CHECK or width,
	// or exactly the canonical value is stored; any other outcome fails
	overWidth := []struct {
		name      string
		typ       string
		direction string
		column    string
	}{
		{"trailingSpaceTypeOverWidth", "TARGET_PRICE ", repository.AlertDirectionAbove, repository.ColType},
		{"trailingSpaceDirectionOverWidth", repository.AlertTypeTargetPrice, "ABOVE ", repository.ColDirection},
	}
	for _, tc := range overWidth {
		t.Run(tc.name, func(t *testing.T) {
			id := uuid.New().String()

			err := insertRawAlert(t, b, id, tc.typ, tc.direction, alertNow())

			if err != nil {
				if check := checkViolation(tc.column); !check.matches(err) && !stringTruncation.matches(err) {
					t.Errorf("insert of Type %q Direction %q: err = %v, want the %s, a %s, or the exact value stored",
						tc.typ, tc.direction, err, check.name, stringTruncation.name)
				}
				return
			}
			storedExactly(t, id)
		})
	}
}

// insertRawAlertValues inserts, as insertRawAlert does, an alert on the seeded owner account and
// instrument with a plain INSERT and deletes it by id when the test ends. It also binds Threshold,
// TriggerValue, CreatedAt and TriggeredAt, each exactly as values gives it: text reaches the
// column's own input conversion, as a direct SQL write's literal does, so only the table's types and
// constraints judge values such as NaN and infinity.
func insertRawAlertValues(t *testing.T, b *sqlBackend, id string, values map[string]any) error {
	t.Helper()
	deleteAlertAtCleanup(t, b.Alert(), id)
	columns := []string{
		repository.ColID, repository.ColAccountID, repository.ColType, repository.ColInstrumentID,
		repository.ColDirection, repository.ColEnabled, repository.ColArmingRevision, repository.ColAcknowledged,
	}
	args := []any{
		id, testOwnerAccountID, repository.AlertTypeTargetPrice, testInstrumentID,
		repository.AlertDirectionAbove, true, 1, false,
	}
	for _, column := range []string{
		repository.ColThreshold, repository.ColTriggerValue, repository.ColCreatedAt, repository.ColTriggeredAt,
	} {
		value, ok := values[column]
		if !ok {
			t.Fatalf("insertRawAlertValues: no value for %s", column)
		}
		columns = append(columns, column)
		args = append(args, value)
	}
	quoted := make([]string, len(columns))
	placeholders := make([]string, len(columns))
	for i, column := range columns {
		quoted[i] = q(column)
		placeholders[i] = "?"
	}
	insertSQL := "INSERT INTO " + q(repository.TableAlerts) + " (" + strings.Join(quoted, ", ") + ")" +
		" VALUES (" + strings.Join(placeholders, ", ") + ")"
	return b.gormDB.WithContext(context.Background()).Exec(insertSQL, args...).Error
}

// PostgreSQL's numeric admits NaN and its timestamptz admits infinity and -infinity, which SQL
// Server's DECIMAL and datetimeoffset refuse. A direct write of NaN or of either infinity must fail
// on both dialects
func TestAlertRepository_nonFiniteValue_rejectedByDatabase(t *testing.T) {
	b := alertTestBackend(t)
	// ISO 8601 with microseconds, which timestamptz and datetimeoffset(6) both parse from text
	const timestampLayout = "2006-01-02T15:04:05.000000Z07:00"
	createdAt := alertNow()
	triggeredAt := createdAt.Add(time.Second)
	// Every value is bound as text, as a direct SQL write sends it. Each case below replaces exactly
	// one of these finite values, so its rejection is that value's alone
	finite := func() map[string]any {
		return map[string]any{
			repository.ColThreshold:    "1",
			repository.ColTriggerValue: "5",
			repository.ColCreatedAt:    createdAt.Format(timestampLayout),
			repository.ColTriggeredAt:  triggeredAt.Format(timestampLayout),
		}
	}

	t.Run("finiteValuesControl", func(t *testing.T) {
		id := uuid.New().String()

		if err := insertRawAlertValues(t, b, id, finite()); err != nil {
			t.Fatalf("insert of finite values: %v", err)
		}
		got := getTestAlert(t, b.Alert(), id)
		if got.Threshold != "1" || got.TriggerValue != "5" ||
			!got.CreatedAt.AsTime().Equal(createdAt) || !got.TriggeredAt.AsTime().Equal(triggeredAt) {
			t.Errorf("stored Threshold %q TriggerValue %q CreatedAt %v TriggeredAt %v, want %q %q %v %v",
				got.Threshold, got.TriggerValue, got.CreatedAt.AsTime(), got.TriggeredAt.AsTime(),
				"1", "5", createdAt, triggeredAt)
		}
	})

	// PostgreSQL refuses each value through its column's CHECK. SQL Server refuses the text while
	// converting it to the column's type, before any CHECK runs
	rejected := []struct {
		column      string
		value       string
		mssqlNumber int32
		mssqlText   string
	}{
		{repository.ColThreshold, "NaN", 8114, "to numeric"},
		{repository.ColTriggerValue, "NaN", 8114, "to numeric"},
		{repository.ColCreatedAt, "infinity", 241, "date and/or time"},
		{repository.ColTriggeredAt, "-infinity", 241, "date and/or time"},
	}
	for _, tc := range rejected {
		t.Run(tc.column+"_"+tc.value, func(t *testing.T) {
			values := finite()
			values[tc.column] = tc.value
			id := uuid.New().String()

			err := insertRawAlertValues(t, b, id, values)

			check := checkViolation(tc.column)
			want := dialectError{
				name:         fmt.Sprintf("%s or SQL Server conversion error %d", check.name, tc.mssqlNumber),
				pgStates:     check.pgStates,
				pgText:       check.pgText,
				mssqlNumbers: []int32{tc.mssqlNumber},
				mssqlText:    []string{tc.mssqlText},
			}
			if !want.matches(err) {
				t.Errorf("insert of %s %q: err = %v, want the %s", tc.column, tc.value, err, want.name)
			}
			var stored int64
			countSQL := "SELECT COUNT(*) FROM " + q(repository.TableAlerts) + " WHERE " + q(repository.ColID) + " = ?"
			if err := b.gormDB.WithContext(context.Background()).Raw(countSQL, id).Scan(&stored).Error; err != nil || stored != 0 {
				t.Errorf("rows with id %s after the rejected insert = (%d, %v), want (0, nil)", id, stored, err)
			}
		})
	}
}

func TestAlertRepository_cancelledContext_errorPropagated(t *testing.T) {
	repo := alertTestBackend(t).Alert()

	calls := []struct {
		name string
		// triggered triggers the alert first, so a call that ignored the cancellation would change it
		triggered bool
		// call reports the operation's result and whether that is its zero result
		call func(t *testing.T, ctx context.Context, id string) (result any, zero bool, err error)
	}{
		{"Create", false, func(t *testing.T, ctx context.Context, _ string) (any, bool, error) {
			alert, err := repo.Create(ctx, &pb.CreateAlertRequest{
				AccountId:    testOwnerAccountID,
				Type:         repository.AlertTypeTargetPrice,
				InstrumentId: testInstrumentID,
				Direction:    repository.AlertDirectionAbove,
				Threshold:    "1",
			})
			if alert != nil {
				deleteAlertAtCleanup(t, repo, alert.Id)
			}
			return alert, alert == nil, err
		}},
		{"List", false, func(_ *testing.T, ctx context.Context, _ string) (any, bool, error) {
			alerts, err := repo.List(ctx, &pb.ListAlertsRequest{AccountId: testOwnerAccountID})
			return alerts, alerts == nil, err
		}},
		{"GetByID", false, func(_ *testing.T, ctx context.Context, id string) (any, bool, error) {
			alert, err := repo.GetByID(ctx, id)
			return alert, alert == nil, err
		}},
		{"UpdateEnabledTrue", false, func(_ *testing.T, ctx context.Context, id string) (any, bool, error) {
			snapshot, err := repo.UpdateEnabled(ctx, id, true)
			return snapshot, snapshot == nil, err
		}},
		{"UpdateEnabledFalse", false, func(_ *testing.T, ctx context.Context, id string) (any, bool, error) {
			snapshot, err := repo.UpdateEnabled(ctx, id, false)
			return snapshot, snapshot == nil, err
		}},
		{"Delete", false, func(_ *testing.T, ctx context.Context, id string) (any, bool, error) {
			n, err := repo.Delete(ctx, id)
			return n, n == 0, err
		}},
		{"Trigger", false, func(_ *testing.T, ctx context.Context, id string) (any, bool, error) {
			triggered, err := repo.Trigger(ctx, id, 1, "5")
			return triggered, !triggered, err
		}},
		{"Acknowledge", true, func(_ *testing.T, ctx context.Context, id string) (any, bool, error) {
			n, err := repo.Acknowledge(ctx, id)
			return n, n == 0, err
		}},
	}
	for _, tc := range calls {
		t.Run(tc.name, func(t *testing.T) {
			alert := createArmedTestAlert(t, repo)
			if tc.triggered {
				mustTrigger(t, repo, alert.Id, 1, "5")
			}
			before := getTestAlert(t, repo, alert.Id)
			ctx, cancel := context.WithCancel(context.Background())
			cancel()

			result, zero, err := tc.call(t, ctx, alert.Id)

			if !errors.Is(err, context.Canceled) || errors.Is(err, repository.ErrNotFound) {
				t.Errorf("%s(cancelled context): err = %v, want context.Canceled, not ErrNotFound", tc.name, err)
			}
			if !zero {
				t.Errorf("%s(cancelled context) returned %v, want its zero result", tc.name, result)
			}
			if got := getTestAlert(t, repo, alert.Id); !proto.Equal(got, before) {
				t.Errorf("row after %s(cancelled context) = %v, want it unchanged from %v", tc.name, got, before)
			}
		})
	}
}

// unknownAlertReferences are well-formed create requests whose account or instrument id names no row,
// each with the foreign key that refuses it
var unknownAlertReferences = []struct {
	name       string
	req        *pb.CreateAlertRequest
	constraint string
}{
	{"unknownAccount", unknownReferenceRequest(uuid.NewString(), testInstrumentID), "FK_Alerts_Accounts"},
	{"unknownInstrument", unknownReferenceRequest(testOwnerAccountID, uuid.NewString()), "FK_Alerts_Instruments"},
	{"nilUUIDAccount", unknownReferenceRequest(uuid.Nil.String(), testInstrumentID), "FK_Alerts_Accounts"},
}

func unknownReferenceRequest(accountID, instrumentID string) *pb.CreateAlertRequest {
	return &pb.CreateAlertRequest{
		AccountId:    accountID,
		Type:         repository.AlertTypeTargetPrice,
		InstrumentId: instrumentID,
		Direction:    repository.AlertDirectionAbove,
		Threshold:    "1",
	}
}

// storedWithReferences lists the alerts of req's account that carry req's instrument
func storedWithReferences(t *testing.T, repo repository.AlertRepository, req *pb.CreateAlertRequest) []*pb.AlertMessage {
	t.Helper()
	alerts, err := repo.List(context.Background(), &pb.ListAlertsRequest{AccountId: req.AccountId})
	if err != nil {
		t.Fatalf("List(%s): %v", req.AccountId, err)
	}
	var stored []*pb.AlertMessage
	for _, alert := range alerts {
		if alert.InstrumentId == req.InstrumentId {
			stored = append(stored, alert)
		}
	}
	return stored
}

// The foreign key refuses the row; the error matches ErrAlertReferenceNotFound, keeps the driver's
// violation reachable and prints neither the constraint nor any other driver text
func TestAlertRepository_createUnknownReference_referenceNotFound(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	for _, ref := range unknownAlertReferences {
		t.Run(ref.name, func(t *testing.T) {
			alert, err := repo.Create(context.Background(), ref.req)

			if alert != nil {
				deleteAlertAtCleanup(t, repo, alert.Id)
				t.Errorf("Create(%s) returned %v, want nil", ref.name, alert)
			}
			want := foreignKeyViolation(ref.constraint)
			if !errors.Is(err, repository.ErrAlertReferenceNotFound) || !want.matches(err) || strings.Contains(err.Error(), ref.constraint) {
				t.Errorf("Create(%s): err = %v, want ErrAlertReferenceNotFound with the %s reachable and unprinted", ref.name, err, want.name)
			}
			if stored := storedWithReferences(t, repo, ref.req); len(stored) != 0 {
				t.Errorf("Create(%s) stored %v, want no row", ref.name, stored)
			}
		})
	}
}

// The alert repository driven through the real AlertServer handler: an account or instrument that
// names no row is NotFound with a fixed message, and nothing is stored
func TestAlertRepository_serverCreateUnknownReference_notFound(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	srv := server.NewAlertServer(repo)
	for _, ref := range unknownAlertReferences {
		t.Run(ref.name, func(t *testing.T) {
			created, err := srv.CreateAlert(context.Background(), ref.req)

			if created != nil {
				deleteAlertAtCleanup(t, repo, created.Id)
			}
			if st := status.Convert(err); st.Code() != codes.NotFound || st.Message() != "account or instrument not found" {
				t.Errorf("CreateAlert(%s) = %v %q, want NotFound %q", ref.name, st.Code(), st.Message(), "account or instrument not found")
			}
			if stored := storedWithReferences(t, repo, ref.req); len(stored) != 0 {
				t.Errorf("CreateAlert(%s) stored %v, want no row", ref.name, stored)
			}
		})
	}
}

// The AlertServer handler over the real repository: a create whose account or instrument names no
// row logs one warning in all, the repository's statement warning, and the handler adds none
func TestAlertRepository_serverCreateUnknownReference_oneWarning(t *testing.T) {
	b := alertTestBackend(t)
	for _, ref := range unknownAlertReferences {
		t.Run(ref.name, func(t *testing.T) {
			// GORM's own logger at the Warn level of the logger.Default the backend's gorm.Config
			// leaves in place, writing to a buffer instead of stdout
			var statementLog bytes.Buffer
			session := b.gormDB.Session(&gorm.Session{Logger: logger.New(stdlog.New(&statementLog, "", 0), logger.Config{LogLevel: logger.Warn})})
			srv := server.NewAlertServer(NewAlertRepository(session))
			std := log.StandardLogger()
			hook := new(logtest.Hook)
			previous := std.ReplaceHooks(log.LevelHooks{})
			std.AddHook(hook)
			t.Cleanup(func() { std.ReplaceHooks(previous) })

			created, err := srv.CreateAlert(context.Background(), ref.req)

			if created != nil {
				deleteAlertAtCleanup(t, b.Alert(), created.Id)
			}
			if status.Code(err) != codes.NotFound {
				t.Fatalf("CreateAlert(%s) = %v, want NotFound", ref.name, status.Code(err))
			}
			// logrus numbers its levels from Panic (0) upwards, so Warn and every more severe level
			// are the ones at or below WarnLevel
			handlerWarnings := 0
			for _, entry := range hook.AllEntries() {
				if entry.Level <= log.WarnLevel {
					handlerWarnings++
				}
			}
			got := statementLog.String()
			if strings.Count(got, "[warn] ") != 1 || !strings.Contains(got, "[warn] account or instrument not found") || handlerWarnings != 0 {
				t.Errorf("CreateAlert(%s) logged GORM output %q and %d handler entries at Warn or above, want the one %q statement warning and no handler entry", ref.name, got, handlerWarnings, "account or instrument not found")
			}
		})
	}
}

// budgetAlertRepository is the production alert repository over the backend's connection with
// maxPerAccount and maxStored in place of the default budget, so a test reaches a limit with a few
// rows. Every create through it takes the same create lock as the backend's own repository
func budgetAlertRepository(b *sqlBackend, maxPerAccount, maxStored int64) *AlertRepository {
	repo := NewAlertRepository(b.gormDB).(*AlertRepository)
	repo.maxPerAccount, repo.maxStored = maxPerAccount, maxStored
	return repo
}

// budgetCreateRequest asks for an armed TARGET_PRICE ABOVE alert at the threshold domain maximum on
// the account and the seeded instrument
func budgetCreateRequest(accountID string) *pb.CreateAlertRequest {
	return &pb.CreateAlertRequest{
		AccountId:    accountID,
		Type:         repository.AlertTypeTargetPrice,
		InstrumentId: testInstrumentID,
		Direction:    repository.AlertDirectionAbove,
		Threshold:    thresholdDomainMax,
	}
}

// countStoredAlerts counts with the statements Create counts with: the account's alerts or, for an
// empty accountID, every alert in the store
func countStoredAlerts(t *testing.T, b *sqlBackend, accountID string) int64 {
	t.Helper()
	query := b.gormDB.WithContext(context.Background()).Raw(alertCountSQL)
	if accountID != "" {
		query = b.gormDB.WithContext(context.Background()).Raw(alertCountByAccountSQL, accountID)
	}
	var n int64
	if err := query.Scan(&n).Error; err != nil {
		t.Fatalf("counting the alerts of account %q: %v", accountID, err)
	}
	return n
}

// assertOneCreatedRestRefused checks that exactly one of the concurrent creates inserted and that
// every other one returned no alert and the refusal
func assertOneCreatedRestRefused(t *testing.T, created []*pb.AlertMessage, errs []error, refusal error) {
	t.Helper()
	inserted := 0
	for i := range created {
		switch {
		case errs[i] == nil && created[i] != nil:
			inserted++
		case errors.Is(errs[i], refusal) && created[i] == nil:
		default:
			t.Errorf("creator %d: Create = (%v, %v), want an alert or (nil, %v)", i, created[i], errs[i], refusal)
		}
	}
	if inserted != 1 {
		t.Errorf("%d creators inserted an alert, want exactly 1", inserted)
	}
}

// holdAlertCreateLock takes Create's lock in a transaction of its own on another goroutine and returns
// once the lock is held. release ends that transaction and reports its error; the test's cleanup
// calls it too, so a test that stops early never leaves the lock held
func holdAlertCreateLock(t *testing.T, b *sqlBackend) (release func()) {
	t.Helper()
	held := make(chan struct{})
	done := make(chan struct{})
	result := make(chan error, 1)
	go func() {
		result <- b.gormDB.WithContext(context.Background()).Transaction(func(tx *gorm.DB) error {
			if err := lockAlertCreates(tx); err != nil {
				return err
			}
			close(held)
			<-done
			return nil
		})
	}()
	select {
	case <-held:
	case err := <-result:
		t.Fatalf("taking the create lock: %v", err)
	}
	var once sync.Once
	release = func() {
		once.Do(func() {
			close(done)
			if err := <-result; err != nil {
				t.Errorf("ending the transaction that held the create lock: %v", err)
			}
		})
	}
	t.Cleanup(release)
	return release
}

// An account at its budget is refused with ErrAccountAlertBudgetReached and gets no row, whatever state
// its alerts are in, and through the AlertServer handler the refusal is ResourceExhausted with its
// fixed message. Another account still creates
func TestAlertRepository_createAccountAtBudget_refusedOtherAccountCreates(t *testing.T) {
	b := alertTestBackend(t)
	const limit = 3
	repo := budgetAlertRepository(b, limit, repository.MaxStoredAlerts)
	full := createDisposableAccount(t, b)
	other := createDisposableAccount(t, b)
	stored := make([]*pb.AlertMessage, limit)
	for i := range limit {
		stored[i] = createAccountTestAlert(t, repo, full.Id, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, thresholdDomainMax)
	}
	// One triggered, one disabled and one armed alert: rows in every state count
	mustTrigger(t, repo, stored[0].Id, 1, "5")
	mustUpdateEnabled(t, repo, stored[1].Id, false)
	ctx := context.Background()

	refused, refusedErr := repo.Create(ctx, budgetCreateRequest(full.Id))
	served, servedErr := server.NewAlertServer(repo).CreateAlert(ctx, budgetCreateRequest(full.Id))
	created, createdErr := repo.Create(ctx, budgetCreateRequest(other.Id))

	if refused != nil || !errors.Is(refusedErr, repository.ErrAccountAlertBudgetReached) {
		t.Errorf("Create on the account at its budget = (%v, %v), want (nil, ErrAccountAlertBudgetReached)", refused, refusedErr)
	}
	if st := status.Convert(servedErr); served != nil || st.Code() != codes.ResourceExhausted || st.Message() != "account alert budget reached" {
		t.Errorf("CreateAlert on the account at its budget = (%v, %v %q), want (nil, ResourceExhausted %q)", served, st.Code(), st.Message(), "account alert budget reached")
	}
	if got := countStoredAlerts(t, b, full.Id); got != limit {
		t.Errorf("the account at its budget holds %d alerts, want %d", got, limit)
	}
	if createdErr != nil || created.GetAccountId() != other.Id {
		t.Fatalf("Create on another account = (%v, %v), want its alert", created, createdErr)
	}
	if got := countStoredAlerts(t, b, other.Id); got != 1 {
		t.Errorf("the other account holds %d alerts, want 1", got)
	}
}

// A store at its budget refuses every account with ErrAlertStoreBudgetReached, through the AlertServer
// handler as ResourceExhausted with its fixed message, and gets no row. An account at its own budget
// as well is refused for the account, the limit Create checks first. The store limit is the rows
// already stored plus one, so rows other tests left do not matter
func TestAlertRepository_createStoreAtBudget_refused(t *testing.T) {
	b := alertTestBackend(t)
	first := createDisposableAccount(t, b)
	second := createDisposableAccount(t, b)
	total := countStoredAlerts(t, b, "")
	repo := budgetAlertRepository(b, repository.MaxAlertsPerAccount, total+1)
	createAccountTestAlert(t, repo, first.Id, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, thresholdDomainMax)
	ctx := context.Background()

	otherAccount, otherErr := repo.Create(ctx, budgetCreateRequest(second.Id))
	sameAccount, sameErr := repo.Create(ctx, budgetCreateRequest(first.Id))
	served, servedErr := server.NewAlertServer(repo).CreateAlert(ctx, budgetCreateRequest(second.Id))
	bothFull, bothErr := budgetAlertRepository(b, 1, total+1).Create(ctx, budgetCreateRequest(first.Id))

	for _, tc := range []struct {
		name  string
		alert *pb.AlertMessage
		err   error
	}{{"another account", otherAccount, otherErr}, {"the account with the last alert", sameAccount, sameErr}} {
		if tc.alert != nil || !errors.Is(tc.err, repository.ErrAlertStoreBudgetReached) {
			t.Errorf("Create on %s at the store budget = (%v, %v), want (nil, ErrAlertStoreBudgetReached)", tc.name, tc.alert, tc.err)
		}
	}
	if st := status.Convert(servedErr); served != nil || st.Code() != codes.ResourceExhausted || st.Message() != "alert store budget reached" {
		t.Errorf("CreateAlert at the store budget = (%v, %v %q), want (nil, ResourceExhausted %q)", served, st.Code(), st.Message(), "alert store budget reached")
	}
	if bothFull != nil || !errors.Is(bothErr, repository.ErrAccountAlertBudgetReached) {
		t.Errorf("Create with the account and the store at their budgets = (%v, %v), want (nil, ErrAccountAlertBudgetReached)", bothFull, bothErr)
	}
	if got := countStoredAlerts(t, b, ""); got != total+1 {
		t.Errorf("the store holds %d alerts, want %d", got, total+1)
	}
	if got := countStoredAlerts(t, b, second.Id); got != 0 {
		t.Errorf("the refused account holds %d alerts, want 0", got)
	}
}

// Concurrent creates on an account one below its budget: exactly one inserts, every other one is
// refused with ErrAccountAlertBudgetReached and the account ends at its limit
func TestAlertRepository_createConcurrentAtAccountBudget_exactlyOne(t *testing.T) {
	b := alertTestBackend(t)
	const rounds, creators, limit = 5, 8, 3
	repo := budgetAlertRepository(b, limit, repository.MaxStoredAlerts)

	for round := range rounds {
		t.Run(fmt.Sprintf("round%d", round+1), func(t *testing.T) {
			account := createDisposableAccount(t, b)
			for range limit - 1 {
				createAccountTestAlert(t, repo, account.Id, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, thresholdDomainMax)
			}
			created := make([]*pb.AlertMessage, creators)
			errs := make([]error, creators)
			start := make(chan struct{})
			var wg sync.WaitGroup
			for i := range creators {
				wg.Go(func() {
					<-start
					created[i], errs[i] = repo.Create(context.Background(), budgetCreateRequest(account.Id))
				})
			}

			close(start)
			wg.Wait()

			assertOneCreatedRestRefused(t, created, errs, repository.ErrAccountAlertBudgetReached)
			if got := countStoredAlerts(t, b, account.Id); got != limit {
				t.Errorf("the account holds %d alerts, want its limit %d", got, limit)
			}
		})
	}
}

// Concurrent creates, each on an account of its own, while the store is one below its budget: exactly
// one inserts, every other one is refused with ErrAlertStoreBudgetReached and the store ends at its
// limit. Each round sets the limit from the rows stored as it starts
func TestAlertRepository_createConcurrentAtStoreBudget_exactlyOne(t *testing.T) {
	b := alertTestBackend(t)
	const rounds, creators = 5, 8
	accounts := make([]*pb.AccountMessage, creators)
	for i := range creators {
		accounts[i] = createDisposableAccount(t, b)
	}

	for round := range rounds {
		t.Run(fmt.Sprintf("round%d", round+1), func(t *testing.T) {
			limit := countStoredAlerts(t, b, "") + 1
			repo := budgetAlertRepository(b, repository.MaxAlertsPerAccount, limit)
			created := make([]*pb.AlertMessage, creators)
			errs := make([]error, creators)
			start := make(chan struct{})
			var wg sync.WaitGroup
			for i := range creators {
				wg.Go(func() {
					<-start
					created[i], errs[i] = repo.Create(context.Background(), budgetCreateRequest(accounts[i].Id))
				})
			}

			close(start)
			wg.Wait()

			for _, alert := range created {
				if alert != nil {
					deleteAlertAtCleanup(t, repo, alert.Id)
				}
			}
			assertOneCreatedRestRefused(t, created, errs, repository.ErrAlertStoreBudgetReached)
			if got := countStoredAlerts(t, b, ""); got != limit {
				t.Errorf("the store holds %d alerts, want its limit %d", got, limit)
			}
		})
	}
}

// While another transaction holds the create lock, a create waits and the caller's deadline ends the
// wait with context.DeadlineExceeded and no row. Lists, updates, triggers, acknowledgements and
// deletes take no lock and complete meanwhile; once the lock is released a create proceeds
func TestAlertRepository_createWhileCreateLockHeld_waitsUntilDeadline(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()
	account := createDisposableAccount(t, b)
	kept := createAccountTestAlert(t, repo, account.Id, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, thresholdDomainMax)
	deleted := createAccountTestAlert(t, repo, account.Id, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, thresholdDomainMax)
	release := holdAlertCreateLock(t, b)
	others, cancelOthers := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancelOthers()
	const wait = 500 * time.Millisecond
	// Taken before the deadline is set, so the deadline is at least wait after it
	began := time.Now()
	ctx, cancel := context.WithTimeout(context.Background(), wait)
	defer cancel()

	waited, waitErr := repo.Create(ctx, budgetCreateRequest(account.Id))
	elapsed := time.Since(began)
	_, listErr := repo.List(others, &pb.ListAlertsRequest{AccountId: account.Id})
	_, triggerErr := repo.Trigger(others, kept.Id, 1, "5")
	_, acknowledgeErr := repo.Acknowledge(others, kept.Id)
	_, updateErr := repo.UpdateEnabled(others, kept.Id, true)
	_, deleteErr := repo.Delete(others, deleted.Id)
	release()
	after, afterErr := repo.Create(context.Background(), budgetCreateRequest(account.Id))

	if waited != nil || !errors.Is(waitErr, context.DeadlineExceeded) || elapsed < wait {
		t.Errorf("Create while the lock is held = (%v, %v) after %v, want (nil, context.DeadlineExceeded) after at least %v", waited, waitErr, elapsed, wait)
	}
	if err := errors.Join(listErr, triggerErr, acknowledgeErr, updateErr, deleteErr); err != nil {
		t.Errorf("List, Trigger, Acknowledge, UpdateEnabled and Delete while the lock is held: %v, want no error", err)
	}
	if afterErr != nil || after.GetAccountId() != account.Id {
		t.Fatalf("Create after the lock is released = (%v, %v), want its alert", after, afterErr)
	}
	if got := countStoredAlerts(t, b, account.Id); got != 2 {
		t.Errorf("the account holds %d alerts, want 2: the kept one and the one created after the release", got)
	}
}

// FK_Alerts_Accounts cascades: purging an account through AccountService's DeleteAccountsOlderThan,
// the call the hourly purge of AGGREGATOR accounts makes, removes that account's alert and leaves
// another account and its alert unchanged. Without the cascade the alert row refuses the purge with a
// foreign key violation. Both accounts are disposable, so no seeded row is purged
func TestAlertRepository_accountPurged_alertsDeletedByCascade(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()
	ctx := context.Background()
	purged := createDisposableAccount(t, b)
	kept := createDisposableAccount(t, b)
	purgedAlert := createAccountTestAlert(t, repo, purged.Id, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, thresholdDomainMax)
	keptAlert := createAccountTestAlert(t, repo, kept.Id, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, thresholdDomainMax)

	resp, err := server.NewAccountServer(b.Account()).DeleteAccountsOlderThan(ctx, &pb.DeleteAccountsOlderThanRequest{
		Before: timestamppb.Now(),
		Origin: purged.Origin,
	})

	if err != nil || resp.GetAffected() != 1 {
		t.Fatalf("DeleteAccountsOlderThan(origin %s) = (%v, %v), want affected 1", purged.Origin, resp, err)
	}
	if _, err := b.Account().GetByID(ctx, purged.Id); !errors.Is(err, repository.ErrNotFound) {
		t.Errorf("GetByID(purged account %s) error = %v, want ErrNotFound", purged.Id, err)
	}
	if _, err := repo.GetByID(ctx, purgedAlert.Id); !errors.Is(err, repository.ErrNotFound) {
		t.Errorf("GetByID(purged account's alert %s) error = %v, want ErrNotFound", purgedAlert.Id, err)
	}
	if got, err := repo.GetByID(ctx, keptAlert.Id); err != nil || !proto.Equal(got, keptAlert) {
		t.Errorf("GetByID(kept account's alert %s) = (%v, %v), want (%v, nil)", keptAlert.Id, got, err, keptAlert)
	}
	if got, err := b.Account().GetByID(ctx, kept.Id); err != nil || !proto.Equal(got, kept) {
		t.Errorf("GetByID(kept account %s) = (%v, %v), want (%v, nil)", kept.Id, got, err, kept)
	}
}

// mssqlMessageError adds the message go-mssqldb's Error gives beside its number
type mssqlMessageError interface {
	mssqlDriverError
	SQLErrorMessage() string
}

// The fixed wording of SQL Server's English message for error 547; no other language uses it
const mssqlEnglishConflictWording = "statement conflicted with the"

// setLanguageSQL is SET LANGUAGE with the name as a Unicode literal, its quotes doubled
func setLanguageSQL(language string) string {
	return "SET LANGUAGE N'" + strings.ReplaceAll(language, "'", "''") + "'"
}

// inSessionLanguage runs fn on one pooled SQL Server connection set to language, then gives the
// connection back in the language it had. Both SET LANGUAGE statements carry no parameters, so
// go-mssqldb sends each as a plain batch and the setting holds for the session; inside
// sp_executesql it would end with the call. A connection whose language cannot be restored is
// discarded instead of returned to the pool, where the other tests expect English messages
func inSessionLanguage(t *testing.T, b *sqlBackend, language string, fn func(session *gorm.DB)) {
	t.Helper()
	err := b.gormDB.WithContext(context.Background()).Connection(func(tx *gorm.DB) error {
		// Every statement through session gets a fresh statement on the pinned connection
		session := tx.Session(&gorm.Session{NewDB: true})
		var original string
		if err := session.Raw("SELECT @@LANGUAGE").Scan(&original).Error; err != nil {
			return fmt.Errorf("reading the session language: %w", err)
		}
		defer func() {
			if err := session.Exec(setLanguageSQL(original)).Error; err != nil {
				t.Errorf("restoring session language %s: %v; discarding the connection", original, err)
				if conn, ok := tx.Statement.ConnPool.(*dbsql.Conn); ok {
					// ErrBadConn from Raw makes database/sql close the connection rather than pool it
					_ = conn.Raw(func(any) error { return driver.ErrBadConn })
				}
			}
		}()
		if err := session.Exec(setLanguageSQL(language)).Error; err != nil {
			return fmt.Errorf("setting session language %s: %w", language, err)
		}
		var current string
		if err := session.Raw("SELECT @@LANGUAGE").Scan(&current).Error; err != nil || current != language {
			return fmt.Errorf("session language after setting %s = (%q, %v), want %q", language, current, err, language)
		}
		fn(session)
		return nil
	})
	if err != nil {
		t.Fatalf("on a connection in session language %s: %v", language, err)
	}
}

// SQL Server words error 547 in the session language, and a foreign-key conflict is still an unknown
// reference in every one. Each language delimits the constraint name differently: German quotes it,
// Dutch leaves it bare and Hungarian uses „”
func TestAlertRepository_createUnknownReferenceLocalizedSession_referenceNotFound(t *testing.T) {
	b := alertTestBackend(t)
	if dialect := b.gormDB.Dialector.Name(); dialect != "sqlserver" {
		t.Skipf("%s reports every foreign-key violation as SQLSTATE 23503 whatever lc_messages says; only SQL Server's error 547 needs its message to tell a foreign key from a CHECK", dialect)
	}
	for _, language := range []string{"Deutsch", "Nederlands", "magyar"} {
		t.Run(language, func(t *testing.T) {
			inSessionLanguage(t, b, language, func(session *gorm.DB) {
				repo := NewAlertRepository(session)
				for _, ref := range unknownAlertReferences {
					t.Run(ref.name, func(t *testing.T) {
						alert, err := repo.Create(context.Background(), ref.req)

						if alert != nil {
							deleteAlertAtCleanup(t, b.Alert(), alert.Id)
							t.Errorf("Create(%s) returned %v, want nil", ref.name, alert)
						}
						// The driver's own message proves the session's wording is not English
						var driverErr mssqlMessageError
						if !errors.As(err, &driverErr) || driverErr.SQLErrorNumber() != 547 ||
							!strings.Contains(driverErr.SQLErrorMessage(), ref.constraint) ||
							strings.Contains(driverErr.SQLErrorMessage(), mssqlEnglishConflictWording) {
							t.Fatalf("Create(%s): err = %v, want SQL Server error 547 naming %s in %s wording", ref.name, err, ref.constraint, language)
						}
						if !errors.Is(err, repository.ErrAlertReferenceNotFound) || strings.Contains(err.Error(), ref.constraint) {
							t.Errorf("Create(%s): err = %q, want ErrAlertReferenceNotFound without the constraint name", ref.name, err)
						}
						if stored := storedWithReferences(t, b.Alert(), ref.req); len(stored) != 0 {
							t.Errorf("Create(%s) stored %v, want no row", ref.name, stored)
						}
					})
				}
			})
		})
	}
}

func TestAlertRepository_updateEnabledStatementFails_errorPropagated(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	// The RPC validates ids before the repository sees them; here the malformed id makes the first
	// UPDATE inside the transaction fail, and that failure must surface rather than a miss
	const id = "not-a-uuid"

	cases := []struct {
		name    string
		enabled bool
	}{
		{"rearm", true},
		{"disable", false},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			snapshot, err := repo.UpdateEnabled(context.Background(), id, tc.enabled)

			if !invalidUUIDText.matches(err) || errors.Is(err, repository.ErrNotFound) {
				t.Errorf("UpdateEnabled(%q, %t): err = %v, want the %s, not ErrNotFound", id, tc.enabled, err, invalidUUIDText.name)
			}
			if snapshot != nil {
				t.Errorf("UpdateEnabled(%q, %t) returned %v, want nil", id, tc.enabled, snapshot)
			}
		})
	}
}

// UpdateEnabled reads its snapshot inside its UPDATE's transaction, so a read that fails after the
// UPDATE succeeded must fail the call and roll the UPDATE back. The observed repository's callbacks
// record a successful UPDATE of the Alerts table and fail the first Alerts query after it before the
// query reaches the database; the unobserved backend then reads the row back
func TestAlertRepository_updateEnabledSnapshotReadFails_errorPropagatedRowUnchanged(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()

	cases := []struct {
		name    string
		enabled bool
		// triggered triggers the alert first, so a re-arm that committed would clear its trigger
		triggered bool
	}{
		{"rearm", true, true},
		{"disable", false, false},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			alert := createArmedTestAlert(t, repo)
			if tc.triggered {
				mustTrigger(t, repo, alert.Id, 1, "5")
			}
			before := getTestAlert(t, repo, alert.Id)
			observed := openObservedAlertGORM(t, b)
			injected := errors.New("injected snapshot read failure")
			// Both callbacks run on the goroutine that calls UpdateEnabled, this one
			var updated, readFailed bool
			if err := observed.Callback().Raw().After("gorm:raw").Register("alert_test:record_snapshot_update", func(db *gorm.DB) {
				if db.Error == nil && strings.HasPrefix(db.Statement.SQL.String(), "UPDATE "+q(repository.TableAlerts)+" ") {
					updated = true
				}
			}); err != nil {
				t.Fatalf("registering the UPDATE recorder: %v", err)
			}
			if err := observed.Callback().Query().Before("gorm:query").Register("alert_test:fail_snapshot_read", func(db *gorm.DB) {
				if updated && !readFailed && db.Statement.Schema != nil && db.Statement.Schema.Table == repository.TableAlerts {
					readFailed = true
					db.AddError(injected)
				}
			}); err != nil {
				t.Fatalf("registering the read failure: %v", err)
			}

			snapshot, err := NewAlertRepository(observed).UpdateEnabled(context.Background(), alert.Id, tc.enabled)

			if !readFailed {
				t.Fatalf("UpdateEnabled(%t) ran no Alerts query after a successful UPDATE, so no read failed", tc.enabled)
			}
			if !errors.Is(err, injected) || errors.Is(err, repository.ErrNotFound) {
				t.Errorf("UpdateEnabled(%t) whose snapshot read failed: err = %v, want the read's error, not ErrNotFound", tc.enabled, err)
			}
			if snapshot != nil {
				t.Errorf("UpdateEnabled(%t) whose snapshot read failed returned %v, want nil", tc.enabled, snapshot)
			}
			if got := getTestAlert(t, repo, alert.Id); !proto.Equal(got, before) {
				t.Errorf("row after UpdateEnabled(%t) whose snapshot read failed = %v, want it unchanged from %v", tc.enabled, got, before)
			}
		})
	}
}

// Acknowledge must report a failed acknowledge UPDATE rather than read the row and report an arming
// that has not triggered. The observed repository's callback fails that UPDATE alone before it
// reaches the database, so the read that follows a zero-row UPDATE would succeed
func TestAlertRepository_acknowledgeStatementFails_errorPropagatedRowUnchanged(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()
	alert := createArmedTestAlert(t, repo)
	mustTrigger(t, repo, alert.Id, 1, "5")
	before := getTestAlert(t, repo, alert.Id)
	if before.TriggeredAt == nil || before.Acknowledged {
		t.Fatalf("setup row = %v, want an unacknowledged trigger", before)
	}
	observed := openObservedAlertGORM(t, b)
	injected := errors.New("injected acknowledge failure")
	// Statement.SQL holds the statement with the dialect's bind variables, so it is matched on the text
	// before the first one; no other alert statement sets Acknowledged first. The callback runs on the
	// goroutine that calls Acknowledge, this one
	acknowledgeStart, _, _ := strings.Cut(alertAcknowledgeSQL, "?")
	failed := false
	if err := observed.Callback().Raw().Before("gorm:raw").Register("alert_test:fail_acknowledge", func(db *gorm.DB) {
		if strings.HasPrefix(db.Statement.SQL.String(), acknowledgeStart) {
			failed = true
			db.AddError(injected)
		}
	}); err != nil {
		t.Fatalf("registering the acknowledge failure: %v", err)
	}

	n, err := NewAlertRepository(observed).Acknowledge(context.Background(), alert.Id)

	if !failed {
		t.Fatalf("Acknowledge(%s) ran no acknowledge UPDATE, so none failed", alert.Id)
	}
	if !errors.Is(err, injected) || errors.Is(err, repository.ErrNotFound) {
		t.Errorf("Acknowledge(%s) whose UPDATE failed: err = %v, want the UPDATE's error, not ErrNotFound", alert.Id, err)
	}
	if n != 0 {
		t.Errorf("Acknowledge(%s) whose UPDATE failed = %d, want 0", alert.Id, n)
	}
	if got := getTestAlert(t, repo, alert.Id); !proto.Equal(got, before) {
		t.Errorf("row after Acknowledge whose UPDATE failed = %v, want it unchanged and unacknowledged, as %v", got, before)
	}
}

func TestAlertRepository_listSameCreatedAt_higherIdFirst(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()

	orders := []struct {
		name              string
		insertHigherFirst bool
	}{
		{"lowerIdInsertedFirst", false},
		{"higherIdInsertedFirst", true},
	}
	for _, tc := range orders {
		t.Run(tc.name, func(t *testing.T) {
			// Ids differing only in the last hex digit order alike on both dialects: PostgreSQL compares
			// uuid bytes left to right, SQL Server compares the last six-byte group first
			base := uuid.New().String()
			lower, higher := base[:len(base)-1]+"0", base[:len(base)-1]+"f"
			inserted := []string{lower, higher}
			if tc.insertHigherFirst {
				inserted = []string{higher, lower}
			}
			createdAt := alertNow()
			for _, id := range inserted {
				if err := insertRawAlert(t, b, id, repository.AlertTypeTargetPrice, repository.AlertDirectionAbove, createdAt); err != nil {
					t.Fatalf("insert %s: %v", id, err)
				}
				if stored := getTestAlert(t, repo, id).CreatedAt.AsTime(); !stored.Equal(createdAt) {
					t.Fatalf("alert %s CreatedAt read back as %v, want the shared %v", id, stored, createdAt)
				}
			}

			got := listOwnAlertIDs(t, repo, &pb.ListAlertsRequest{AccountId: testOwnerAccountID}, lower, higher)

			if want := []string{higher, lower}; !slices.Equal(got, want) {
				t.Errorf("List own ids at one CreatedAt = %v, want the higher id first %v", got, want)
			}
		})
	}
}

// The three concurrency cases release every goroutine through one closed channel and collect with a
// WaitGroup; goroutines only record results, and the test goroutine asserts after Wait.

func TestAlertRepository_triggerConcurrent_exactlyOne(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	const rounds, evaluators = 10, 8

	for round := range rounds {
		t.Run(fmt.Sprintf("round%d", round+1), func(t *testing.T) {
			alert := createArmedTestAlert(t, repo)
			values := make([]string, evaluators)
			triggered := make([]bool, evaluators)
			errs := make([]error, evaluators)
			start := make(chan struct{})
			var wg sync.WaitGroup
			for i := range evaluators {
				values[i] = fmt.Sprintf("%d.25", i+1)
				wg.Go(func() {
					<-start
					triggered[i], errs[i] = repo.Trigger(context.Background(), alert.Id, 1, values[i])
				})
			}

			close(start)
			wg.Wait()

			winner := -1
			for i := range evaluators {
				if errs[i] != nil {
					t.Fatalf("evaluator %d: Trigger: %v", i, errs[i])
				}
				if triggered[i] {
					if winner >= 0 {
						t.Fatalf("evaluators %d and %d both triggered arming 1", winner, i)
					}
					winner = i
				}
			}
			if winner < 0 {
				t.Fatalf("no evaluator triggered the armed alert")
			}
			if got := getTestAlert(t, repo, alert.Id).TriggerValue; got != values[winner] {
				t.Errorf("TriggerValue = %q, want the winner's %q", got, values[winner])
			}
		})
	}
}

func TestAlertRepository_staleRevisionAfterRearm_notTriggered(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	ctx := context.Background()
	alert := createArmedTestAlert(t, repo)
	mustTrigger(t, repo, alert.Id, 1, "5")
	if rearmed := mustUpdateEnabled(t, repo, alert.Id, true); rearmed.ArmingRevision != 2 {
		t.Fatalf("re-arm gave revision %d, want 2", rearmed.ArmingRevision)
	}

	// An evaluator still holding revision 1 sees TriggeredAt null again after the re-arm
	stale, staleErr := repo.Trigger(ctx, alert.Id, 1, "6")
	current, currentErr := repo.Trigger(ctx, alert.Id, 2, "7")
	repeat, repeatErr := repo.Trigger(ctx, alert.Id, 2, "8")

	if staleErr != nil || stale {
		t.Errorf("Trigger at stale revision 1 = (%t, %v), want (false, nil)", stale, staleErr)
	}
	if currentErr != nil || !current {
		t.Errorf("Trigger at revision 2 = (%t, %v), want (true, nil)", current, currentErr)
	}
	if repeatErr != nil || repeat {
		t.Errorf("repeated Trigger at revision 2 = (%t, %v), want (false, nil)", repeat, repeatErr)
	}
	final := getTestAlert(t, repo, alert.Id)
	if final.ArmingRevision != 2 || final.TriggerValue != "7" || final.TriggeredAt == nil {
		t.Errorf("final row = %v, want revision 2 triggered with 7", final)
	}
}

func TestAlertRepository_updateEnabledConcurrent_returnsOwnSnapshot(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	const rounds = 10
	writes := []bool{true, true, true, false, false}

	for round := range rounds {
		t.Run(fmt.Sprintf("round%d", round+1), func(t *testing.T) {
			alert := createArmedTestAlert(t, repo)
			startRevision := alert.ArmingRevision
			snapshots := make([]*pb.AlertMessage, len(writes))
			errs := make([]error, len(writes))
			var triggerErr error
			start := make(chan struct{})
			var wg sync.WaitGroup
			for i, enabled := range writes {
				wg.Go(func() {
					<-start
					snapshots[i], errs[i] = repo.UpdateEnabled(context.Background(), alert.Id, enabled)
				})
			}
			wg.Go(func() {
				<-start
				_, triggerErr = repo.Trigger(context.Background(), alert.Id, startRevision, "5")
			})

			close(start)
			wg.Wait()

			if triggerErr != nil {
				t.Fatalf("Trigger: %v", triggerErr)
			}
			var rearmRevisions []int32
			highest := startRevision
			for i, enabled := range writes {
				if errs[i] != nil {
					t.Fatalf("UpdateEnabled(%t) #%d: %v", enabled, i, errs[i])
				}
				snapshot := snapshots[i]
				if snapshot.Enabled != enabled {
					t.Errorf("UpdateEnabled(%t) #%d returned Enabled %t", enabled, i, snapshot.Enabled)
				}
				if enabled {
					if snapshot.TriggeredAt != nil || snapshot.TriggerValue != "" || snapshot.Acknowledged {
						t.Errorf("UpdateEnabled(true) #%d returned trigger data %v", i, snapshot)
					}
					rearmRevisions = append(rearmRevisions, snapshot.ArmingRevision)
				}
				highest = max(highest, snapshot.ArmingRevision)
			}
			slices.Sort(rearmRevisions)
			if want := []int32{startRevision + 1, startRevision + 2, startRevision + 3}; !slices.Equal(rearmRevisions, want) {
				t.Errorf("re-arm snapshots have revisions %v, want %v", rearmRevisions, want)
			}
			// A trigger at the starting revision can only precede every re-arm, so none survives them
			final := getTestAlert(t, repo, alert.Id)
			if final.ArmingRevision != highest || final.TriggeredAt != nil || final.TriggerValue != "" {
				t.Errorf("final row = %v, want revision %d with no trigger", final, highest)
			}
		})
	}
}

// A row lock another transaction holds, requested without waiting: PostgreSQL's lock_not_available
// and SQL Server's lock request time-out, which NOWAIT raises at once
var lockNotAvailable = dialectError{name: "lock not available", pgStates: []string{"55P03"}, mssqlNumbers: []int32{1222}}

// alertReadBoundary holds an alert repository between UpdateEnabled's UPDATE and its snapshot read.
// Its callbacks record the connection each of the two statements runs on, and the first query of the
// Alerts table after a successful UPDATE of that table signals reached and waits for open before it
// runs. While it waits, the call holds every lock its UPDATE took, so a statement on another
// connection meets exactly the locks the read is made under
type alertReadBoundary struct {
	reached  chan struct{}
	release  chan struct{}
	openOnce sync.Once
	mu       sync.Mutex
	// The connection, a transaction or the pool itself, that the UPDATE and the held read ran on
	updatePool gorm.ConnPool
	readPool   gorm.ConnPool
	updated    bool
	held       bool
}

// afterRaw records the connection of the first UPDATE of the Alerts table that succeeds
func (rb *alertReadBoundary) afterRaw(db *gorm.DB) {
	if db.Error != nil || !strings.HasPrefix(db.Statement.SQL.String(), "UPDATE "+q(repository.TableAlerts)+" ") {
		return
	}
	rb.mu.Lock()
	defer rb.mu.Unlock()
	if !rb.updated {
		rb.updated, rb.updatePool = true, db.Statement.ConnPool
	}
}

// beforeQuery holds the first query of the Alerts table that follows the recorded UPDATE until open;
// every other query passes
func (rb *alertReadBoundary) beforeQuery(db *gorm.DB) {
	if db.Error != nil || db.Statement.Schema == nil || db.Statement.Schema.Table != repository.TableAlerts {
		return
	}
	rb.mu.Lock()
	hold := rb.updated && !rb.held
	if hold {
		rb.held, rb.readPool = true, db.Statement.ConnPool
	}
	rb.mu.Unlock()
	if hold {
		rb.reached <- struct{}{}
		<-rb.release
	}
}

// open lets the held read run, and any later one pass. Calling it again does nothing
func (rb *alertReadBoundary) open() { rb.openOnce.Do(func() { close(rb.release) }) }

// pools returns the connections the UPDATE and the held read ran on
func (rb *alertReadBoundary) pools() (update, read gorm.ConnPool) {
	rb.mu.Lock()
	defer rb.mu.Unlock()
	return rb.updatePool, rb.readPool
}

// openObservedAlertGORM opens a GORM instance of its own, with the backend's dialector, naming
// strategy and logger, for a test to register callbacks on. GORM keeps callbacks per instance, so the
// shared backend runs unobserved. The dialector wraps the backend's open pool, so Open connects
// nothing and a repository built on the instance draws its connections from that pool. The instance
// is never closed: closing it would close the shared pool
func openObservedAlertGORM(t *testing.T, b *sqlBackend) *gorm.DB {
	t.Helper()
	observed, err := gorm.Open(b.gormDB.Dialector, &gorm.Config{NamingStrategy: dbNamer{}, DisableAutomaticPing: true, Logger: b.gormDB.Logger})
	if err != nil {
		t.Fatalf("opening GORM on the backend's pool: %v", err)
	}
	return observed
}

// newAlertReadBoundaryRepository builds the production alert repository over an observed GORM
// instance (openObservedAlertGORM) and registers an alertReadBoundary's callbacks there
func newAlertReadBoundaryRepository(t *testing.T, b *sqlBackend) (repository.AlertRepository, *alertReadBoundary) {
	t.Helper()
	observed := openObservedAlertGORM(t, b)
	boundary := &alertReadBoundary{reached: make(chan struct{}, 1), release: make(chan struct{})}
	if err := observed.Callback().Raw().After("gorm:raw").Register("alert_test:record_update", boundary.afterRaw); err != nil {
		t.Fatalf("registering the UPDATE recorder: %v", err)
	}
	if err := observed.Callback().Query().Before("gorm:query").Register("alert_test:hold_read", boundary.beforeQuery); err != nil {
		t.Fatalf("registering the read hold: %v", err)
	}
	return NewAlertRepository(observed), boundary
}

type updateEnabledResult struct {
	snapshot *pb.AlertMessage
	err      error
}

// startUpdateEnabled calls repo.UpdateEnabled on a goroutine of its own and returns the channel its
// one result arrives on. Its cleanup opens the boundary and waits for the call, so a case that stops
// early still ends the call's transaction. Registered after the alert is created, the cleanup runs
// before the alert's own cleanup deletes the row
func startUpdateEnabled(t *testing.T, repo repository.AlertRepository, boundary *alertReadBoundary, id string, enabled bool) <-chan updateEnabledResult {
	t.Helper()
	result := make(chan updateEnabledResult, 1)
	var wg sync.WaitGroup
	wg.Go(func() {
		snapshot, err := repo.UpdateEnabled(context.Background(), id, enabled)
		result <- updateEnabledResult{snapshot, err}
	})
	t.Cleanup(func() {
		boundary.open()
		wg.Wait()
	})
	return result
}

// updateEnabledRow is the row UpdateEnabled(enabled) leaves when it runs on prev: a re-arm enables,
// clears the trigger fields and advances the arming revision, and a disable changes Enabled alone
func updateEnabledRow(prev *pb.AlertMessage, enabled bool) *pb.AlertMessage {
	row := cloneAlert(prev)
	row.Enabled = enabled
	if enabled {
		row.TriggeredAt = nil
		row.TriggerValue = ""
		row.Acknowledged = false
		row.ArmingRevision++
	}
	return row
}

// alertRowWriter is a production write statement with the arguments alert.go binds to it, and the row
// it leaves when it runs on prev
type alertRowWriter struct {
	name  string
	sql   string
	args  []any
	apply func(prev *pb.AlertMessage) *pb.AlertMessage
}

// updateEnabledWriter is UpdateEnabled's statement, the PATCH that re-arms or disables the alert
func updateEnabledWriter(id string, enabled bool) alertRowWriter {
	w := alertRowWriter{name: "disabling PATCH", sql: alertDisableSQL, args: []any{false, id}}
	if enabled {
		w = alertRowWriter{name: "re-arming PATCH", sql: alertRearmSQL, args: []any{true, false, id}}
	}
	w.apply = func(prev *pb.AlertMessage) *pb.AlertMessage { return updateEnabledRow(prev, enabled) }
	return w
}

// triggerAlertWriter is Trigger's statement for an evaluator that listed the arming armingRevision. It
// binds its own trigger time, so the row it leaves is known exactly
func triggerAlertWriter(id string, armingRevision int32, triggerValue string) alertRowWriter {
	triggeredAt := alertNow()
	return alertRowWriter{
		name: fmt.Sprintf("trigger of arming %d", armingRevision),
		sql:  alertTriggerSQL,
		args: []any{triggeredAt, decimalText{Text: triggerValue, Valid: true}, false, id, armingRevision, true},
		apply: func(prev *pb.AlertMessage) *pb.AlertMessage {
			row := cloneAlert(prev)
			row.TriggeredAt = timestamppb.New(triggeredAt)
			row.TriggerValue = triggerValue
			row.Acknowledged = false
			return row
		},
	}
}

// alertRowLockNoWaitSQL selects an alert's row under an update lock that is refused at once, rather
// than awaited, while another transaction holds the row: PostgreSQL's FOR UPDATE NOWAIT, and SQL
// Server's UPDLOCK, ROWLOCK and NOWAIT table hints
func alertRowLockNoWaitSQL(t *testing.T, b *sqlBackend) string {
	t.Helper()
	selectRow := "SELECT " + q(repository.ColArmingRevision) + " FROM " + q(repository.TableAlerts)
	byID := " WHERE " + q(repository.ColID) + " = ?"
	switch dialect := b.gormDB.Dialector.Name(); dialect {
	case "postgres":
		return selectRow + byID + " FOR UPDATE NOWAIT"
	case "sqlserver":
		return selectRow + " WITH (UPDLOCK, ROWLOCK, NOWAIT)" + byID
	default:
		t.Fatalf("no row lock without waiting is defined for dialect %s", dialect)
		return ""
	}
}

// writeLockedAlertRow is a competing writer on the shared backend, on a pooled connection of its own.
// In one transaction it takes the alert's row with lockSQL, which fails at once with lockNotAvailable
// instead of waiting while another transaction holds the row, then runs w and commits. It returns the
// rows w changed; a transaction that fails changes none
func writeLockedAlertRow(b *sqlBackend, lockSQL, id string, w alertRowWriter) (int64, error) {
	var changed int64
	err := b.gormDB.WithContext(context.Background()).Transaction(func(tx *gorm.DB) error {
		var revisions []int32
		if err := tx.Raw(lockSQL, id).Scan(&revisions).Error; err != nil {
			return err
		}
		if len(revisions) != 1 {
			return fmt.Errorf("the row lock selected %d rows of alert %s, want 1", len(revisions), id)
		}
		res := tx.Exec(w.sql, w.args...)
		changed = res.RowsAffected
		return res.Error
	})
	if err != nil {
		return 0, err
	}
	return changed, nil
}

// UpdateEnabled reads its snapshot inside its UPDATE's transaction, while that UPDATE's row lock is
// held. The case holds the call between the two statements and there runs each competing production
// writer on another connection, taking the row without waiting. Every one is refused and the UPDATE
// and the read share one transaction, so the reply can only be the state the call wrote. Once the call
// returns, the same writers take the row and change it: the refusal came from the call's own lock. An
// UpdateEnabled that commits before it reads lets the writers in and fails here, whatever order the
// writes of the concurrent case above happen to run in
func TestAlertRepository_updateEnabledCompetingWriterAtReadBoundary_ownSnapshotRowLocked(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()
	lockSQL := alertRowLockNoWaitSQL(t, b)

	cases := []struct {
		name    string
		enabled bool
		// The call starts from a triggered arming
		triggered bool
		// writers compete at the boundary, then run again in order once the call has returned; each
		// changes the row the ones before it leave
		writers func(before *pb.AlertMessage) []alertRowWriter
	}{
		{
			name:      "rearm",
			enabled:   true,
			triggered: true,
			writers: func(before *pb.AlertMessage) []alertRowWriter {
				return []alertRowWriter{
					triggerAlertWriter(before.Id, before.ArmingRevision+1, "7"),
					updateEnabledWriter(before.Id, false),
				}
			},
		},
		{
			name:    "disable",
			enabled: false,
			writers: func(before *pb.AlertMessage) []alertRowWriter {
				return []alertRowWriter{updateEnabledWriter(before.Id, true)}
			},
		},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			alert := createArmedTestAlert(t, repo)
			if tc.triggered {
				mustTrigger(t, repo, alert.Id, alert.ArmingRevision, "5")
			}
			before := getTestAlert(t, repo, alert.Id)
			want := updateEnabledRow(before, tc.enabled)
			writers := tc.writers(before)
			held, boundary := newAlertReadBoundaryRepository(t, b)

			result := startUpdateEnabled(t, held, boundary, alert.Id, tc.enabled)

			select {
			case <-boundary.reached:
			case res := <-result:
				t.Fatalf("UpdateEnabled(%t) = (%v, %v) with no read of the Alerts table after a successful UPDATE of it", tc.enabled, res.snapshot, res.err)
			}
			for _, w := range writers {
				if changed, err := writeLockedAlertRow(b, lockSQL, alert.Id, w); !lockNotAvailable.matches(err) || changed != 0 {
					t.Errorf("%s between the UPDATE and the snapshot read = (%d rows, %v), want the %s", w.name, changed, err, lockNotAvailable.name)
				}
			}
			update, read := boundary.pools()
			if _, inTransaction := update.(gorm.TxCommitter); !inTransaction || read != update {
				t.Errorf("UPDATE ran on a %T and the snapshot read on a %T (same connection: %t), want both in one transaction", update, read, read == update)
			}
			boundary.open()
			res := <-result
			if res.err != nil {
				t.Fatalf("UpdateEnabled(%t): %v", tc.enabled, res.err)
			}
			if !proto.Equal(res.snapshot, want) {
				t.Errorf("UpdateEnabled(%t) = %v, want the state its UPDATE wrote %v", tc.enabled, res.snapshot, want)
			}

			// Control: once the call's transaction has ended, each writer takes the row and changes it,
			// and the reply keeps the state the call wrote
			row := want
			for _, w := range writers {
				if changed, err := writeLockedAlertRow(b, lockSQL, alert.Id, w); err != nil || changed != 1 {
					t.Fatalf("%s after UpdateEnabled returned = (%d rows, %v), want (1 row, nil)", w.name, changed, err)
				}
				wantRow := w.apply(row)
				if row = getTestAlert(t, repo, alert.Id); !proto.Equal(row, wantRow) {
					t.Errorf("row after the %s = %v, want %v", w.name, row, wantRow)
				}
			}
			if proto.Equal(row, res.snapshot) || !proto.Equal(res.snapshot, want) {
				t.Errorf("after the writers the row is %v and the reply %v, want the row changed and the reply still %v", row, res.snapshot, want)
			}
		})
	}
}

// alertUUIDSpelling rewrites a canonical UUID as other text that contains it
type alertUUIDSpelling struct {
	name  string
	spell func(id string) string
}

var (
	// The spellings AlertService accepts besides the canonical one. A dialect's UUID type does not
	// parse every one of them, so the canonical form must be bound for the statement to run: the
	// handler canonicalises an alert id or a listed account id before passing it on, and the
	// repository binds a create's account and instrument ids as it parses them
	alertServerUUIDSpellings = []alertUUIDSpelling{
		{"urn", func(id string) string { return "urn:uuid:" + id }},
		{"upperURN", func(id string) string { return "URN:UUID:" + strings.ToUpper(id) }},
		{"braces", func(id string) string { return "{" + id + "}" }},
		{"hexDigits", func(id string) string { return strings.ReplaceAll(id, "-", "") }},
		{"upperCase", strings.ToUpper},
	}
	// Text AlertService must refuse although it contains a valid id. uuid.Parse alone accepts the
	// 38-byte forms, because it ignores their outer two characters
	alertServerMalformedUUIDs = []alertUUIDSpelling{
		{"letterWrapped", func(id string) string { return "x" + id + "y" }},
		{"parenthesised", func(id string) string { return "(" + id + ")" }},
		{"unbalancedBraces", func(id string) string { return "{" + id + ")" }},
		{"badURNPrefix", func(id string) string { return "urn:uuix:" + id }},
	}
)

// The alert repository driven through the real AlertServer handler: every accepted spelling of an
// alert or account id reaches the row its canonical form names, on the configured dialect
func TestAlertRepository_serverAlternateUUIDSpelling_intendedRowSelected(t *testing.T) {
	repo := alertTestBackend(t).Alert()
	srv := server.NewAlertServer(repo)
	ctx := context.Background()

	// Each call gets a fresh armed alert, sets its state through the repository with canonical ids,
	// calls one RPC with spelled ids and checks that the RPC acted on that alert, or for CreateAlert
	// that the row it stored carries the canonical ids
	rpcs := []struct {
		name string
		call func(t *testing.T, alert *pb.AlertMessage, spell func(string) string)
	}{
		{"CreateAlert", func(t *testing.T, _ *pb.AlertMessage, spell func(string) string) {
			req := &pb.CreateAlertRequest{
				AccountId:    spell(testOwnerAccountID),
				Type:         repository.AlertTypeTargetPrice,
				InstrumentId: spell(testInstrumentID),
				Direction:    repository.AlertDirectionAbove,
				Threshold:    thresholdDomainMax,
			}

			created, err := srv.CreateAlert(ctx, req)

			if err != nil {
				t.Fatalf("CreateAlert(%v): %v", req, err)
			}
			deleteAlertAtCleanup(t, repo, created.Id)
			got := getTestAlert(t, repo, created.Id)
			if got.AccountId != testOwnerAccountID || got.InstrumentId != testInstrumentID || !proto.Equal(created, got) {
				t.Errorf("CreateAlert(%v) = %v with the row %v, want account %s and instrument %s",
					req, created, got, testOwnerAccountID, testInstrumentID)
			}
		}},
		{"GetAlert", func(t *testing.T, alert *pb.AlertMessage, spell func(string) string) {
			id := spell(alert.Id)

			got, err := srv.GetAlert(ctx, &pb.AlertIdRequest{Id: id})

			if err != nil || !proto.Equal(got, alert) {
				t.Errorf("GetAlert(%q) = (%v, %v), want (%v, nil)", id, got, err, alert)
			}
		}},
		{"ListAlerts", func(t *testing.T, alert *pb.AlertMessage, spell func(string) string) {
			req := &pb.ListAlertsRequest{AccountId: spell(testOwnerAccountID)}

			resp, err := srv.ListAlerts(ctx, req)

			if err != nil {
				t.Fatalf("ListAlerts(%v): %v", req, err)
			}
			// Other rows of the owner account may share the table, so only this alert's presence and
			// the absence of every other account's rows are checked
			own := []string{}
			foreign := 0
			for _, listed := range resp.Alerts {
				if listed.Id == alert.Id {
					own = append(own, listed.Id)
				}
				if listed.AccountId != testOwnerAccountID {
					foreign++
				}
			}
			if want := []string{alert.Id}; !slices.Equal(own, want) || foreign != 0 {
				t.Errorf("ListAlerts(%v) listed own ids %v and %d other accounts' alerts, want %v and none",
					req, own, foreign, want)
			}
		}},
		{"UpdateAlertEnabledFalse", func(t *testing.T, alert *pb.AlertMessage, spell func(string) string) {
			req := &pb.UpdateAlertEnabledRequest{Id: spell(alert.Id), Enabled: wrapperspb.Bool(false)}
			want := cloneAlert(alert)
			want.Enabled = false

			snapshot, err := srv.UpdateAlertEnabled(ctx, req)

			if err != nil || !proto.Equal(snapshot, want) {
				t.Errorf("UpdateAlertEnabled(%v) = (%v, %v), want (%v, nil)", req, snapshot, err, want)
			}
		}},
		{"UpdateAlertEnabledTrue", func(t *testing.T, alert *pb.AlertMessage, spell func(string) string) {
			// Triggered, then disabled: re-arming clears the trigger and moves to the next revision
			mustTrigger(t, repo, alert.Id, alert.ArmingRevision, "5")
			mustUpdateEnabled(t, repo, alert.Id, false)
			req := &pb.UpdateAlertEnabledRequest{Id: spell(alert.Id), Enabled: wrapperspb.Bool(true)}
			want := cloneAlert(alert)
			want.ArmingRevision = alert.ArmingRevision + 1

			snapshot, err := srv.UpdateAlertEnabled(ctx, req)

			if err != nil || !proto.Equal(snapshot, want) {
				t.Errorf("UpdateAlertEnabled(%v) = (%v, %v), want (%v, nil)", req, snapshot, err, want)
			}
		}},
		{"TriggerAlert", func(t *testing.T, alert *pb.AlertMessage, spell func(string) string) {
			req := &pb.TriggerAlertRequest{Id: spell(alert.Id), ArmingRevision: alert.ArmingRevision, TriggerValue: "5"}

			resp, err := srv.TriggerAlert(ctx, req)

			got := getTestAlert(t, repo, alert.Id)
			if err != nil || !resp.GetTriggered() || got.TriggeredAt == nil || got.TriggerValue != "5" {
				t.Errorf("TriggerAlert(%v) = (%v, %v) with the row %v, want triggered with 5", req, resp, err, got)
			}
		}},
		{"AcknowledgeAlert", func(t *testing.T, alert *pb.AlertMessage, spell func(string) string) {
			mustTrigger(t, repo, alert.Id, alert.ArmingRevision, "5")
			id := spell(alert.Id)

			resp, err := srv.AcknowledgeAlert(ctx, &pb.AlertIdRequest{Id: id})

			got := getTestAlert(t, repo, alert.Id)
			if err != nil || resp.GetAffected() != 1 || !got.Acknowledged {
				t.Errorf("AcknowledgeAlert(%q) = (%v, %v) with the row %v, want affected 1 and the row acknowledged",
					id, resp, err, got)
			}
		}},
		{"DeleteAlert", func(t *testing.T, alert *pb.AlertMessage, spell func(string) string) {
			id := spell(alert.Id)

			resp, err := srv.DeleteAlert(ctx, &pb.AlertIdRequest{Id: id})

			_, getErr := repo.GetByID(ctx, alert.Id)
			if err != nil || resp.GetAffected() != 1 || !errors.Is(getErr, repository.ErrNotFound) {
				t.Errorf("DeleteAlert(%q) = (%v, %v) with GetByID error %v, want affected 1 and ErrNotFound",
					id, resp, err, getErr)
			}
		}},
	}
	for _, spelling := range alertServerUUIDSpellings {
		for _, rpc := range rpcs {
			t.Run(spelling.name+"/"+rpc.name, func(t *testing.T) {
				rpc.call(t, createArmedTestAlert(t, repo), spelling.spell)
			})
		}
	}
}

// The alert repository driven through the real AlertServer handler: malformed id text is refused
// before any statement runs, so it neither fails in the driver nor reaches the row its inner 36
// characters name
func TestAlertRepository_serverMalformedUUID_invalidArgumentRowUnchanged(t *testing.T) {
	b := alertTestBackend(t)
	repo := b.Alert()
	srv := server.NewAlertServer(repo)
	ctx := context.Background()

	// triggered sets up the state in which the call, had it reached the row, would change it
	rpcs := []struct {
		name      string
		triggered bool
		call      func(alert *pb.AlertMessage, spell func(string) string) error
	}{
		{"GetAlert", false, func(alert *pb.AlertMessage, spell func(string) string) error {
			_, err := srv.GetAlert(ctx, &pb.AlertIdRequest{Id: spell(alert.Id)})
			return err
		}},
		{"ListAlerts", false, func(_ *pb.AlertMessage, spell func(string) string) error {
			_, err := srv.ListAlerts(ctx, &pb.ListAlertsRequest{AccountId: spell(testOwnerAccountID)})
			return err
		}},
		{"UpdateAlertEnabledFalse", false, func(alert *pb.AlertMessage, spell func(string) string) error {
			_, err := srv.UpdateAlertEnabled(ctx, &pb.UpdateAlertEnabledRequest{Id: spell(alert.Id), Enabled: wrapperspb.Bool(false)})
			return err
		}},
		{"UpdateAlertEnabledTrue", true, func(alert *pb.AlertMessage, spell func(string) string) error {
			_, err := srv.UpdateAlertEnabled(ctx, &pb.UpdateAlertEnabledRequest{Id: spell(alert.Id), Enabled: wrapperspb.Bool(true)})
			return err
		}},
		{"TriggerAlert", false, func(alert *pb.AlertMessage, spell func(string) string) error {
			_, err := srv.TriggerAlert(ctx, &pb.TriggerAlertRequest{Id: spell(alert.Id), ArmingRevision: alert.ArmingRevision, TriggerValue: "5"})
			return err
		}},
		{"AcknowledgeAlert", true, func(alert *pb.AlertMessage, spell func(string) string) error {
			_, err := srv.AcknowledgeAlert(ctx, &pb.AlertIdRequest{Id: spell(alert.Id)})
			return err
		}},
		{"DeleteAlert", false, func(alert *pb.AlertMessage, spell func(string) string) error {
			_, err := srv.DeleteAlert(ctx, &pb.AlertIdRequest{Id: spell(alert.Id)})
			return err
		}},
	}
	for _, malformed := range alertServerMalformedUUIDs {
		for _, rpc := range rpcs {
			t.Run(malformed.name+"/"+rpc.name, func(t *testing.T) {
				alert := createArmedTestAlert(t, repo)
				if rpc.triggered {
					mustTrigger(t, repo, alert.Id, alert.ArmingRevision, "5")
				}
				before := getTestAlert(t, repo, alert.Id)

				err := rpc.call(alert, malformed.spell)

				after, getErr := repo.GetByID(ctx, alert.Id)
				if status.Code(err) != codes.InvalidArgument || getErr != nil || !proto.Equal(after, before) {
					t.Errorf("%s with a %s id = %v with the row (%v, %v), want InvalidArgument and the row unchanged from %v",
						rpc.name, malformed.name, err, after, getErr, before)
				}
			})
		}
	}

	// CreateAlert only validates both ids and passes the request on as sent; the repository parses and
	// binds them. uuid.Parse reads a 38-byte form by its inner 36 characters, so a malformed id the
	// handler let through would store a row on the request's account: the one a malformed account id's
	// inner characters name, or the one sent beside a malformed instrument id. Each case therefore
	// sends the id of a disposable account of its own, with the seeded instrument. No other test or run
	// writes to that account, so listing it shows any row the call stored, and the account's cleanup
	// deletes every alert on it whatever the call returned
	createFields := []struct {
		name string
		set  func(req *pb.CreateAlertRequest, spell func(string) string)
	}{
		{"account_id", func(req *pb.CreateAlertRequest, spell func(string) string) {
			req.AccountId = spell(req.AccountId)
		}},
		{"instrument_id", func(req *pb.CreateAlertRequest, spell func(string) string) {
			req.InstrumentId = spell(req.InstrumentId)
		}},
	}
	for _, malformed := range alertServerMalformedUUIDs {
		for _, field := range createFields {
			t.Run(malformed.name+"/CreateAlert/"+field.name, func(t *testing.T) {
				account := createDisposableAccount(t, b)
				// The threshold domain maximum keeps a stray trigger as unlikely as on every other row
				req := &pb.CreateAlertRequest{
					AccountId:    account.Id,
					Type:         repository.AlertTypeTargetPrice,
					InstrumentId: testInstrumentID,
					Direction:    repository.AlertDirectionAbove,
					Threshold:    thresholdDomainMax,
				}
				field.set(req, malformed.spell)

				created, err := srv.CreateAlert(ctx, req)

				if created != nil {
					deleteAlertAtCleanup(t, repo, created.Id)
				}
				stored, listErr := repo.List(ctx, &pb.ListAlertsRequest{AccountId: account.Id})
				if status.Code(err) != codes.InvalidArgument || listErr != nil || len(stored) != 0 {
					t.Errorf("CreateAlert(%v) = (%v, %v) with the rows (%v, %v) on its account, want InvalidArgument and no row",
						req, created, err, stored, listErr)
				}
			})
		}
	}
}

func TestDecimalTextScan_driverSource_normalized(t *testing.T) {
	cases := []struct {
		name string
		src  any
		want decimalText
	}{
		{"pgxFixedScale", "1.50000000", decimalText{Text: "1.5", Valid: true}},
		{"mssqlFixedScaleInteger", []byte("10.00000000"), decimalText{Text: "10", Valid: true}},
		{"integer", "10", decimalText{Text: "10", Valid: true}},
		{"integerTrailingZeros", "100", decimalText{Text: "100", Valid: true}},
		{"negativeZero", "-0.00000000", decimalText{Text: "0", Valid: true}},
		{"smallestStep", "0.00000001", decimalText{Text: "0.00000001", Valid: true}},
		{"mssqlMostNegativeThreshold", []byte("-9999999999.99999999"), decimalText{Text: "-9999999999.99999999", Valid: true}},
		{"largestTriggerValue", "99999999999999999999.99999999", decimalText{Text: "99999999999999999999.99999999", Valid: true}},
		{"leadingPoint", ".5", decimalText{Text: "0.5", Valid: true}},
		{"negativeLeadingPoint", "-.5", decimalText{Text: "-0.5", Valid: true}},
		{"null", nil, decimalText{}},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got := decimalText{Text: "stale", Valid: true}

			if err := got.Scan(tc.src); err != nil {
				t.Fatalf("Scan(%#v): %v", tc.src, err)
			}
			if got != tc.want {
				t.Errorf("Scan(%#v) = %+v, want %+v", tc.src, got, tc.want)
			}
		})
	}
}

func TestDecimalTextScan_unsupportedSource_error(t *testing.T) {
	for _, src := range []any{int64(5), float64(1.5)} {
		t.Run(fmt.Sprintf("%T", src), func(t *testing.T) {
			var got decimalText

			if err := got.Scan(src); err == nil {
				t.Errorf("Scan(%#v) = %+v, want an error rather than a float or integer conversion", src, got)
			}
		})
	}
}

func TestDecimalTextValue_validity_textOrNil(t *testing.T) {
	cases := []struct {
		name  string
		value decimalText
		want  any
	}{
		{"valid", decimalText{Text: "1.5", Valid: true}, "1.5"},
		{"null", decimalText{}, nil},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got, err := tc.value.Value()

			if err != nil || got != tc.want {
				t.Errorf("Value() = (%#v, %v), want (%#v, nil)", got, err, tc.want)
			}
		})
	}
}

func TestAlertToProto_decimalText_canonicalWireForm(t *testing.T) {
	cases := []struct {
		name string
		text string
		want string
	}{
		// The one accepted spelling that is not canonical: both RPC patterns admit it, a read gives "0"
		{"acceptedNegativeZero", "-0", "0"},
		{"zero", "0", "0"},
		{"fraction", "1.5", "1.5"},
		{"negativeFraction", "-0.5", "-0.5"},
		{"smallestStep", "0.00000001", "0.00000001"},
		{"negativeTenIntegerDigits", "-9999999999.99999999", "-9999999999.99999999"},
		{"twentyIntegerDigits", "99999999999999999999.99999999", "99999999999999999999.99999999"},
	}
	for _, tc := range cases {
		t.Run("threshold/"+tc.name, func(t *testing.T) {
			// The model Create builds from the request and replies from
			created := alertCreateFromProto(&pb.CreateAlertRequest{
				AccountId:    testOwnerAccountID,
				Type:         repository.AlertTypeProfitLoss,
				InstrumentId: testInstrumentID,
				Direction:    repository.AlertDirectionBelow,
				Threshold:    tc.text,
			}, alertNow())

			if got := created.toProto().Threshold; got != tc.want {
				t.Errorf("toProto().Threshold for request threshold %q = %q, want %q", tc.text, got, tc.want)
			}
		})
		t.Run("triggerValue/"+tc.name, func(t *testing.T) {
			triggered := &Alert{TriggerValue: decimalText{Text: tc.text, Valid: true}}

			if got := triggered.toProto().TriggerValue; got != tc.want {
				t.Errorf("toProto().TriggerValue for %q = %q, want %q", tc.text, got, tc.want)
			}
		})
	}
}

func TestAlertAfterFind_driverLocation_utcSameInstant(t *testing.T) {
	// The locations the drivers scan into: a fixed offset (go-mssqldb) and the process zone (pgx)
	createdAt := time.Date(2025, time.March, 30, 6, 32, 3, 123456000, time.FixedZone("UTC+05:30", 5*60*60+30*60))
	triggeredAt := time.Date(2025, time.March, 29, 21, 32, 3, 456789000, time.Local)
	cases := []struct {
		name        string
		triggeredAt *time.Time
	}{
		{"triggered", &triggeredAt},
		{"notTriggered", nil},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			alert := &Alert{CreatedAt: createdAt, TriggeredAt: tc.triggeredAt}

			if err := alert.AfterFind(nil); err != nil {
				t.Fatalf("AfterFind: %v", err)
			}
			triggeredMatches := alert.TriggeredAt == nil
			if tc.triggeredAt != nil {
				triggeredMatches = alert.TriggeredAt != nil && utcInstant(*alert.TriggeredAt, *tc.triggeredAt)
			}
			if !utcInstant(alert.CreatedAt, createdAt) || !triggeredMatches {
				t.Errorf("after AfterFind CreatedAt %v and TriggeredAt %v, want %v and %v, each in UTC",
					alert.CreatedAt, alert.TriggeredAt, createdAt, tc.triggeredAt)
			}
		})
	}
}

// safeAlertSecret stands for the connection and schema details a driver error can carry
const safeAlertSecret = "user=postgres database=TradeManagement"

// safeAlertSQLStateError has the shape of a pgx PgError
type safeAlertSQLStateError struct{ code string }

func (e safeAlertSQLStateError) Error() string {
	return `ERROR: violates foreign key constraint "FK_Alerts_Accounts" (` + safeAlertSecret + `) (SQLSTATE ` + e.code + `)`
}

func (e safeAlertSQLStateError) SQLState() string { return e.code }

// SQL Server's messages for error 547, which it reports for both kinds of constraint conflict
const (
	safeAlertForeignKeyMessage = `The INSERT statement conflicted with the FOREIGN KEY constraint "FK_Alerts_Accounts". The conflict occurred in database "TradeManagement", table "dbo.Accounts", column 'Id'.`
	safeAlertCheckMessage      = `The INSERT statement conflicted with the CHECK constraint "CK__Alerts__Type__3A81B327". The conflict occurred in database "TradeManagement", table "dbo.Alerts", column 'Type'.`
	// Another table's foreign key, which no alert statement can conflict with
	safeAlertOtherForeignKeyMessage = `The INSERT statement conflicted with the FOREIGN KEY constraint "FK_Trades_Accounts". The conflict occurred in database "TradeManagement", table "dbo.Accounts", column 'Id'.`
	// The same conflicts as SQL Server words them in a German or Dutch session. German quotes the
	// constraint name and Dutch leaves it bare
	safeAlertGermanAccountForeignKeyMessage    = `Die INSERT-Anweisung steht in Konflikt mit der FOREIGN KEY-Einschränkung "FK_Alerts_Accounts". Der Konflikt trat in der TradeManagement-Datenbank, Tabelle "dbo.Accounts", column 'Id' auf.`
	safeAlertGermanInstrumentForeignKeyMessage = `Die INSERT-Anweisung steht in Konflikt mit der FOREIGN KEY-Einschränkung "FK_Alerts_Instruments". Der Konflikt trat in der TradeManagement-Datenbank, Tabelle "dbo.Instruments", column 'Id' auf.`
	safeAlertDutchInstrumentForeignKeyMessage  = `De instructie INSERT is strijdig met de FOREIGN KEY-beperking FK_Alerts_Instruments. Het conflict is opgetreden in database TradeManagement, tabel dbo.Instruments, column 'Id'.`
	safeAlertGermanCheckMessage                = `Die INSERT-Anweisung steht in Konflikt mit der CHECK-Einschränkung "CK__Alerts__Type__03F0984C". Der Konflikt trat in der TradeManagement-Datenbank, Tabelle "dbo.Alerts", column 'Type' auf.`
	safeAlertGermanOtherForeignKeyMessage      = `Die INSERT-Anweisung steht in Konflikt mit der FOREIGN KEY-Einschränkung "FK_Trades_Accounts". Der Konflikt trat in der TradeManagement-Datenbank, Tabelle "dbo.Accounts", column 'Id' auf.`
)

// safeAlertSQLServerError has the shape of a go-mssqldb Error
type safeAlertSQLServerError struct {
	number  int32
	message string
}

func (e safeAlertSQLServerError) Error() string {
	return fmt.Sprintf(`mssql: %s (%s) (%d)`, e.message, safeAlertSecret, e.number)
}

func (e safeAlertSQLServerError) SQLErrorNumber() int32 { return e.number }

func (e safeAlertSQLServerError) SQLErrorMessage() string { return e.message }

// safeAlertSQLServerNumberError reports a SQL Server error number without the message
type safeAlertSQLServerNumberError struct{ number int32 }

func (e safeAlertSQLServerNumberError) Error() string {
	return fmt.Sprintf(`mssql: (%s) (%d)`, safeAlertSecret, e.number)
}

func (e safeAlertSQLServerNumberError) SQLErrorNumber() int32 { return e.number }

// safeAlertDialError is a refused connection as pgx reports it, naming the user and database
func safeAlertDialError() error {
	refused := &net.OpError{Op: "dial", Net: "tcp", Err: errors.New("connect: connection refused")}
	return fmt.Errorf("failed to connect to `%s`: %w", safeAlertSecret, refused)
}

// sameSafeAlertError compares classifications by class and the sentinel they stand for, and sentinels
// by identity, so a sentinel still wrapped in the original error does not match
func sameSafeAlertError(got, want error) bool {
	w, ok := want.(*alertStorageError)
	if !ok {
		return got == want
	}
	g, ok := got.(*alertStorageError)
	return ok && g.class == w.class && g.sentinel == w.sentinel
}

func TestSafeAlertError_errorKind_classifiedWithoutDetails(t *testing.T) {
	classified := &alertStorageError{class: "SQLSTATE 08006"}
	cases := []struct {
		name string
		err  error
		want error
	}{
		{"nil", nil, nil},
		{"repositoryNotFound", fmt.Errorf("lookup: %w", repository.ErrNotFound), repository.ErrNotFound},
		{"accountBudgetReached", fmt.Errorf("%s: %w", safeAlertSecret, repository.ErrAccountAlertBudgetReached), repository.ErrAccountAlertBudgetReached},
		{"storeBudgetReached", fmt.Errorf("%s: %w", safeAlertSecret, repository.ErrAlertStoreBudgetReached), repository.ErrAlertStoreBudgetReached},
		{"recordNotFound", fmt.Errorf("first: %w", gorm.ErrRecordNotFound), gorm.ErrRecordNotFound},
		{"canceled", fmt.Errorf("%s: %w", safeAlertSecret, context.Canceled), context.Canceled},
		{"deadlineExceeded", fmt.Errorf("%s: %w", safeAlertSecret, context.DeadlineExceeded), context.DeadlineExceeded},
		{"postgresError", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "23503"}), &alertStorageError{class: "SQLSTATE 23503", sentinel: repository.ErrAlertReferenceNotFound}},
		{"postgresErrorLetters", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "P0001"}), &alertStorageError{class: "SQLSTATE P0001"}},
		// A code outside the SQLSTATE form is not echoed, whatever the server sent
		{"postgresErrorControlCharacter", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "23\n03"}), &alertStorageError{class: "unclassified"}},
		{"postgresErrorInjectedLine", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "x\r\nFAKE LOG LINE"}), &alertStorageError{class: "unclassified"}},
		{"postgresErrorLowercase", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "2350a"}), &alertStorageError{class: "unclassified"}},
		{"postgresErrorFourCharacters", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "2350"}), &alertStorageError{class: "unclassified"}},
		{"postgresErrorSixCharacters", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "235030"}), &alertStorageError{class: "unclassified"}},
		{"postgresErrorEmpty", fmt.Errorf("create: %w", safeAlertSQLStateError{code: ""}), &alertStorageError{class: "unclassified"}},
		{"sqlServerError", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertForeignKeyMessage}), &alertStorageError{class: "SQL Server error 547", sentinel: repository.ErrAlertReferenceNotFound}},
		{"dialFailure", safeAlertDialError(), &alertStorageError{class: "connection failure"}},
		{"badConnection", fmt.Errorf("%s: %w", safeAlertSecret, driver.ErrBadConn), &alertStorageError{class: "connection failure"}},
		{"connectionDone", fmt.Errorf("%s: %w", safeAlertSecret, dbsql.ErrConnDone), &alertStorageError{class: "connection failure"}},
		{"alreadyClassified", fmt.Errorf("acknowledge: %w", classified), classified},
		{"other", errors.New("unexpected reply for " + safeAlertSecret), &alertStorageError{class: "unclassified"}},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got := safeAlertError(tc.err)

			if !sameSafeAlertError(got, tc.want) || (got != nil && strings.Contains(got.Error(), safeAlertSecret)) {
				t.Errorf("safeAlertError(%v) = %#v, want %#v without %q", tc.err, got, tc.want, safeAlertSecret)
			}
		})
	}
}

// sp_getapplock grants the lock only with a result row holding 0 or 1; every negative result and a
// reply without the row is a storage failure naming the outcome
func TestSQLServerAppLockError_reply_grantedOnlyForNonNegativeResult(t *testing.T) {
	cases := []struct {
		name     string
		rows     int64
		result   int
		wantText string
	}{
		{"grantedAtOnce", 1, 0, ""},
		{"grantedAfterWait", 1, 1, ""},
		{"timeout", 1, -1, "alert storage failure: sp_getapplock result -1"},
		{"cancelled", 1, -2, "alert storage failure: sp_getapplock result -2"},
		{"deadlockVictim", 1, -3, "alert storage failure: sp_getapplock result -3"},
		{"callError", 1, -999, "alert storage failure: sp_getapplock result -999"},
		{"noResultRow", 0, 0, "alert storage failure: sp_getapplock gave no result"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			err := sqlServerAppLockError(tc.rows, tc.result)

			var safe *alertStorageError
			if (tc.wantText == "" && err != nil) || (tc.wantText != "" && (!errors.As(err, &safe) || err.Error() != tc.wantText)) {
				t.Errorf("sqlServerAppLockError(%d, %d) = %v, want %q", tc.rows, tc.result, err, tc.wantText)
			}
		})
	}
}

// namedDialector stands for a dialect other than the two backends'; lockAlertCreates calls only Name
type namedDialector struct {
	gorm.Dialector
	name string
}

func (d namedDialector) Name() string { return d.name }

// A dialect without a create lock refuses the create as a storage failure before any statement, so
// no create runs unlocked
func TestLockAlertCreates_otherDialect_refusedWithoutStatement(t *testing.T) {
	db := &gorm.DB{Config: &gorm.Config{Dialector: namedDialector{name: "sqlite"}}}

	err := lockAlertCreates(db)

	var safe *alertStorageError
	if !errors.As(err, &safe) || err.Error() != "alert storage failure: create lock unsupported on dialect sqlite" {
		t.Errorf("lockAlertCreates on sqlite = %v, want the storage failure %q", err, "alert storage failure: create lock unsupported on dialect sqlite")
	}
}

// Callers can still branch on the driver's code, as the dialect matchers above do, while the text
// that reaches a log line or a status stays the classification
func TestSafeAlertError_driverError_codeReachableTextWithheld(t *testing.T) {
	cases := []struct {
		name    string
		err     error
		matches func(error) bool
	}{
		{"postgresError", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "23503"}), func(err error) bool {
			var pgErr pgDriverError
			return errors.As(err, &pgErr) && pgErr.SQLState() == "23503"
		}},
		{"sqlServerError", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertForeignKeyMessage}), func(err error) bool {
			var mssqlErr mssqlDriverError
			return errors.As(err, &mssqlErr) && mssqlErr.SQLErrorNumber() == 547
		}},
		{"dialFailure", safeAlertDialError(), func(err error) bool {
			var opErr *net.OpError
			return errors.As(err, &opErr)
		}},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got := safeAlertError(tc.err)

			if !tc.matches(got) || strings.Contains(got.Error(), safeAlertSecret) || strings.Contains(fmt.Sprintf("%+v", got), safeAlertSecret) {
				t.Errorf("safeAlertError(%v) = %q, want the driver error reachable and the text without %q", tc.err, got, safeAlertSecret)
			}
		})
	}
}

// Only a foreign-key violation, an account or instrument that names no row, matches
// ErrAlertReferenceNotFound and prints as it. SQL Server reports CHECK conflicts under the same number
// and words both in the session language, so a 547 matches only when it names an Alerts foreign key,
// in any language. A CHECK violation, another table's foreign key or an error without a message stays
// a storage failure
func TestSafeAlertError_constraintViolation_referenceSentinelOnlyForForeignKey(t *testing.T) {
	cases := []struct {
		name          string
		err           error
		wantReference bool
		wantText      string
	}{
		{"postgresForeignKey", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "23503"}), true, "account or instrument not found: SQLSTATE 23503"},
		{"postgresCheck", fmt.Errorf("create: %w", safeAlertSQLStateError{code: "23514"}), false, "alert storage failure: SQLSTATE 23514"},
		{"sqlServerForeignKey", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertForeignKeyMessage}), true, "account or instrument not found: SQL Server error 547"},
		{"sqlServerCheck", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertCheckMessage}), false, "alert storage failure: SQL Server error 547"},
		{"sqlServerOtherTableForeignKey", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertOtherForeignKeyMessage}), false, "alert storage failure: SQL Server error 547"},
		{"sqlServerGermanAccountForeignKey", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertGermanAccountForeignKeyMessage}), true, "account or instrument not found: SQL Server error 547"},
		{"sqlServerGermanInstrumentForeignKey", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertGermanInstrumentForeignKeyMessage}), true, "account or instrument not found: SQL Server error 547"},
		{"sqlServerDutchUnquotedForeignKey", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertDutchInstrumentForeignKeyMessage}), true, "account or instrument not found: SQL Server error 547"},
		{"sqlServerGermanCheck", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertGermanCheckMessage}), false, "alert storage failure: SQL Server error 547"},
		{"sqlServerGermanOtherTableForeignKey", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 547, message: safeAlertGermanOtherForeignKeyMessage}), false, "alert storage failure: SQL Server error 547"},
		{"sqlServerOtherNumber", fmt.Errorf("create: %w", safeAlertSQLServerError{number: 2627, message: safeAlertForeignKeyMessage}), false, "alert storage failure: SQL Server error 2627"},
		{"sqlServerWithoutMessage", fmt.Errorf("create: %w", safeAlertSQLServerNumberError{number: 547}), false, "alert storage failure: SQL Server error 547"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got := safeAlertError(tc.err)

			if errors.Is(got, repository.ErrAlertReferenceNotFound) != tc.wantReference || errors.Is(got, repository.ErrNotFound) || got.Error() != tc.wantText {
				t.Errorf("safeAlertError(%v) = %q (reference %t), want %q (reference %t)",
					tc.err, got, errors.Is(got, repository.ErrAlertReferenceNotFound), tc.wantText, tc.wantReference)
			}
		})
	}
}

// safeAlertRecordingLogger records the level it is set to and every error Trace receives
type safeAlertRecordingLogger struct {
	logger.Interface
	level  logger.LogLevel
	traced *[]error
}

func (l safeAlertRecordingLogger) LogMode(level logger.LogLevel) logger.Interface {
	l.level = level
	return l
}

func (l safeAlertRecordingLogger) Trace(_ context.Context, _ time.Time, _ func() (string, int64), err error) {
	*l.traced = append(*l.traced, err)
}

func TestAlertLogger_trace_safeErrorPassedOn(t *testing.T) {
	cases := []struct {
		name string
		err  error
		want error
	}{
		{"success", nil, nil},
		// Kept, so a logger set to IgnoreRecordNotFoundError still recognises it
		{"recordNotFound", gorm.ErrRecordNotFound, gorm.ErrRecordNotFound},
		{"driverError", safeAlertDialError(), &alertStorageError{class: "connection failure"}},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			var traced []error
			l := alertLogger{Interface: safeAlertRecordingLogger{Interface: logger.Discard, traced: &traced}}

			l.Trace(context.Background(), time.Now(), func() (string, int64) { return "SELECT 1", 0 }, tc.err)

			if len(traced) != 1 || !sameSafeAlertError(traced[0], tc.want) {
				t.Errorf("wrapped logger traced %v, want [%v]", traced, tc.want)
			}
		})
	}
}

// An unknown account or instrument is the caller's mistake: GORM's own logger prints the statement as
// a warning with the classification and nothing at its error-only level, and never the driver text
func TestAlertLogger_trace_referenceNotFoundLoggedBelowError(t *testing.T) {
	const statement = `INSERT INTO "Alerts" ("AccountId") VALUES ('0f0f0f0f-1111-4222-8333-444444444444')`
	referenceErr := fmt.Errorf("create: %w", safeAlertSQLStateError{code: "23503"})
	cases := []struct {
		name  string
		level logger.LogLevel
		rows  int64
		// The fragments the output holds in order; none means no output
		want []string
	}{
		{"warnLevel", logger.Warn, 0, []string{"[warn] account or instrument not found: SQLSTATE 23503\n[", "ms] [rows:0] " + statement + "\n"}},
		{"warnLevelUnknownRows", logger.Warn, -1, []string{"[warn] account or instrument not found: SQLSTATE 23503\n[", "ms] [rows:-] " + statement + "\n"}},
		{"errorLevel", logger.Error, 0, nil},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			var out bytes.Buffer
			l := alertLogger{Interface: logger.New(stdlog.New(&out, "", 0), logger.Config{LogLevel: tc.level})}

			l.Trace(context.Background(), time.Now(), func() (string, int64) { return statement, tc.rows }, referenceErr)

			got := out.String()
			if (tc.want == nil && got != "") || !containsInOrder(got, tc.want) || strings.Contains(got, safeAlertSecret) {
				t.Errorf("GORM logger at level %d printed %q, want %q in order without %q", tc.level, got, tc.want, safeAlertSecret)
			}
		})
	}
}

// containsInOrder reports whether s holds every fragment, each after the one before it
func containsInOrder(s string, fragments []string) bool {
	for _, fragment := range fragments {
		_, after, found := strings.Cut(s, fragment)
		if !found {
			return false
		}
		s = after
	}
	return true
}

func TestAlertLogger_logMode_wrapperKept(t *testing.T) {
	l := alertLogger{Interface: safeAlertRecordingLogger{Interface: logger.Discard, traced: new([]error)}}

	got := l.LogMode(logger.Info)

	wrapper, ok := got.(alertLogger)
	if !ok {
		t.Fatalf("LogMode returned %T, want alertLogger", got)
	}
	if inner, ok := wrapper.Interface.(safeAlertRecordingLogger); !ok || inner.level != logger.Info {
		t.Errorf("LogMode wraps %#v, want the recording logger at level Info", wrapper.Interface)
	}
}

func TestAlertLogger_paramsFilter_wrappedSettingKept(t *testing.T) {
	params := []any{testOwnerAccountID, true}
	cases := []struct {
		name    string
		wrapped logger.Interface
		want    []any
	}{
		{"parameterizedQueries", logger.New(stdlog.New(io.Discard, "", 0), logger.Config{ParameterizedQueries: true}), nil},
		{"inlineParameters", logger.New(stdlog.New(io.Discard, "", 0), logger.Config{}), params},
		// The embedded interface alone hides the wrapped logger's ParamsFilter
		{"noFilter", struct{ logger.Interface }{logger.Discard}, params},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			sql, got := alertLogger{Interface: tc.wrapped}.ParamsFilter(context.Background(), "SELECT ?, ?", params...)

			if sql != "SELECT ?, ?" || !slices.Equal(got, tc.want) {
				t.Errorf("ParamsFilter = (%q, %v), want (%q, %v)", sql, got, "SELECT ?, ?", tc.want)
			}
		})
	}
}

// The pgx driver names the user, database and socket path when a connection fails. Through the real
// driver and GORM's own logger, no alert method's error and no log line may carry them
func TestNewAlertRepository_unreachableDatabase_noConnectionDetails(t *testing.T) {
	// pgx merges ambient PG* defaults into the connection string below, and an inherited PGSERVICE
	// makes it read a service file, so they are blanked before it is built
	clearPostgresEnv(t)
	// A host that is an absolute path makes pgx dial the Unix socket <host>/.s.PGSQL.5432. Nothing
	// creates one in a fresh test directory, so every dial fails at once, and no other process can
	// take the address between setup and dial as it can a freed TCP port
	socketDir := t.TempDir()
	if runtime.GOOS == "windows" {
		// pgx takes only an upper-case drive for a path; Windows ignores the drive letter's case
		socketDir = strings.ToUpper(socketDir[:1]) + socketDir[1:]
	}
	// A quoted keyword value unescapes backslashes, so the path's backslashes and quotes are escaped
	host := strings.NewReplacer(`\`, `\\`, `'`, `\'`).Replace(socketDir)
	var logs bytes.Buffer
	db, err := gorm.Open(postgres.Open("host='"+host+"' user=alertuser password=secretpw dbname=alertdb sslmode=disable connect_timeout=5"), &gorm.Config{
		NamingStrategy:       dbNamer{},
		DisableAutomaticPing: true,
		Logger:               logger.New(stdlog.New(&logs, "", 0), logger.Config{LogLevel: logger.Warn}),
	})
	if err != nil {
		t.Fatalf("gorm.Open: %v", err)
	}
	sqlDB, err := db.DB()
	if err != nil {
		t.Fatalf("DB: %v", err)
	}
	t.Cleanup(func() {
		if err := sqlDB.Close(); err != nil {
			t.Errorf("Close: %v", err)
		}
	})
	repo := NewAlertRepository(db)
	ctx := context.Background()
	id := uuid.NewString()
	secrets := []string{"alertuser", "alertdb", "secretpw", socketDir}
	carriesSecret := func(text string) bool {
		return slices.ContainsFunc(secrets, func(secret string) bool { return strings.Contains(text, secret) })
	}
	calls := []struct {
		name string
		call func() error
	}{
		{"Create", func() error {
			_, err := repo.Create(ctx, &pb.CreateAlertRequest{
				AccountId:    testOwnerAccountID,
				Type:         repository.AlertTypeTargetPrice,
				InstrumentId: testInstrumentID,
				Direction:    repository.AlertDirectionAbove,
				Threshold:    "1.5",
			})
			return err
		}},
		{"List", func() error {
			_, err := repo.List(ctx, &pb.ListAlertsRequest{AccountId: testOwnerAccountID, TriggeredOnly: true})
			return err
		}},
		{"GetByID", func() error { _, err := repo.GetByID(ctx, id); return err }},
		{"UpdateEnabled", func() error { _, err := repo.UpdateEnabled(ctx, id, true); return err }},
		{"Delete", func() error { _, err := repo.Delete(ctx, id); return err }},
		{"Trigger", func() error { _, err := repo.Trigger(ctx, id, 1, "1.5"); return err }},
		{"Acknowledge", func() error { _, err := repo.Acknowledge(ctx, id); return err }},
	}
	for _, tc := range calls {
		t.Run(tc.name, func(t *testing.T) {
			err := tc.call()

			// connect_timeout ends a slow attempt with the bare deadline error instead
			connectionFailure := &alertStorageError{class: "connection failure"}
			if !sameSafeAlertError(err, connectionFailure) && !sameSafeAlertError(err, context.DeadlineExceeded) || carriesSecret(err.Error()) {
				t.Errorf("%s error = %#v, want %v", tc.name, err, connectionFailure)
			}
		})
	}
	t.Run("log", func(t *testing.T) {
		got := logs.String()

		if !strings.Contains(got, "alert storage failure: connection failure") || carriesSecret(got) {
			t.Errorf("GORM log = %q, want the connection failure class and none of %q", got, secrets)
		}
	})
}

// The broker keeps its own copies of the alert budget, AlertService.MaxAlertsPerAccount 100 and
// MaxStoredAlerts 10_000, and its 400 answer says "maximum of 100 alerts". The budget tests above
// set their own limits, so the db-adapter's shipped values, and their wiring into the repository
// that NewAlertRepository and the server's backend build, are pinned here as literals. No statement
// runs, so no database is needed
func TestNewAlertRepository_defaultBudget_shippedLimits(t *testing.T) {
	// pgx merges ambient PG* defaults into the connection string below, and an inherited PGSERVICE
	// makes it read a service file, so they are blanked before it is built
	clearPostgresEnv(t)
	// DisableAutomaticPing keeps gorm.Open from connecting and no statement runs, so pgx only
	// parses the connection string. Its host is a socket directory no test creates
	db, err := gorm.Open(postgres.Open("host=/nonexistent dbname=alertdb sslmode=disable"), &gorm.Config{
		NamingStrategy:       dbNamer{},
		DisableAutomaticPing: true,
	})
	if err != nil {
		t.Fatalf("gorm.Open: %v", err)
	}
	sqlDB, err := db.DB()
	if err != nil {
		t.Fatalf("DB: %v", err)
	}
	t.Cleanup(func() {
		if err := sqlDB.Close(); err != nil {
			t.Errorf("Close: %v", err)
		}
	})
	budgetOf := func(t *testing.T, repo repository.AlertRepository) (int64, int64) {
		t.Helper()
		alertRepo, ok := repo.(*AlertRepository)
		if !ok {
			t.Fatalf("alert repository = %T, want *AlertRepository", repo)
		}
		return alertRepo.maxPerAccount, alertRepo.maxStored
	}
	// One row per place the shipped budget is set: the constants, and the repository that
	// NewAlertRepository and the server's backend each build
	cases := []struct {
		name   string
		budget func(t *testing.T) (perAccount, stored int64)
	}{
		{"constants", func(*testing.T) (int64, int64) {
			return repository.MaxAlertsPerAccount, repository.MaxStoredAlerts
		}},
		{"NewAlertRepository", func(t *testing.T) (int64, int64) {
			return budgetOf(t, NewAlertRepository(db))
		}},
		{"newSQLBackend", func(t *testing.T) (int64, int64) {
			return budgetOf(t, newSQLBackend(db).Alert())
		}},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			perAccount, stored := tc.budget(t)

			if perAccount != 100 || stored != 10000 {
				t.Errorf("budget = (%d per account, %d stored), want (100, 10000)", perAccount, stored)
			}
		})
	}
}

// leakMarker is the password in the connection strings below, so a test can tell whether any output
// repeats it
const leakMarker = "Pw4LeakCheck"

// captureConnectorLog collects the logrus output, where db.Connect logs every failed attempt, until the
// test ends
func captureConnectorLog(t *testing.T) *bytes.Buffer {
	t.Helper()
	var buf bytes.Buffer
	previous := log.StandardLogger().Out
	log.SetOutput(&buf)
	t.Cleanup(func() { log.SetOutput(previous) })
	return &buf
}

// clearPostgresEnv blanks, until the test ends, every PG* variable pgx reads as a connection default.
// pgx treats an empty value as unset, so a developer's PGSERVICE, PGSSLMODE or similar cannot change
// how the synthetic connection strings below parse or connect
func clearPostgresEnv(t *testing.T) {
	t.Helper()
	for _, name := range []string{
		"PGAPPNAME", "PGCHANNELBINDING", "PGCONNECT_TIMEOUT", "PGDATABASE", "PGHOST", "PGMAXPROTOCOLVERSION",
		"PGMINPROTOCOLVERSION", "PGOPTIONS", "PGPASSFILE", "PGPASSWORD", "PGPORT", "PGREQUIREAUTH",
		"PGSERVICE", "PGSERVICEFILE", "PGSSLCERT", "PGSSLKEY", "PGSSLMODE", "PGSSLNEGOTIATION",
		"PGSSLPASSWORD", "PGSSLROOTCERT", "PGSSLSNI", "PGTARGETSESSIONATTRS", "PGTZ", "PGUSER",
	} {
		t.Setenv(name, "")
	}
}

// leakMarkedDatabaseURLs returns, per DB_TYPE, a well-formed connection string to addr with leakMarker
// as its password
func leakMarkedDatabaseURLs(addr string) map[string]string {
	return map[string]string{
		"postgres": "postgres://postgres:" + leakMarker + "@" + addr + "/TradeManagement?sslmode=disable",
		"mssql":    "sqlserver://sa:" + leakMarker + "@" + addr + "?database=TradeManagement&encrypt=disable",
	}
}

// listenOnLoopback opens a listener on a free loopback port and closes it when the test ends
func listenOnLoopback(t *testing.T) net.Listener {
	t.Helper()
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen on loopback: %v", err)
	}
	t.Cleanup(func() {
		if err := listener.Close(); err != nil {
			t.Errorf("close loopback listener: %v", err)
		}
	})
	return listener
}

// closingDatabaseURLs returns leakMarkedDatabaseURLs aimed at a loopback listener that closes every
// connection it accepts, and a channel that holds a value once the listener has accepted one.
// Connecting fails during the handshake at once, with no closed port or timeout to wait on
func closingDatabaseURLs(t *testing.T) (map[string]string, <-chan struct{}) {
	t.Helper()
	listener := listenOnLoopback(t)
	accepted := make(chan struct{}, 1)
	go func() {
		for {
			conn, err := listener.Accept()
			if err != nil {
				return
			}
			// Signalled before the close, so a client that has seen the close finds the signal
			select {
			case accepted <- struct{}{}:
			default:
			}
			_ = conn.Close()
		}
	}()
	return leakMarkedDatabaseURLs(listener.Addr().String()), accepted
}

// heldConnection is a connection holdingDatabaseURLs' listener accepted and holds. closed is closed once
// the client has closed the connection
type heldConnection struct{ closed <-chan struct{} }

// holdingDatabaseURLs returns leakMarkedDatabaseURLs aimed at a loopback listener that accepts every
// connection and never answers it, and a channel that receives each connection once the client's first
// handshake bytes have arrived. A connection attempt then waits for a reply that never comes
func holdingDatabaseURLs(t *testing.T) (map[string]string, <-chan heldConnection) {
	t.Helper()
	listener := listenOnLoopback(t)
	arrived := make(chan heldConnection)
	done := make(chan struct{})
	// Registered after the listener's cleanup, so it runs first: it ends every handler and closes the
	// connections the clients left open
	t.Cleanup(func() { close(done) })
	go func() {
		for {
			conn, err := listener.Accept()
			if err != nil {
				return
			}
			go holdConnection(conn, arrived, done)
		}
	}()
	return leakMarkedDatabaseURLs(listener.Addr().String()), arrived
}

// holdConnection reads conn's first bytes, hands it on to arrived and then reads it to its end without
// writing. The server side closes conn only once done is closed, so before that its end is the
// client's close
func holdConnection(conn net.Conn, arrived chan<- heldConnection, done <-chan struct{}) {
	go func() {
		<-done
		_ = conn.Close()
	}()
	if _, err := io.ReadFull(conn, make([]byte, 1)); err != nil {
		return
	}
	closed := make(chan struct{})
	go func() {
		defer close(closed)
		_, _ = io.Copy(io.Discard, conn)
	}()
	select {
	case arrived <- heldConnection{closed: closed}:
	case <-done:
	}
}

// queryHoldingServers serve, per DB_TYPE, one connection queryHoldingDatabaseURL's listener accepted
var queryHoldingServers = map[string]func(conn net.Conn, arrived chan<- heldConnection, done <-chan struct{}){
	"postgres": holdPostgresQuery,
	"mssql":    holdMSSQLQuery,
}

// queryHoldingDatabaseURL returns the dbType connection string of leakMarkedDatabaseURLs aimed at a
// loopback listener that completes the handshake of every connection it accepts, as that dialect's
// server does with no encryption and no password check, and never answers the first query. It also
// returns a channel that receives each connection once that query has arrived. A readiness attempt
// then logs in and waits for an answer that never comes
func queryHoldingDatabaseURL(t *testing.T, dbType string) (string, <-chan heldConnection) {
	t.Helper()
	serve, ok := queryHoldingServers[dbType]
	if !ok {
		t.Fatalf("no query-holding server for DB_TYPE %q", dbType)
	}
	listener := listenOnLoopback(t)
	arrived := make(chan heldConnection)
	done := make(chan struct{})
	// Registered after the listener's cleanup, so it runs first: it ends every handler and closes the
	// connections the clients left open
	t.Cleanup(func() { close(done) })
	go func() {
		for {
			conn, err := listener.Accept()
			if err != nil {
				return
			}
			go serve(conn, arrived, done)
		}
	}()
	return leakMarkedDatabaseURLs(listener.Addr().String())[dbType], arrived
}

// closeWhenDone closes conn once done is closed, and ends with it every read on conn
func closeWhenDone(conn net.Conn, done <-chan struct{}) {
	go func() {
		<-done
		_ = conn.Close()
	}()
}

// handOnHeld runs read, which reads a held connection until the client closes it or done is closed, and
// hands the connection on to arrived with a closed channel that is closed once read returns
func handOnHeld(arrived chan<- heldConnection, done <-chan struct{}, read func()) {
	closed := make(chan struct{})
	go func() {
		defer close(closed)
		read()
	}()
	select {
	case arrived <- heldConnection{closed: closed}:
	case <-done:
	}
}

// readPostgresMessage reads one frontend message that follows the startup packet, a type byte and an
// Int32 length that counts itself, and returns its type
func readPostgresMessage(r io.Reader) (byte, error) {
	var header [5]byte
	if _, err := io.ReadFull(r, header[:]); err != nil {
		return 0, err
	}
	length := binary.BigEndian.Uint32(header[1:])
	if length < 4 {
		return 0, fmt.Errorf("frontend message %q has length %d, shorter than its length field", header[0], length)
	}
	if _, err := io.CopyN(io.Discard, r, int64(length)-4); err != nil {
		return 0, err
	}
	return header[0], nil
}

// holdPostgresQuery serves conn as a PostgreSQL server that trusts every user. It answers a
// StartupMessage with AuthenticationOk, BackendKeyData and ReadyForQuery, and hands conn on to arrived
// once the first Query has arrived, which it never answers. As the server does, it closes a connection
// that carries a CancelRequest once it has read the request, and closes its side of conn when the
// client sends Terminate, so the connection then ends with the client's own close
func holdPostgresQuery(conn net.Conn, arrived chan<- heldConnection, done <-chan struct{}) {
	closeWhenDone(conn, done)
	// The startup packet: an Int32 length that counts itself, then an Int32 code whose high 16 bits are
	// the protocol's major version, 3, in a StartupMessage, and 1234 in a CancelRequest
	var startup [8]byte
	if _, err := io.ReadFull(conn, startup[:]); err != nil {
		return
	}
	length := binary.BigEndian.Uint32(startup[:4])
	if length < uint32(len(startup)) {
		_ = conn.Close()
		return
	}
	if _, err := io.CopyN(io.Discard, conn, int64(length)-int64(len(startup))); err != nil {
		return
	}
	// Any other code is a CancelRequest: with sslmode=disable the client sends no SSLRequest
	if binary.BigEndian.Uint32(startup[4:])>>16 != 3 {
		_ = conn.Close()
		return
	}
	if _, err := conn.Write([]byte{
		'R', 0, 0, 0, 8, 0, 0, 0, 0, // AuthenticationOk
		'K', 0, 0, 0, 12, 0, 0, 0, 1, 0, 0, 0, 1, // BackendKeyData: process id 1, secret key 1
		'Z', 0, 0, 0, 5, 'I', // ReadyForQuery, idle
	}); err != nil {
		return
	}
	if typ, err := readPostgresMessage(conn); err != nil || typ != 'Q' {
		_ = conn.Close()
		return
	}
	handOnHeld(arrived, done, func() {
		for {
			typ, err := readPostgresMessage(conn)
			if err != nil {
				return
			}
			if half, ok := conn.(interface{ CloseWrite() error }); ok && typ == 'X' {
				_ = half.CloseWrite()
			}
		}
	})
}

// TDS packet types and the status bit that ends a message, as go-mssqldb's tds.go and buf.go define them
const (
	tdsSQLBatch     = 1
	tdsReply        = 4
	tdsLogin7       = 16
	tdsPrelogin     = 18
	tdsEndOfMessage = 0x01
)

// readTDSMessage reads one TDS message, its packets up to the one whose status ends the message, and
// returns its type. Each packet starts with an 8-byte header: the type, the status and the packet's
// big-endian length, header included
func readTDSMessage(r io.Reader) (byte, error) {
	for {
		var header [8]byte
		if _, err := io.ReadFull(r, header[:]); err != nil {
			return 0, err
		}
		length := binary.BigEndian.Uint16(header[2:4])
		if int(length) < len(header) {
			return 0, fmt.Errorf("TDS packet of type %d has length %d, shorter than its header", header[0], length)
		}
		if _, err := io.CopyN(io.Discard, r, int64(length)-int64(len(header))); err != nil {
			return 0, err
		}
		if header[1]&tdsEndOfMessage != 0 {
			return header[0], nil
		}
	}
}

// writeTDSMessage writes payload as a TDS message of type typ in one packet, packet number 1
func writeTDSMessage(w io.Writer, typ byte, payload []byte) error {
	packet := []byte{typ, tdsEndOfMessage, 0, 0, 0, 0, 1, 0}
	binary.BigEndian.PutUint16(packet[2:4], uint16(len(packet)+len(payload)))
	_, err := w.Write(append(packet, payload...))
	return err
}

// holdMSSQLQuery serves conn as a SQL Server that offers no encryption and accepts every login, with
// the byte layout go-mssqldb's readPrelogin, parseLoginAck and parseDone read. It answers PRELOGIN
// with ENCRYPTION set to ENCRYPT_NOT_SUP and LOGIN7 with a LOGINACK and a final DONE, and hands conn
// on to arrived once the first SQL batch has arrived. It never answers that batch, or the ATTENTION
// that cancels it
func holdMSSQLQuery(conn net.Conn, arrived chan<- heldConnection, done <-chan struct{}) {
	closeWhenDone(conn, done)
	if typ, err := readTDSMessage(conn); err != nil || typ != tdsPrelogin {
		_ = conn.Close()
		return
	}
	// One option, ENCRYPTION at offset 6 with length 1, the terminator, then ENCRYPT_NOT_SUP
	if err := writeTDSMessage(conn, tdsReply, []byte{0x01, 0x00, 0x06, 0x00, 0x01, 0xFF, 0x02}); err != nil {
		return
	}
	if typ, err := readTDSMessage(conn); err != nil || typ != tdsLogin7 {
		_ = conn.Close()
		return
	}
	if err := writeTDSMessage(conn, tdsReply, []byte{
		// LOGINACK, little-endian length 10: interface SQL_TSQL, big-endian TDS version 7.4, an empty
		// program name and big-endian program version 0
		0xAD, 10, 0, 1, 0x74, 0x00, 0x00, 0x04, 0, 0, 0, 0, 0,
		// DONE, little-endian: status final, current command 0, 64-bit row count 0
		0xFD, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
	}); err != nil {
		return
	}
	if typ, err := readTDSMessage(conn); err != nil || typ != tdsSQLBatch {
		_ = conn.Close()
		return
	}
	handOnHeld(arrived, done, func() { _, _ = io.Copy(io.Discard, conn) })
}

// mssqlCancelDrainTimeout is go-mssqldb v1.11.2's cancelDrainTimeout (token.go): how long a query whose
// context has ended waits, after sending ATTENTION, for the server to confirm the cancellation
const mssqlCancelDrainTimeout = 5 * time.Second

// failedAttemptHook is a logrus hook that hands on the error of the first connection attempt db.Connect
// logs as failed
type failedAttemptHook chan error

func (failedAttemptHook) Levels() []log.Level { return log.AllLevels }

func (h failedAttemptHook) Fire(entry *log.Entry) error {
	if err, ok := entry.Data[log.ErrorKey].(error); ok {
		select {
		case h <- err:
		default:
		}
	}
	return nil
}

// awaitFailedAttempt returns a channel that receives the error of the first connection attempt
// db.Connect logs as failed, through a hook on the standard logger until the test ends
func awaitFailedAttempt(t *testing.T) <-chan error {
	t.Helper()
	attempts := make(failedAttemptHook, 1)
	logger := log.StandardLogger()
	previous := logger.ReplaceHooks(log.LevelHooks{})
	hooks := log.LevelHooks{}
	for level, levelHooks := range previous {
		hooks[level] = slices.Clone(levelHooks)
	}
	hooks.Add(attempts)
	logger.ReplaceHooks(hooks)
	t.Cleanup(func() { logger.ReplaceHooks(previous) })
	return attempts
}

func TestConnectAlertTestBackend_malformedURL_errorWithholdsURL(t *testing.T) {
	clearPostgresEnv(t)
	cases := []struct {
		name   string
		dbType string
		url    string
	}{
		{"postgresNonNumericPort", "postgres", "postgres://postgres:" + leakMarker + "@localhost:notaport/TradeManagement"},
		{"postgresInvalidSslmode", "postgres", "postgres://postgres:" + leakMarker + "@localhost:5432/TradeManagement?sslmode=bogus"},
		{"postgresKeywordValueNonNumericPort", "postgres", "host=localhost user=postgres password=" + leakMarker + " port=notaport dbname=TradeManagement"},
		// pgx's best-effort redaction misses a password in the port position
		{"postgresMarkerInPort", "postgres", "postgres://postgres@localhost:" + leakMarker + "/TradeManagement"},
		{"mssqlNonNumericPort", "mssql", "sqlserver://sa:" + leakMarker + "@localhost:notaport?database=TradeManagement"},
		{"mssqlInvalidEncrypt", "mssql", "sqlserver://sa:" + leakMarker + "@localhost:1433?database=TradeManagement&encrypt=bogus"},
		// go-mssqldb repeats a rejected port value
		{"mssqlKeywordValueMarkerInPort", "mssql", "server=localhost," + leakMarker + ";user id=sa;password=x"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			connectorLog := captureConnectorLog(t)

			// A zero DB_CONNECT_TIMEOUT would end db.Connect after one attempt if the check let the URL through
			_, err := connectAlertTestBackend(context.Background(), config.DatabaseConfig{Type: tc.dbType, Url: tc.url, RetryInterval: time.Hour})

			if err == nil || !strings.Contains(err.Error(), "DB_URL") {
				t.Fatalf("connectAlertTestBackend = %v, want an error naming DB_URL", err)
			}
			for _, leaked := range []string{leakMarker, tc.url} {
				if strings.Contains(err.Error(), leaked) || strings.Contains(connectorLog.String(), leaked) {
					t.Errorf("error %q or connector log %q repeats %q", err, connectorLog, leaked)
				}
			}
		})
	}
}

func TestConnectAlertTestBackend_nonpositiveRetryInterval_errorNamesSetting(t *testing.T) {
	clearPostgresEnv(t)
	urls, _ := closingDatabaseURLs(t)
	cases := []struct {
		name     string
		dbType   string
		interval time.Duration
	}{
		{"postgresZero", "postgres", 0},
		{"postgresNegative", "postgres", -time.Second},
		{"mssqlZero", "mssql", 0},
		{"mssqlNegative", "mssql", -time.Second},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			// Reaching time.NewTicker would panic and end the test binary instead of returning
			_, err := connectAlertTestBackend(context.Background(), config.DatabaseConfig{Type: tc.dbType, Url: urls[tc.dbType], RetryInterval: tc.interval})

			if err == nil || !strings.Contains(err.Error(), "DB_RETRY_INTERVAL") {
				t.Errorf("connectAlertTestBackend(RetryInterval %s) = %v, want an error naming DB_RETRY_INTERVAL", tc.interval, err)
			}
		})
	}
}

func TestConnectAlertTestBackend_unreachableDatabase_errorNamesConnectStage(t *testing.T) {
	clearPostgresEnv(t)
	for _, dbType := range []string{"postgres", "mssql"} {
		t.Run(dbType, func(t *testing.T) {
			urls, accepted := closingDatabaseURLs(t)
			connectorLog := captureConnectorLog(t)
			failedAttempt := awaitFailedAttempt(t)
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			result := make(chan error, 1)

			// Neither the deadline nor a retry comes during the test, so the first attempt runs to the
			// driver's own failure at the listener, and the wait ends when ctx is cancelled after it
			go func() {
				_, err := connectAlertTestBackend(ctx, config.DatabaseConfig{Type: dbType, Url: urls[dbType], ConnectTimeout: time.Hour, RetryInterval: time.Hour})
				result <- err
			}()
			var attemptErr error
			select {
			case attemptErr = <-failedAttempt:
			case err := <-result:
				t.Fatalf("connectAlertTestBackend = %v before any connection attempt failed", err)
			}
			cancel()
			err := <-result

			select {
			case <-accepted:
			default:
				t.Errorf("first attempt failed with %v before reaching the listener", attemptErr)
			}
			if errors.Is(attemptErr, context.Canceled) || errors.Is(attemptErr, context.DeadlineExceeded) {
				t.Errorf("first attempt failed with %v, want the driver's handshake failure, not the end of its context", attemptErr)
			}
			if err == nil || !strings.Contains(err.Error(), "DB_CONNECT_TIMEOUT") {
				t.Fatalf("connectAlertTestBackend = %v, want an error naming the DB_CONNECT_TIMEOUT stage", err)
			}
			if strings.Contains(err.Error(), leakMarker) || strings.Contains(connectorLog.String(), leakMarker) {
				t.Errorf("error %q or connector log %q repeats the password", err, connectorLog)
			}
		})
	}
}

func TestConnectAlertTestBackend_attemptBlocked_cancellationEndsAttempt(t *testing.T) {
	clearPostgresEnv(t)
	for _, dbType := range []string{"postgres", "mssql"} {
		t.Run(dbType, func(t *testing.T) {
			urls, arrived := holdingDatabaseURLs(t)
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			result := make(chan error, 1)

			// Neither the deadline nor a retry comes during the test, so only cancelling ctx can end the
			// attempt the listener holds
			go func() {
				_, err := connectAlertTestBackend(ctx, config.DatabaseConfig{Type: dbType, Url: urls[dbType], ConnectTimeout: time.Hour, RetryInterval: time.Hour})
				result <- err
			}()
			var held heldConnection
			select {
			case held = <-arrived:
			case err := <-result:
				t.Fatalf("connectAlertTestBackend = %v before its attempt reached the listener", err)
			}
			cancel()
			err := <-result

			if err == nil || !strings.Contains(err.Error(), "DB_CONNECT_TIMEOUT") || !errors.Is(err, context.Canceled) {
				t.Errorf("connectAlertTestBackend = %v, want an error naming the DB_CONNECT_TIMEOUT stage that wraps context.Canceled", err)
			}
			// Returns once the client has closed the held connection; the go test timeout bounds a client
			// that never does
			<-held.closed
		})
	}
}

func TestConnectAlertTestBackend_readinessQueryBlocked_cancellationEndsAttempt(t *testing.T) {
	clearPostgresEnv(t)
	for _, dbType := range []string{"postgres", "mssql"} {
		t.Run(dbType, func(t *testing.T) {
			url, arrived := queryHoldingDatabaseURL(t, dbType)
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			result := make(chan error, 1)

			// Neither the deadline nor a retry comes during the test, so only cancelling ctx can end the
			// readiness query the listener holds after the login
			go func() {
				_, err := connectAlertTestBackend(ctx, config.DatabaseConfig{Type: dbType, Url: url, ConnectTimeout: time.Hour, RetryInterval: time.Hour})
				result <- err
			}()
			var held heldConnection
			select {
			case held = <-arrived:
			case err := <-result:
				t.Fatalf("connectAlertTestBackend = %v before its readiness query reached the listener", err)
			}
			cancelled := time.Now()
			cancel()
			err := <-result
			returned := time.Since(cancelled)

			if err == nil || !strings.Contains(err.Error(), "DB_CONNECT_TIMEOUT") || !errors.Is(err, context.Canceled) {
				t.Errorf("connectAlertTestBackend = %v, want an error naming the DB_CONNECT_TIMEOUT stage that wraps context.Canceled", err)
			}
			// The server never confirms a cancellation, so a query left to go-mssqldb's own cancellation
			// returns only once mssqlCancelDrainTimeout has passed. That wait always ends, so the bound,
			// which pgx's at-once deadline is also well within, is what shows the attempt ended with ctx
			if returned >= mssqlCancelDrainTimeout {
				t.Errorf("connectAlertTestBackend returned %s after cancellation, want less than go-mssqldb's cancelDrainTimeout of %s", returned, mssqlCancelDrainTimeout)
			}
			// Returns once the client has closed the held connection; the go test timeout bounds a client
			// that never does
			<-held.closed
		})
	}
}

// classifiedConnectError is a failed connection attempt, or a failed close of the pool, as db.Connect
// logs it and connectAlertTestBackend returns it. A driver's error can name the user, database and
// host and repeat the server's login message, so Error gives only safeAlertError's classification of
// it. The driver's error stays reachable through errors.Is and errors.As, so an attempt that ended
// with its context still matches context.Canceled or context.DeadlineExceeded
type classifiedConnectError struct {
	class string
	cause error
}

func (e *classifiedConnectError) Error() string { return e.class }

func (e *classifiedConnectError) Unwrap() error { return e.cause }

// classifyConnectError wraps err, the error of a connection attempt or of closing the pool, in its
// classification, and returns nil for a nil err
func classifyConnectError(err error) error {
	if err == nil {
		return nil
	}
	safe := safeAlertError(err)
	class := safe.Error()
	// A storage failure's text names the alert statement it failed, which a connection is not
	var storage *alertStorageError
	if errors.As(safe, &storage) {
		class = storage.class
	}
	return &classifiedConnectError{class: class, cause: err}
}

const (
	// PostgreSQL's invalid_password, the SQLSTATE of a failed password check
	pgInvalidPassword = "28P01"
	// SQL Server's error number for a failed login
	mssqlLoginFailed = 18456
	// loginRejectionMarker is the user name the login-rejecting servers below put in their rejection,
	// as a real server's names the user, so a test can tell whether any output repeats it
	loginRejectionMarker = "LoginLeak7Marker"
)

// loginFailureDatabaseURL returns the dbType connection string of leakMarkedDatabaseURLs aimed at a
// loopback listener that serves every connection it accepts with serve. It also returns the listener's
// address and the channel serve hands a held connection on to
func loginFailureDatabaseURL(t *testing.T, dbType string, serve func(conn net.Conn, arrived chan<- heldConnection, done <-chan struct{})) (string, string, <-chan heldConnection) {
	t.Helper()
	listener := listenOnLoopback(t)
	arrived := make(chan heldConnection)
	done := make(chan struct{})
	// Registered after the listener's cleanup, so it runs first: it ends every handler and closes the
	// connections the clients left open
	t.Cleanup(func() { close(done) })
	go func() {
		for {
			conn, err := listener.Accept()
			if err != nil {
				return
			}
			go serve(conn, arrived, done)
		}
	}()
	addr := listener.Addr().String()
	dsn, ok := leakMarkedDatabaseURLs(addr)[dbType]
	if !ok {
		t.Fatalf("no connection string for DB_TYPE %q", dbType)
	}
	return dsn, addr, arrived
}

// rejectPostgresLogin serves conn as a PostgreSQL server that rejects every password. It answers a
// StartupMessage with the ErrorResponse of a failed password check, whose message names
// loginRejectionMarker, and then reads conn until the client closes it. As the server does, it closes a
// connection that carries a CancelRequest once it has read the request
func rejectPostgresLogin(conn net.Conn, _ chan<- heldConnection, done <-chan struct{}) {
	closeWhenDone(conn, done)
	defer func() { _ = conn.Close() }()
	// The startup packet: an Int32 length that counts itself, then an Int32 code whose high 16 bits are
	// the protocol's major version, 3, in a StartupMessage, and 1234 in a CancelRequest
	var startup [8]byte
	if _, err := io.ReadFull(conn, startup[:]); err != nil {
		return
	}
	length := binary.BigEndian.Uint32(startup[:4])
	if length < uint32(len(startup)) {
		return
	}
	if _, err := io.CopyN(io.Discard, conn, int64(length)-int64(len(startup))); err != nil {
		return
	}
	// Any other code is a CancelRequest: with sslmode=disable the client sends no SSLRequest
	if binary.BigEndian.Uint32(startup[4:])>>16 != 3 {
		return
	}
	// Each field is a type byte and a null-terminated value, and a zero byte ends the fields
	var fields []byte
	for _, field := range []struct {
		typ   byte
		value string
	}{
		{'S', "FATAL"},
		{'V', "FATAL"},
		{'C', pgInvalidPassword},
		{'M', `password authentication failed for user "` + loginRejectionMarker + `"`},
	} {
		fields = append(append(append(fields, field.typ), field.value...), 0)
	}
	fields = append(fields, 0)
	// ErrorResponse: its type byte, then an Int32 length that counts itself and the fields
	response := binary.BigEndian.AppendUint32([]byte{'E'}, uint32(4+len(fields)))
	if _, err := conn.Write(append(response, fields...)); err != nil {
		return
	}
	_, _ = io.Copy(io.Discard, conn)
}

// rejectMSSQLLogin serves conn as a SQL Server that offers no encryption and rejects every login, with
// the byte layout go-mssqldb's readPrelogin, parseError72 and parseDone read. It answers PRELOGIN as
// holdMSSQLQuery does, and LOGIN7 with the ERROR token of a failed login, whose message names
// loginRejectionMarker, and a final DONE whose status reports the error. It then reads conn until the
// client closes it
func rejectMSSQLLogin(conn net.Conn, _ chan<- heldConnection, done <-chan struct{}) {
	closeWhenDone(conn, done)
	defer func() { _ = conn.Close() }()
	if typ, err := readTDSMessage(conn); err != nil || typ != tdsPrelogin {
		return
	}
	// One option, ENCRYPTION at offset 6 with length 1, the terminator, then ENCRYPT_NOT_SUP
	if err := writeTDSMessage(conn, tdsReply, []byte{0x01, 0x00, 0x06, 0x00, 0x01, 0xFF, 0x02}); err != nil {
		return
	}
	if typ, err := readTDSMessage(conn); err != nil || typ != tdsLogin7 {
		return
	}
	message := utf16.Encode([]rune("Login failed for user '" + loginRejectionMarker + "'."))
	// The ERROR token's body, little-endian: the error number, state 1, class 14, the message as a
	// US_VARCHAR of UTF-16 code units, an empty server name and an empty procedure name as B_VARCHARs,
	// and line number 1
	body := binary.LittleEndian.AppendUint32(nil, mssqlLoginFailed)
	body = append(body, 1, 14)
	body = binary.LittleEndian.AppendUint16(body, uint16(len(message)))
	for _, unit := range message {
		body = binary.LittleEndian.AppendUint16(body, unit)
	}
	body = append(body, 0, 0)
	body = binary.LittleEndian.AppendUint32(body, 1)
	// ERROR, with the little-endian length of its body
	reply := append(binary.LittleEndian.AppendUint16([]byte{0xAA}, uint16(len(body))), body...)
	// DONE, little-endian: status DONE_ERROR, current command 0, 64-bit row count 0
	reply = append(reply, 0xFD, 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
	if err := writeTDSMessage(conn, tdsReply, reply); err != nil {
		return
	}
	_, _ = io.Copy(io.Discard, conn)
}

func TestConnectAlertTestBackend_attemptFailsWithDriverDetails_logAndErrorCarryClassOnly(t *testing.T) {
	clearPostgresEnv(t)
	reachesPgInvalidPassword := func(err error) bool {
		var pgErr interface{ SQLState() string }
		return errors.As(err, &pgErr) && pgErr.SQLState() == pgInvalidPassword
	}
	reachesMSSQLLoginFailed := func(err error) bool {
		var msErr mssql.Error
		return errors.As(err, &msErr) && msErr.Number == mssqlLoginFailed
	}
	isCanceled := func(err error) bool { return errors.Is(err, context.Canceled) }
	cases := []struct {
		name   string
		dbType string
		serve  func(conn net.Conn, arrived chan<- heldConnection, done <-chan struct{})
		// wantClass is the classification the attempt is logged and reported as
		wantClass string
		// reaches reports whether the returned error still wraps the driver's error or the end of ctx
		reaches func(error) bool
	}{
		{"postgresLoginRejected", "postgres", rejectPostgresLogin, "SQLSTATE " + pgInvalidPassword, reachesPgInvalidPassword},
		{"mssqlLoginRejected", "mssql", rejectMSSQLLogin, fmt.Sprintf("SQL Server error %d", mssqlLoginFailed), reachesMSSQLLoginFailed},
		// The handshake is never answered, so the attempt ends with ctx, and the driver's error names
		// the address it dialed and, for pgx, the user and database
		{"postgresHandshakeUnanswered", "postgres", holdConnection, "context canceled", isCanceled},
		{"mssqlHandshakeUnanswered", "mssql", holdConnection, "context canceled", isCanceled},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			dsn, addr, arrived := loginFailureDatabaseURL(t, tc.dbType, tc.serve)
			connectorLog := captureConnectorLog(t)
			failedAttempt := awaitFailedAttempt(t)
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			result := make(chan error, 1)

			// Neither the deadline nor a retry comes during the test. A rejected login fails the first
			// attempt, which db.Connect logs before ctx is cancelled; an unanswered handshake holds the
			// first attempt until ctx is cancelled
			go func() {
				_, err := connectAlertTestBackend(ctx, config.DatabaseConfig{Type: tc.dbType, Url: dsn, ConnectTimeout: time.Hour, RetryInterval: time.Hour})
				result <- err
			}()
			var held *heldConnection
			select {
			case <-failedAttempt:
			case h := <-arrived:
				held = &h
			case err := <-result:
				t.Fatalf("connectAlertTestBackend = %v before its attempt failed or reached the listener", err)
			}
			cancel()
			err := <-result
			if held != nil {
				// Returns once the client has closed the held connection; the go test timeout bounds a
				// client that never does
				<-held.closed
			}

			if err == nil || !strings.Contains(err.Error(), "DB_CONNECT_TIMEOUT") || !strings.Contains(err.Error(), tc.wantClass) || !tc.reaches(err) {
				t.Errorf("connectAlertTestBackend = %v, want an error naming the DB_CONNECT_TIMEOUT stage and %q that wraps the driver's error", err, tc.wantClass)
			}
			if !strings.Contains(connectorLog.String(), tc.wantClass) {
				t.Errorf("connector log %q, want the failed attempt logged as %q", connectorLog, tc.wantClass)
			}
			for _, detail := range []string{loginRejectionMarker, leakMarker, addr, "TradeManagement"} {
				if strings.Contains(fmt.Sprint(err), detail) || strings.Contains(connectorLog.String(), detail) {
					t.Errorf("error %q or connector log %q repeats the driver's detail %q", err, connectorLog, detail)
				}
			}
		})
	}
}
