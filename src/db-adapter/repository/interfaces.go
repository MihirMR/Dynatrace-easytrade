package repository

import (
	"context"
	"errors"
	"time"

	pb "github.com/dynatrace/easytrade/dbadapter/proto"
)

type DBBackend interface {
	Ping(ctx context.Context) error
	Account() AccountRepository
	Balance() BalanceRepository
	CreditCard() CreditCardOrderRepository
	Instrument() InstrumentRepository
	Package() PackageRepository
	Pricing() PricingRepository
	Product() ProductRepository
	Trade() TradeRepository
	Alert() AlertRepository
}

type AccountRepository interface {
	Create(ctx context.Context, req *pb.CreateAccountRequest) (*pb.AccountMessage, error)
	GetByID(ctx context.Context, id string) (*pb.AccountMessage, error)
	GetByUsername(ctx context.Context, username string) (*pb.AccountMessage, error)
	GetAll(ctx context.Context) ([]*pb.AccountMessage, error)
	DeleteOlderThan(ctx context.Context, before *time.Time, origin string) (int32, error)
}

type BalanceRepository interface {
	Create(ctx context.Context, req *pb.CreateBalanceRequest) (*pb.BalanceMessage, error)
	GetByAccountID(ctx context.Context, accountID string) (*pb.BalanceMessage, error)
	Update(ctx context.Context, msg *pb.BalanceMessage) (*pb.BalanceMessage, error)
	AddHistory(ctx context.Context, req *pb.AddBalanceHistoryRequest) (*pb.BalanceHistoryMessage, error)
	DeleteHistoryOlderThan(ctx context.Context, date time.Time) (int32, error)
}

type CreditCardOrderRepository interface {
	Create(ctx context.Context, req *pb.CreateCreditCardOrderRequest) (*pb.CreditCardOrderMessage, error)
	GetByID(ctx context.Context, id string) (*pb.CreditCardOrderMessage, error)
	GetShippingAddress(ctx context.Context, orderID string) (*pb.ShippingAddressMessage, error)
	ExistsByAccountID(ctx context.Context, accountID string) (bool, error)
	GetStatusListByAccountID(ctx context.Context, accountID string) ([]*pb.CreditCardOrderStatusMessage, error)
	GetLastStatusByAccountID(ctx context.Context, accountID string) (*pb.CreditCardOrderStatusMessage, error)
	GetLastStatusByOrderID(ctx context.Context, orderID string) (*pb.CreditCardOrderStatusMessage, error)
	GetOrdersToManufacture(ctx context.Context) ([]*pb.CreditCardManufactureDataMessage, error)
	InsertStatus(ctx context.Context, req *pb.InsertNewStatusRequest) (*pb.CreditCardOrderStatusMessage, error)
	InsertCard(ctx context.Context, req *pb.InsertNewCreditCardRequest) (*pb.CreditCardMessage, error)
	Update(ctx context.Context, msg *pb.CreditCardOrderMessage) (*pb.CreditCardOrderMessage, error)
	DeleteByAccountID(ctx context.Context, accountID string) (int32, error)
}

type InstrumentRepository interface {
	GetByID(ctx context.Context, id string) (*pb.InstrumentMessage, error)
	GetAll(ctx context.Context) ([]*pb.InstrumentMessage, error)
	GetOwned(ctx context.Context, accountID, instrumentID string) (*pb.OwnedInstrumentMessage, error)
	GetAllOwned(ctx context.Context, accountID string) ([]*pb.OwnedInstrumentMessage, error)
	AddOwned(ctx context.Context, req *pb.AddOwnedInstrumentRequest) (*pb.OwnedInstrumentMessage, error)
	UpdateOwned(ctx context.Context, msg *pb.OwnedInstrumentMessage) (*pb.OwnedInstrumentMessage, error)
}

type PackageRepository interface {
	GetAll(ctx context.Context) ([]*pb.PackageMessage, error)
}

type PricingRepository interface {
	GetLatest(ctx context.Context) ([]*pb.PriceMessage, error)
	GetMostRecent(ctx context.Context, instrumentID string) (*pb.PriceMessage, error)
	GetForInstrument(ctx context.Context, instrumentID string, limit *int) ([]*pb.PriceMessage, error)
	GetAllAscByTimestamp(ctx context.Context, since time.Time) ([]*pb.PriceMessage, error)
	InsertBatch(ctx context.Context, req *pb.InsertPricesBatchRequest) (int32, error)
	DeleteOlderThan(ctx context.Context, date time.Time) (int32, error)
}

type ProductRepository interface {
	GetByID(ctx context.Context, id string) (*pb.ProductMessage, error)
	GetAll(ctx context.Context) ([]*pb.ProductMessage, error)
}

type TradeRepository interface {
	Create(ctx context.Context, req *pb.CreateTradeRequest) (*pb.TradeMessage, error)
	GetByID(ctx context.Context, id string) (*pb.TradeMessage, error)
	Update(ctx context.Context, msg *pb.TradeMessage) (*pb.TradeMessage, error)
	GetOpen(ctx context.Context) ([]*pb.TradeMessage, error)
	GetExpired(ctx context.Context) ([]*pb.TradeMessage, error)
	GetByAccount(ctx context.Context, accountID string, onlyOpen, onlyLong bool) ([]*pb.TradeMessage, error)
	DeleteOlderThan(ctx context.Context, date time.Time) (int32, error)
}

// ErrAlertReferenceNotFound is the database's refusal of an alert whose account or instrument id
// names no row, as its foreign keys report it
var ErrAlertReferenceNotFound = errors.New("account or instrument not found")

// ErrAccountAlertBudgetReached is Create's refusal of an alert for an account that already holds
// MaxAlertsPerAccount alerts
var ErrAccountAlertBudgetReached = errors.New("account alert budget reached")

// ErrAlertStoreBudgetReached is Create's refusal of an alert while the store already holds
// MaxStoredAlerts alerts
var ErrAlertStoreBudgetReached = errors.New("alert store budget reached")

// The alert budget. ListAlerts answers in one unary reply, the evaluator's armed read across all
// accounts included, and its caller keeps gRPC's default 4 MiB receive limit. A maximal AlertMessage
// is about 231 bytes on the wire, so MaxStoredAlerts alerts take at most about 2.3 MB, about 55% of
// that limit. Alerts count in every state, because a re-arm can arm any stored alert
const (
	MaxAlertsPerAccount = 100
	MaxStoredAlerts     = 10000
)

type AlertRepository interface {
	// Create inserts an armed alert: enabled, arming revision 1, not acknowledged, no trigger. It
	// returns ErrAlertReferenceNotFound when the account or instrument id names no row. Creates run
	// one at a time, each counting before it inserts in one transaction, so concurrent creates never
	// pass the budget: it returns ErrAccountAlertBudgetReached when the account already holds
	// MaxAlertsPerAccount alerts and ErrAlertStoreBudgetReached when the store already holds
	// MaxStoredAlerts, checked in that order, and inserts nothing then
	Create(ctx context.Context, req *pb.CreateAlertRequest) (*pb.AlertMessage, error)
	// List returns all accounts' alerts when req.AccountId is empty; ArmedOnly, TriggeredOnly
	// and UnacknowledgedOnly combine with AND
	List(ctx context.Context, req *pb.ListAlertsRequest) ([]*pb.AlertMessage, error)
	// GetByID returns ErrNotFound for an unknown id
	GetByID(ctx context.Context, id string) (*pb.AlertMessage, error)
	// UpdateEnabled with true re-arms: enables, clears the trigger fields and acknowledged, and adds
	// 1 to ArmingRevision; with false it only sets Enabled = false. It returns the row as this call
	// wrote it, read in the same transaction, and ErrNotFound for an unknown id
	UpdateEnabled(ctx context.Context, id string, enabled bool) (*pb.AlertMessage, error)
	// Delete returns ErrNotFound for an unknown id
	Delete(ctx context.Context, id string) (int32, error)
	// Trigger is the only writer of a non-null TriggeredAt: one conditional statement on id,
	// arming revision, enabled and untriggered. Zero matching rows returns (false, nil), not an error
	Trigger(ctx context.Context, id string, armingRevision int32, triggerValue string) (bool, error)
	// Acknowledge returns ErrNotFound for an unknown id and (0, nil) for a known id whose current
	// arming has not triggered
	Acknowledge(ctx context.Context, id string) (int32, error)
}
