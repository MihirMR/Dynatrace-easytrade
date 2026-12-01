using EasyTrade.BrokerService.Entities.Alerts;
using EasyTrade.BrokerService.Entities.Alerts.DTO;
using EasyTrade.BrokerService.Entities.Alerts.Repository;
using EasyTrade.BrokerService.Entities.Alerts.Service;
using EasyTrade.BrokerService.Entities.Balances;
using EasyTrade.BrokerService.Entities.Balances.Repository;
using EasyTrade.BrokerService.Entities.Instruments;
using EasyTrade.BrokerService.Entities.Instruments.Repository;
using EasyTrade.BrokerService.ExceptionHandling.Exceptions;
using EasyTrade.BrokerService.Test.Fakes;
using Grpc.Core;
using Microsoft.Extensions.Logging;

namespace EasyTrade.BrokerService.Test.UnitTests
{
    public class AlertServiceTests
    {
        private static readonly Guid AccountId = new("a1000000-0000-4000-8000-000000000001");
        private static readonly Guid OtherAccountId = new("a1000000-0000-4000-8000-000000000002");
        private static readonly Guid UnknownAccountId = new("a1000000-0000-4000-8000-0000000000ff");
        private static readonly Guid ProductId = new("b1000000-0000-4000-8000-000000000001");
        private static readonly Guid HeldInstrumentId = new("c1000000-0000-4000-8000-000000000001");
        private static readonly Guid ZeroQuantityInstrumentId = new(
            "c1000000-0000-4000-8000-000000000002"
        );
        private static readonly Guid UnheldInstrumentId = new(
            "c1000000-0000-4000-8000-000000000003"
        );
        private static readonly Guid UnknownInstrumentId = new(
            "c1000000-0000-4000-8000-0000000000ff"
        );
        private static readonly Guid UnknownAlertId = new("e1000000-0000-4000-8000-0000000000ff");

        // Bounds each wait on a test task, so a request that never ends fails the row instead of
        // hanging the run.
        private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(5);

        private static readonly DateTimeOffset CreatedTime = FakeAlertRepository.BaseTime.AddDays(
            -1
        );
        private static readonly DateTimeOffset TriggerTime = CreatedTime.AddHours(1);

        // The service's audit and listing templates, as the log state carries them.
        private const string EnabledChangedTemplate =
            "Alert [{alertId}] of account [{accountId}] enabled [{enabled}] "
            + "revision [{armingRevision}]";
        private const string DeletedTemplate = "Alert [{alertId}] of account [{accountId}] deleted";
        private const string AcknowledgeAcceptedTemplate =
            "Alert [{alertId}] of account [{accountId}] acknowledgement request accepted";
        private const string AlertsListedTemplate =
            "Listed [{count}] alerts for account [{accountId}]";
        private const string NotificationsListedTemplate =
            "Listed [{count}] notifications for account [{accountId}]";

        // Values of triggers the store records while a call is in flight, distinct from every
        // fixture trigger value.
        private const decimal LaterTriggerValue = 14.75m;
        private const decimal HandoffTriggerValue = 10.25m;

        private static readonly Alert ArmedAlert = new(
            Id: new Guid("e1000000-0000-4000-8000-000000000001"),
            AccountId: AccountId,
            InstrumentId: HeldInstrumentId,
            Type: AlertType.TARGET_PRICE,
            Direction: AlertDirection.ABOVE,
            Threshold: 10m,
            Enabled: true,
            ArmingRevision: 1,
            TriggeredAt: null,
            TriggerValue: null,
            Acknowledged: false,
            CreatedAt: CreatedTime
        );

        // Created before UnacknowledgedNotification but triggered after it, so creation order and
        // trigger order differ and each listing shows which one it sorts by.
        private static readonly Alert AcknowledgedNotification = new(
            Id: new Guid("e1000000-0000-4000-8000-000000000002"),
            AccountId: AccountId,
            InstrumentId: HeldInstrumentId,
            Type: AlertType.PROFIT_LOSS,
            Direction: AlertDirection.BELOW,
            Threshold: -5m,
            Enabled: true,
            ArmingRevision: 1,
            TriggeredAt: TriggerTime.AddMinutes(2),
            TriggerValue: -6.25m,
            Acknowledged: true,
            CreatedAt: CreatedTime.AddMinutes(1)
        );

        private static readonly Alert UnacknowledgedNotification = new(
            Id: new Guid("e1000000-0000-4000-8000-000000000003"),
            AccountId: AccountId,
            InstrumentId: UnheldInstrumentId,
            Type: AlertType.TARGET_PRICE,
            Direction: AlertDirection.BELOW,
            Threshold: 20m,
            Enabled: true,
            ArmingRevision: 2,
            TriggeredAt: TriggerTime.AddMinutes(1),
            TriggerValue: 19.5m,
            Acknowledged: false,
            CreatedAt: CreatedTime.AddMinutes(2)
        );

        // Newest of all rows; any listing that shows it has ignored the account filter.
        private static readonly Alert OtherAccountNotification = new(
            Id: new Guid("e1000000-0000-4000-8000-000000000004"),
            AccountId: OtherAccountId,
            InstrumentId: UnheldInstrumentId,
            Type: AlertType.TARGET_PRICE,
            Direction: AlertDirection.ABOVE,
            Threshold: 30m,
            Enabled: true,
            ArmingRevision: 1,
            TriggeredAt: TriggerTime.AddMinutes(3),
            TriggerValue: 31m,
            Acknowledged: false,
            CreatedAt: CreatedTime.AddMinutes(3)
        );

        private static readonly Alert TriggeredAlert = new(
            Id: new Guid("e1000000-0000-4000-8000-000000000005"),
            AccountId: AccountId,
            InstrumentId: HeldInstrumentId,
            Type: AlertType.PROFIT_LOSS,
            Direction: AlertDirection.ABOVE,
            Threshold: 12m,
            Enabled: true,
            ArmingRevision: 1,
            TriggeredAt: TriggerTime,
            TriggerValue: 12.5m,
            Acknowledged: true,
            CreatedAt: CreatedTime
        );

        private FakeAlertRepository? _alertRepository;
        private FakeBalanceRepository? _balanceRepository;
        private FakeInstrumentRepository? _instrumentRepository;
        private RecordingLogger<AlertService>? _logger;

        // The case enums are public, not private: xUnit passes them to the public theories, and a
        // public method cannot take a parameter of a less accessible type.
        public enum ValidCase
        {
            TargetPriceAboveHeld,
            TargetPriceBelowUnheld,
            ProfitLossAboveHeld,
            ProfitLossBelowNegativeHeld,
        }

        // Every rejecting branch of CreateAlertAsync, the threshold domain included, plus four
        // order rows: a missing accountId answers before a missing instrumentId, a field error
        // before the account check, the account check before the instrument check, and the
        // instrument check before the holding check.
        public enum CreateCase
        {
            MissingAccountId,
            MissingAccountAndInstrumentId,
            MissingInstrumentId,
            LowercaseType,
            LowercaseDirection,
            MissingThreshold,
            ThresholdTooManyIntegerDigits,
            ThresholdTooManyFractionalDigits,
            TargetPriceZeroThreshold,
            TargetPriceNegativeThreshold,
            ProfitLossUnheldInstrument,
            ProfitLossZeroQuantityInstrument,
            MissingThresholdUnknownAccount,
            UnknownAccount,
            UnknownAccountAndInstrument,
            UnknownInstrument,
            ProfitLossUnknownInstrument,
        }

        // The alert budget a create meets: room left, the request's account at its budget, or
        // the store at its budget.
        public enum BudgetState
        {
            Open,
            AccountFull,
            StoreFull,
        }

        // The state of every alert seeded to fill a budget.
        public enum StoredState
        {
            Armed,
            Disabled,
            Triggered,
        }

        public enum UpdateCase
        {
            EnableTriggered,
            DisableTriggered,
            MissingEnabled,
        }

        public enum MissCase
        {
            DeleteUnknownAlert,
            AcknowledgeUnknownAlert,
            UpdateUnknownAlert,
            DeleteFalseAfterFoundGet,
            AcknowledgeFalseAfterFoundGet,
        }

        public enum FoundCase
        {
            Delete,
            AcknowledgeTriggered,
        }

        public enum ListCase
        {
            AlertsOfUnknownAccount,
            NotificationsOfUnknownAccount,
            AlertsOfAccountWithoutAlerts,
            AlertsOfAccount,
            AllNotifications,
            UnacknowledgedNotifications,
        }

        [Theory]
        [InlineData(ValidCase.TargetPriceAboveHeld)]
        [InlineData(ValidCase.TargetPriceBelowUnheld)]
        [InlineData(ValidCase.ProfitLossAboveHeld)]
        [InlineData(ValidCase.ProfitLossBelowNegativeHeld)]
        public async Task CreateAlert_Valid_ShouldReturnArmedAlert(ValidCase validCase)
        {
            // Arrange
            (CreateAlertDTO Request, AlertType Type, AlertDirection Direction) testCase =
                validCase switch
                {
                    ValidCase.TargetPriceAboveHeld => (
                        Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m),
                        AlertType.TARGET_PRICE,
                        AlertDirection.ABOVE
                    ),
                    ValidCase.TargetPriceBelowUnheld => (
                        Request("TARGET_PRICE", UnheldInstrumentId, "BELOW", 10m),
                        AlertType.TARGET_PRICE,
                        AlertDirection.BELOW
                    ),
                    ValidCase.ProfitLossAboveHeld => (
                        Request("PROFIT_LOSS", HeldInstrumentId, "ABOVE", 5m),
                        AlertType.PROFIT_LOSS,
                        AlertDirection.ABOVE
                    ),
                    ValidCase.ProfitLossBelowNegativeHeld => (
                        Request("PROFIT_LOSS", HeldInstrumentId, "BELOW", -5m),
                        AlertType.PROFIT_LOSS,
                        AlertDirection.BELOW
                    ),
                    _ => throw new ArgumentOutOfRangeException(nameof(validCase), validCase, null),
                };
            AlertService service = BuildFixtureService([]);

            // Act
            AlertDTO created = await service.CreateAlertAsync(testCase.Request);

            // Assert
            Alert expected = new(
                Id: created.Id,
                AccountId: AccountId,
                InstrumentId: testCase.Request.InstrumentId!.Value,
                Type: testCase.Type,
                Direction: testCase.Direction,
                Threshold: testCase.Request.Threshold!.Value,
                Enabled: true,
                ArmingRevision: 1,
                TriggeredAt: null,
                TriggerValue: null,
                Acknowledged: false,
                CreatedAt: created.CreatedAt
            );
            AssertDtoRepresents(expected, created);
            Assert.Equal(expected, Assert.Single(_alertRepository!.All()));
        }

        // Every rejecting case under every budget state.
        public static TheoryData<CreateCase, BudgetState> InvalidCreateRows
        {
            get
            {
                TheoryData<CreateCase, BudgetState> rows = new();
                foreach (CreateCase createCase in Enum.GetValues<CreateCase>())
                {
                    foreach (BudgetState budget in Enum.GetValues<BudgetState>())
                    {
                        rows.Add(createCase, budget);
                    }
                }
                return rows;
            }
        }

        // The budget is the last rule: with room left, or with the request's account or the
        // whole store at its budget, the case's own rule answers with its own message, and no
        // create, where db-adapter applies the budget, and no list is attempted.
        [Theory]
        [MemberData(nameof(InvalidCreateRows))]
        public async Task CreateAlert_Invalid_ShouldThrow(CreateCase createCase, BudgetState budget)
        {
            // Arrange
            CreateAlertDTO request = InvalidRequest(createCase);
            Alert[] seeded = BudgetAlerts(
                budget,
                request.AccountId ?? AccountId,
                StoredState.Armed
            );
            AlertService service = BuildFixtureService(seeded);
            (Type Type, string Message) expected = ExpectedRejection(createCase);

            // Act
            Exception error = await Assert.ThrowsAsync(
                expected.Type,
                () => service.CreateAlertAsync(request)
            );

            // Assert: the first failing check answers, its message is the response body, and
            // nothing is written.
            Assert.Equal(expected.Message, error.Message);
            Assert.Equal(
                (seeded.Length, 0, 0),
                (
                    _alertRepository!.All().Count,
                    _alertRepository.CallCount(FakeAlertRepositoryMethod.Create),
                    _alertRepository.ListCallCount
                )
            );
        }

        // A budget at its limit, filled with alerts all in one state, since every state counts.
        // The create reaches the repository, whose insert db-adapter refuses as ResourceExhausted
        // and the fake as the real wrapper reports it; no list is read. A full account is
        // refused while another account still creates; a full store refuses every account. A
        // refusal names its limit, writes nothing and logs nothing.
        [Theory]
        [InlineData(BudgetState.AccountFull, StoredState.Armed)]
        [InlineData(BudgetState.AccountFull, StoredState.Disabled)]
        [InlineData(BudgetState.AccountFull, StoredState.Triggered)]
        [InlineData(BudgetState.StoreFull, StoredState.Armed)]
        [InlineData(BudgetState.StoreFull, StoredState.Disabled)]
        [InlineData(BudgetState.StoreFull, StoredState.Triggered)]
        public async Task CreateAlert_BudgetReached_ShouldRefuseWithoutWrite(
            BudgetState budget,
            StoredState state
        )
        {
            // Arrange: a second known account, holding no alert, creates after the first.
            Alert[] seeded = BudgetAlerts(budget, AccountId, state);
            AlertService service = BuildFixtureService(seeded);
            _balanceRepository!.AddBalance(new Balance(OtherAccountId, 1000));
            CreateAlertDTO otherRequest = Request("TARGET_PRICE", UnheldInstrumentId, "ABOVE", 10m);
            otherRequest.AccountId = OtherAccountId;
            const string storeMessage = "The alert store already holds the maximum of 10000 alerts";
            (string FullMessage, string? OtherMessage) expected = budget switch
            {
                BudgetState.AccountFull => (
                    $"Account {AccountId} already has the maximum of 100 alerts",
                    null
                ),
                BudgetState.StoreFull => (storeMessage, storeMessage),
                _ => throw new ArgumentOutOfRangeException(nameof(budget), budget, null),
            };

            // Act
            Exception? fullError = await Record.ExceptionAsync(
                () =>
                    service.CreateAlertAsync(
                        Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m)
                    )
            );
            AlertDTO? otherCreated = null;
            Exception? otherError = await Record.ExceptionAsync(
                async () => otherCreated = await service.CreateAlertAsync(otherRequest)
            );

            // Assert: the refusals, then the reads, the writes, the stored rows and the log.
            Assert.Equal(
                (typeof(InvalidAlertException), expected.FullMessage),
                (fullError?.GetType(), fullError?.Message)
            );
            if (expected.OtherMessage is null)
            {
                Assert.Null(otherError);
                Assert.Equal(OtherAccountId, otherCreated?.AccountId);
            }
            else
            {
                Assert.Equal(
                    (typeof(InvalidAlertException), expected.OtherMessage),
                    (otherError?.GetType(), otherError?.Message)
                );
            }
            Assert.Empty(_alertRepository!.ListCalls);
            IReadOnlyList<Alert> stored = _alertRepository.All();
            Assert.Equal(
                (
                    2,
                    seeded.Length + (otherCreated is null ? 0 : 1),
                    seeded.Count(alert => alert.AccountId == AccountId)
                ),
                (
                    _alertRepository.CallCount(FakeAlertRepositoryMethod.Create),
                    stored.Count,
                    stored.Count(alert => alert.AccountId == AccountId)
                )
            );
            object?[] auditedIds = otherCreated is null ? [] : [otherCreated.Id];
            Assert.Equal(auditedIds, _logger!.Entries.Select(entry => entry.GetField("alertId")));
        }

        // One alert short of a budget, a create is accepted and fills it; the next create of the
        // same account reaches the repository and is refused with that budget's message. Neither
        // create reads a list.
        [Theory]
        [InlineData(BudgetState.AccountFull)]
        [InlineData(BudgetState.StoreFull)]
        public async Task CreateAlert_OneBelowBudget_ShouldCreateThenRefuse(BudgetState budget)
        {
            // Arrange
            Alert[] seeded = BudgetAlerts(budget, AccountId, StoredState.Armed, shortBy: 1);
            AlertService service = BuildFixtureService(seeded);
            CreateAlertDTO request = Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m);
            string expectedMessage = budget switch
            {
                BudgetState.AccountFull =>
                    $"Account {AccountId} already has the maximum of 100 alerts",
                BudgetState.StoreFull =>
                    "The alert store already holds the maximum of 10000 alerts",
                _ => throw new ArgumentOutOfRangeException(nameof(budget), budget, null),
            };

            // Act
            AlertDTO created = await service.CreateAlertAsync(request);
            InvalidAlertException refused = await Assert.ThrowsAsync<InvalidAlertException>(
                () => service.CreateAlertAsync(request)
            );

            // Assert
            Assert.Equal(
                (true, expectedMessage, seeded.Length + 1, 2, 0),
                (
                    _alertRepository!.Get(created.Id) is not null,
                    refused.Message,
                    _alertRepository.All().Count,
                    _alertRepository.CallCount(FakeAlertRepositoryMethod.Create),
                    _alertRepository.ListCallCount
                )
            );
        }

        // Only db-adapter's ResourceExhausted with one of the budget's two exact details is a
        // budget refusal. gRPC also answers ResourceExhausted for transport limits, and a budget
        // detail under another status is no refusal either: each stays that very DbException
        // (503), with no list read, no row written and nothing logged.
        [Theory]
        [InlineData(
            StatusCode.ResourceExhausted,
            "Received message larger than max (4194305 vs. 4194304)"
        )]
        [InlineData(StatusCode.ResourceExhausted, "Account alert budget reached")]
        [InlineData(StatusCode.ResourceExhausted, "alert store budget reached ")]
        [InlineData(StatusCode.ResourceExhausted, "")]
        [InlineData(StatusCode.Unavailable, "account alert budget reached")]
        [InlineData(StatusCode.Internal, "alert store budget reached")]
        public async Task CreateAlert_CreateFailsWithoutBudgetRefusal_ShouldPropagateDbException(
            StatusCode rpcStatus,
            string detail
        )
        {
            // Arrange
            AlertService service = BuildFixtureService([ArmedAlert]);
            DbException failure = CreateFailure(rpcStatus, detail);
            _alertRepository!.ThrowOnNext(FakeAlertRepositoryMethod.Create, failure);

            // Act
            Exception? error = await Record.ExceptionAsync(
                () =>
                    service.CreateAlertAsync(
                        Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m)
                    )
            );

            // Assert
            Assert.Same(failure, error);
            Assert.Equal(
                (1, 0, 0),
                (
                    _alertRepository.CallCount(FakeAlertRepositoryMethod.Create),
                    _alertRepository.ListCallCount,
                    _logger!.Entries.Count
                )
            );
            Assert.Equal(ArmedAlert, Assert.Single(_alertRepository.All()));
        }

        // db-adapter's ResourceExhausted reply through the real repository and gRPC client: the
        // status detail arrives as db-adapter sends it, so each of the budget's two details is
        // the 400 naming its limit, and a transport limit's detail stays the DbException (503)
        // around the reply. One create call is made and nothing is logged.
        [Theory]
        [InlineData(AlertService.AccountBudgetReachedDetail, BudgetState.AccountFull)]
        [InlineData(AlertService.StoreBudgetReachedDetail, BudgetState.StoreFull)]
        [InlineData("Received message larger than max (4194305 vs. 4194304)", BudgetState.Open)]
        public async Task CreateAlert_ResourceExhaustedThroughRealRepository_ShouldMapByDetail(
            string detail,
            BudgetState refused
        )
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.ReplyWithStatus(StatusCode.ResourceExhausted, detail);
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertService service = BuildFixtureService([], _ => new AlertRepository(connector));
            (Type Type, string? Message) expected = refused switch
            {
                BudgetState.AccountFull => (
                    typeof(InvalidAlertException),
                    $"Account {AccountId} already has the maximum of 100 alerts"
                ),
                BudgetState.StoreFull => (
                    typeof(InvalidAlertException),
                    "The alert store already holds the maximum of 10000 alerts"
                ),
                _ => (typeof(DbException), null),
            };

            // Act
            Exception? error = await Record.ExceptionAsync(
                () =>
                    service.CreateAlertAsync(
                        Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m)
                    )
            );

            // Assert: a refusal carries its own message; a DbException wraps the reply itself.
            Assert.Equal(
                expected,
                (error?.GetType(), expected.Message is null ? null : error?.Message)
            );
            if (expected.Message is null)
            {
                RpcException reply = Assert.IsType<RpcException>(error?.InnerException);
                Assert.Equal(
                    (StatusCode.ResourceExhausted, detail),
                    (reply.StatusCode, reply.Status.Detail)
                );
            }
            Assert.Equal((1, 0), (handler.CallCount, _logger!.Entries.Count));
        }

        // Concurrent creates of one account three alerts short of its budget: the repository
        // applies the budget atomically at the insert, so exactly three are created, every other
        // one is refused with the account's message, and the account ends at its budget. No
        // create reads a list.
        [Fact]
        public async Task CreateAlert_ConcurrentNearAccountBudget_ShouldCreateExactlyBudget()
        {
            // Arrange: every create starts at once, released by one gate.
            const int room = 3;
            const int creators = 16;
            Alert[] seeded = BudgetAlerts(
                BudgetState.AccountFull,
                AccountId,
                StoredState.Armed,
                shortBy: room
            );
            AlertService service = BuildFixtureService(seeded);
            TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<Exception?>[] creates =
            [
                .. Enumerable
                    .Range(0, creators)
                    .Select(_ =>
                        Task.Run<Exception?>(async () =>
                        {
                            await gate.Task;
                            return await Record.ExceptionAsync(
                                () =>
                                    service.CreateAlertAsync(
                                        Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m)
                                    )
                            );
                        })
                    ),
            ];

            // Act
            gate.SetResult();
            Exception?[] errors = await Task.WhenAll(creates).WaitAsync(WaitBound);

            // Assert: every refusal is the account's 400, and the alerts the successful creates
            // stored and audited are the account's only new rows.
            Exception[] refusals = [.. errors.OfType<Exception>()];
            Assert.All(
                refusals,
                refusal =>
                    Assert.Equal(
                        (
                            typeof(InvalidAlertException),
                            $"Account {AccountId} already has the maximum of 100 alerts"
                        ),
                        (refusal.GetType(), refusal.Message)
                    )
            );
            Guid[] added =
            [
                .. _alertRepository!
                    .All()
                    .Where(alert => alert.AccountId == AccountId)
                    .Select(alert => alert.Id)
                    .Except(seeded.Select(alert => alert.Id))
                    .Order(),
            ];
            Assert.Equal(
                (room, creators - room, AlertService.MaxAlertsPerAccount, creators, 0),
                (
                    added.Length,
                    refusals.Length,
                    _alertRepository.All().Count(alert => alert.AccountId == AccountId),
                    _alertRepository.CallCount(FakeAlertRepositoryMethod.Create),
                    _alertRepository.ListCallCount
                )
            );
            Assert.Equal(
                added,
                _logger!.Entries.Select(entry => (Guid)entry.GetField("alertId")!).Order()
            );
        }

        [Fact]
        public async Task CreateAlert_Success_ShouldLogNamedFields()
        {
            // Arrange
            AlertService service = BuildFixtureService([]);
            CreateAlertDTO request = Request("PROFIT_LOSS", HeldInstrumentId, "BELOW", -5m);

            // Act
            AlertDTO created = await service.CreateAlertAsync(request);

            // Assert: the logged id is the one the repository generated, so the line was written
            // after the repository call returned.
            LogEntry entry = Assert.Single(_logger!.Sink.ByLevel(LogLevel.Information));
            (string Name, object Value)[] expectedFields =
            [
                ("alertId", created.Id),
                ("accountId", AccountId),
                ("type", "PROFIT_LOSS"),
                ("instrumentId", HeldInstrumentId),
                ("direction", "BELOW"),
                ("threshold", -5m),
            ];
            Assert.All(
                expectedFields,
                field => Assert.Equal(field.Value, entry.GetField(field.Name))
            );
        }

        // Both references pass the checks, then the create RPC fails as the real repository
        // reports it. NotFound means a reference was removed before the insert: the 404 names
        // both ids and nothing is read again. Any other status stays the DbException thrown.
        // Strict mocks admit only the two check reads; no row is stored and nothing is logged.
        [Theory]
        [InlineData(StatusCode.NotFound)]
        [InlineData(StatusCode.Unavailable)]
        [InlineData(StatusCode.DeadlineExceeded)]
        public async Task CreateAlert_CreateRpcFailsAfterChecks_ShouldMapToDomainOrPropagate(
            StatusCode rpcStatus
        )
        {
            // Arrange: each reference is read once, by its own check.
            Balance balance = new(AccountId, 1000);
            Instrument instrument = new(HeldInstrumentId, ProductId, "HELD", "Held", "Held");
            DbException createFailure = CreateFailure(rpcStatus, rpcStatus.ToString());
            Mock<IBalanceRepository> balances = new(MockBehavior.Strict);
            balances
                .Setup(repository => repository.GetBalanceOfAccountAsync(AccountId))
                .ReturnsAsync(balance);
            Mock<IInstrumentRepository> instruments = new(MockBehavior.Strict);
            instruments
                .Setup(repository => repository.GetInstrumentAsync(HeldInstrumentId))
                .ReturnsAsync(instrument);
            FakeAlertRepository alerts = new();
            alerts.ThrowOnNext(FakeAlertRepositoryMethod.Create, createFailure);
            RecordingLogger<AlertService> logger = new();
            AlertService service = new(
                alerts,
                balances.Object,
                instruments.Object,
                new ExistingCallLimits(),
                TimeProvider.System,
                logger
            );
            CreateAlertDTO request = Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m);

            // Act
            Exception thrown = await Assert.ThrowsAnyAsync<Exception>(
                () => service.CreateAlertAsync(request)
            );

            // Assert: NotFound is the 404 naming both ids; any other status is the very
            // DbException thrown below the service.
            if (rpcStatus == StatusCode.NotFound)
            {
                BalanceNotFoundException notFound = Assert.IsType<BalanceNotFoundException>(thrown);
                Assert.Equal(
                    $"Account {AccountId} or instrument {HeldInstrumentId} not found",
                    notFound.Message
                );
            }
            else
            {
                Assert.Same(createFailure, thrown);
            }
            Assert.Equal(1, alerts.CallCount(FakeAlertRepositoryMethod.Create));
            balances.Verify(
                repository => repository.GetBalanceOfAccountAsync(AccountId),
                Times.Once()
            );
            instruments.Verify(
                repository => repository.GetInstrumentAsync(HeldInstrumentId),
                Times.Once()
            );
            balances.VerifyNoOtherCalls();
            instruments.VerifyNoOtherCalls();
            Assert.Empty(alerts.All());
            Assert.Empty(logger.Entries);
        }

        // Public, not private, like the case enums above: xUnit passes it to the public theory
        // below, and a public method cannot take a parameter of a less accessible type.
        public enum NullCase
        {
            Create,
            UpdateEnabled,
        }

        // The null-request guards of CreateAlertAsync and UpdateEnabledAsync, which only a direct
        // caller reaches: MVC never binds a null body. With an alert seeded, the rejection names
        // the parameter and leaves no repository call, row change or log line behind.
        [Theory]
        [InlineData(NullCase.Create)]
        [InlineData(NullCase.UpdateEnabled)]
        public async Task RequestDto_Null_ShouldThrowArgumentNullWithoutRepositoryCall(
            NullCase nullCase
        )
        {
            // Arrange
            AlertService service = BuildFixtureService([ArmedAlert]);
            Func<Task> act = nullCase switch
            {
                NullCase.Create => () => service.CreateAlertAsync(null!),
                NullCase.UpdateEnabled => () => service.UpdateEnabledAsync(ArmedAlert.Id, null!),
                _ => throw new ArgumentOutOfRangeException(nameof(nullCase), nullCase, null),
            };

            // Act
            ArgumentNullException thrown = await Assert.ThrowsAsync<ArgumentNullException>(act);

            // Assert
            Assert.Equal("request", thrown.ParamName);
            Assert.All(
                Enum.GetValues<FakeAlertRepositoryMethod>(),
                method => Assert.Equal(0, _alertRepository!.CallCount(method))
            );
            Assert.Equal(ArmedAlert, Assert.Single(_alertRepository!.All()));
            Assert.Empty(_logger!.Entries);
        }

        // The update's reply is the snapshot of that update. The wrapper hands it back only after
        // a later write has landed in the store, so the stored row, which a second read returns,
        // differs from the reply in its revision and trigger data; the DTO and the audit line
        // must still be the reply's. The strict wrapper answers only the update and a read by id,
        // each through the store, so any other alert repository call fails the row.
        [Theory]
        [InlineData(UpdateCase.EnableTriggered)]
        [InlineData(UpdateCase.DisableTriggered)]
        [InlineData(UpdateCase.MissingEnabled)]
        public async Task UpdateEnabled_Value_ShouldApplyRule(UpdateCase updateCase)
        {
            // Arrange: a null expectation means the request is rejected, with no alert call, and
            // the row is untouched.
            Guid id = TriggeredAlert.Id;
            (
                bool? Enabled,
                Alert? Expected,
                Func<FakeAlertRepository, Task> LaterWrite,
                (Alert? Row, bool StampedByStore) Stored
            ) testCase = updateCase switch
            {
                // Another PATCH re-arms at revision 3, and the evaluator triggers that arming.
                UpdateCase.EnableTriggered => (
                    true,
                    TriggeredAlert with
                    {
                        Enabled = true,
                        ArmingRevision = 2,
                        TriggeredAt = null,
                        TriggerValue = null,
                        Acknowledged = false,
                    },
                    async store =>
                    {
                        _ = await store.UpdateEnabledAsync(id, true);
                        _ = await store.TriggerAsync(id, 3, LaterTriggerValue);
                    },
                    (
                        TriggeredAlert with
                        {
                            Enabled = true,
                            ArmingRevision = 3,
                            TriggeredAt = null,
                            TriggerValue = LaterTriggerValue,
                            Acknowledged = false,
                        },
                        true
                    )
                ),
                // Another PATCH re-arms at revision 2 and clears the trigger data the reply kept.
                UpdateCase.DisableTriggered => (
                    false,
                    TriggeredAlert with
                    {
                        Enabled = false,
                    },
                    async store =>
                    {
                        _ = await store.UpdateEnabledAsync(id, true);
                    },
                    (
                        TriggeredAlert with
                        {
                            Enabled = true,
                            ArmingRevision = 2,
                            TriggeredAt = null,
                            TriggerValue = null,
                            Acknowledged = false,
                        },
                        false
                    )
                ),
                UpdateCase.MissingEnabled => (
                    null,
                    null,
                    _ => Task.CompletedTask,
                    (TriggeredAlert, false)
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(updateCase), updateCase, null),
            };
            AlertService service = BuildFixtureService(
                [TriggeredAlert],
                store =>
                {
                    Mock<IAlertRepository> wrapper = new(MockBehavior.Strict);
                    wrapper
                        .Setup(repository =>
                            repository.UpdateEnabledAsync(
                                id,
                                It.IsAny<bool>(),
                                It.IsAny<CancellationToken>()
                            )
                        )
                        .Returns(
                            async (Guid alertId, bool enabled, CancellationToken token) =>
                            {
                                Alert? reply = await store.UpdateEnabledAsync(
                                    alertId,
                                    enabled,
                                    token
                                );
                                await testCase.LaterWrite(store);
                                return reply;
                            }
                        );
                    wrapper
                        .Setup(repository =>
                            repository.GetAlertAsync(id, It.IsAny<CancellationToken>())
                        )
                        .Returns(
                            (Guid alertId, CancellationToken token) =>
                                store.GetAlertAsync(alertId, token)
                        );
                    return wrapper.Object;
                }
            );
            UpdateAlertDTO request = new() { Enabled = testCase.Enabled };
            Func<Task<AlertDTO>> act = () => service.UpdateEnabledAsync(id, request);

            // Act & Assert: the rejection leaves the row, every alert call and the log untouched.
            if (testCase.Expected is null)
            {
                Exception? rejection = await Record.ExceptionAsync(act);
                Assert.Equal(
                    (typeof(InvalidAlertException), testCase.Stored, 0, 0),
                    (rejection?.GetType(), Stored(id), TotalAlertCalls(), _logger!.Entries.Count)
                );
                return;
            }

            // Act
            AlertDTO updated = await act();

            // Assert: the DTO and the one entry logged at any level, the audit line, carry the
            // reply; the store holds the later write, which a second read would have returned.
            Assert.Equal(
                (
                    DtoView(testCase.Expected),
                    LogLine(
                        LogLevel.Information,
                        EnabledChangedTemplate,
                        ("alertId", id),
                        ("accountId", AccountId),
                        ("enabled", testCase.Expected.Enabled),
                        ("armingRevision", testCase.Expected.ArmingRevision)
                    ),
                    testCase.Stored
                ),
                (DtoView(updated), Logged(), Stored(id))
            );
        }

        [Theory]
        [InlineData(MissCase.DeleteUnknownAlert)]
        [InlineData(MissCase.AcknowledgeUnknownAlert)]
        [InlineData(MissCase.UpdateUnknownAlert)]
        [InlineData(MissCase.DeleteFalseAfterFoundGet)]
        [InlineData(MissCase.AcknowledgeFalseAfterFoundGet)]
        public async Task AlertById_RepositoryReportsMiss_ShouldThrowAlertNotFound(
            MissCase missCase
        )
        {
            // Arrange
            AlertService service = BuildFixtureService([ArmedAlert]);
            FakeAlertRepositoryMethod? missingWrite = missCase switch
            {
                MissCase.DeleteFalseAfterFoundGet => FakeAlertRepositoryMethod.Delete,
                MissCase.AcknowledgeFalseAfterFoundGet => FakeAlertRepositoryMethod.Acknowledge,
                _ => null,
            };
            if (missingWrite is FakeAlertRepositoryMethod method)
            {
                // The read still finds the alert; only the write reports it gone, as after a
                // concurrent delete.
                _alertRepository!.MissNext(method);
            }
            Func<Task> act = missCase switch
            {
                MissCase.DeleteUnknownAlert => () => service.DeleteAlertAsync(UnknownAlertId),
                MissCase.AcknowledgeUnknownAlert => () =>
                    service.AcknowledgeAlertAsync(UnknownAlertId),
                MissCase.UpdateUnknownAlert => () =>
                    service.UpdateEnabledAsync(
                        UnknownAlertId,
                        new UpdateAlertDTO { Enabled = true }
                    ),
                MissCase.DeleteFalseAfterFoundGet => () => service.DeleteAlertAsync(ArmedAlert.Id),
                MissCase.AcknowledgeFalseAfterFoundGet => () =>
                    service.AcknowledgeAlertAsync(ArmedAlert.Id),
                _ => throw new ArgumentOutOfRangeException(nameof(missCase), missCase, null),
            };

            // Act & Assert: the miss is a 404, and no entry at any level claims a completed write.
            await Assert.ThrowsAsync<AlertNotFoundException>(act);
            Assert.Empty(_logger!.Entries);
        }

        // The write paths of DeleteAlertAsync and AcknowledgeAlertAsync when the alert exists.
        [Theory]
        [InlineData(FoundCase.Delete)]
        [InlineData(FoundCase.AcknowledgeTriggered)]
        public async Task AlertById_Found_ShouldApplyWrite(FoundCase foundCase)
        {
            // Arrange: a null expectation means the row is gone afterwards.
            Guid id = UnacknowledgedNotification.Id;
            AlertService service = BuildFixtureService([UnacknowledgedNotification]);
            (Func<Task> Act, Alert? Expected, string Template) testCase = foundCase switch
            {
                FoundCase.Delete => (() => service.DeleteAlertAsync(id), null, DeletedTemplate),
                FoundCase.AcknowledgeTriggered => (
                    () => service.AcknowledgeAlertAsync(id),
                    UnacknowledgedNotification with
                    {
                        Acknowledged = true,
                    },
                    AcknowledgeAcceptedTemplate
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(foundCase), foundCase, null),
            };

            // Act
            await testCase.Act();

            // Assert: the write applied, and the one entry logged at any level is the audit line
            // naming the alert and its account.
            Assert.Equal(
                (
                    testCase.Expected,
                    LogLine(
                        LogLevel.Information,
                        testCase.Template,
                        ("alertId", id),
                        ("accountId", AccountId)
                    )
                ),
                (_alertRepository!.Get(id), Logged())
            );
        }

        public enum HeldWriteCase
        {
            UpdateEnabled,
            Delete,
        }

        // The write's reply is held until the test releases it, so the service is seen while its
        // db-adapter call is still in flight: pending, with no entry logged at any level. Released
        // with the store's own answer, the row changes and the one entry logged is the audit
        // line; faulted with a DbException as the real repository reports one, that very
        // exception reaches the caller, the row is unchanged and nothing is logged. The strict
        // wrapper answers only the calls the operation makes, the delete's lookup through the
        // store and the write itself. Misses and cancelled writes have their own tests.
        [Theory]
        [InlineData(HeldWriteCase.UpdateEnabled, true)]
        [InlineData(HeldWriteCase.UpdateEnabled, false)]
        [InlineData(HeldWriteCase.Delete, true)]
        [InlineData(HeldWriteCase.Delete, false)]
        public async Task AlertWrite_ReplyHeld_ShouldAuditOnlyAfterSuccess(
            HeldWriteCase writeCase,
            bool succeeds
        )
        {
            // Arrange: a triggered, unacknowledged row, which either write would change. Every
            // source runs its continuations asynchronously, so the test never resumes inside the
            // service's write call, nor the service inside the test's release.
            Guid id = UnacknowledgedNotification.Id;
            TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<Alert?> updateReply = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            TaskCompletionSource<bool> deleteReply = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            (
                Action<Mock<IAlertRepository>, FakeAlertRepository> Answer,
                Func<AlertService, Task> Act,
                Func<FakeAlertRepository, Task> Succeed,
                Action<Exception> Fail,
                string Operation,
                Alert? Written,
                string Audit
            ) testCase = writeCase switch
            {
                // Enabling re-arms the triggered row at the next revision.
                HeldWriteCase.UpdateEnabled => (
                    (wrapper, _) =>
                        wrapper
                            .Setup(repository =>
                                repository.UpdateEnabledAsync(
                                    id,
                                    true,
                                    It.IsAny<CancellationToken>()
                                )
                            )
                            .Returns(() =>
                            {
                                received.TrySetResult();
                                return updateReply.Task;
                            }),
                    service =>
                        service.UpdateEnabledAsync(id, new UpdateAlertDTO { Enabled = true }),
                    async store => updateReply.SetResult(await store.UpdateEnabledAsync(id, true)),
                    failure => updateReply.SetException(failure),
                    nameof(IAlertRepository.UpdateEnabledAsync),
                    UnacknowledgedNotification with
                    {
                        ArmingRevision = 3,
                        TriggeredAt = null,
                        TriggerValue = null,
                    },
                    LogLine(
                        LogLevel.Information,
                        EnabledChangedTemplate,
                        ("alertId", id),
                        ("accountId", AccountId),
                        ("enabled", true),
                        ("armingRevision", 3)
                    )
                ),
                // The delete follows a lookup that finds the row.
                HeldWriteCase.Delete => (
                    (wrapper, store) =>
                    {
                        wrapper
                            .Setup(repository =>
                                repository.GetAlertAsync(id, It.IsAny<CancellationToken>())
                            )
                            .Returns(
                                (Guid alertId, CancellationToken token) =>
                                    store.GetAlertAsync(alertId, token)
                            );
                        wrapper
                            .Setup(repository =>
                                repository.DeleteAsync(id, It.IsAny<CancellationToken>())
                            )
                            .Returns(() =>
                            {
                                received.TrySetResult();
                                return deleteReply.Task;
                            });
                    },
                    service => service.DeleteAlertAsync(id),
                    async store => deleteReply.SetResult(await store.DeleteAsync(id)),
                    failure => deleteReply.SetException(failure),
                    nameof(IAlertRepository.DeleteAsync),
                    null,
                    LogLine(
                        LogLevel.Information,
                        DeletedTemplate,
                        ("alertId", id),
                        ("accountId", AccountId)
                    )
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(writeCase), writeCase, null),
            };
            AlertService service = BuildFixtureService(
                [UnacknowledgedNotification],
                store =>
                {
                    Mock<IAlertRepository> wrapper = new(MockBehavior.Strict);
                    testCase.Answer(wrapper, store);
                    return wrapper.Object;
                }
            );
            DbException failure = new(
                $"Db Adapter call error in \"{testCase.Operation}\" method: unavailable",
                new RpcException(new Status(StatusCode.Unavailable, "unavailable"))
            );

            // Act: the call is observed once its write has been received and is still held, then
            // the reply is released and the call awaited, each wait bounded.
            Task call = testCase.Act(service);
            await received.Task.WaitAsync(WaitBound);
            (bool Pending, string Entries) whileHeld = (!call.IsCompleted, Logged());
            if (succeeds)
            {
                await testCase.Succeed(_alertRepository!);
            }
            else
            {
                testCase.Fail(failure);
            }
            Exception? error = await Record.ExceptionAsync(() => call.WaitAsync(WaitBound));

            // Assert: pending and silent while held; then the outcome, every entry logged at any
            // level and the stored row.
            Assert.Equal(
                (
                    (true, ""),
                    succeeds ? null : (Exception?)failure,
                    succeeds ? testCase.Audit : "",
                    succeeds ? testCase.Written : UnacknowledgedNotification
                ),
                (whileHeld, error, Logged(), _alertRepository!.Get(id))
            );
        }

        public enum TokenCase
        {
            CreateAlert,
            GetAlerts,
            GetNotifications,
            UpdateEnabled,
            DeleteAlert,
            AcknowledgeAlert,
        }

        // Each member passes its caller's token on. The token is cancelled before the call, so
        // the first call that sees it fails before it decides anything: the account check of a
        // member that makes one, an existing-repository read that is then never started, so no
        // alert repository call follows; otherwise the first alert repository call, which fails
        // as a cancelled gRPC call does.
        [Theory]
        [InlineData(TokenCase.CreateAlert)]
        [InlineData(TokenCase.GetAlerts)]
        [InlineData(TokenCase.GetNotifications)]
        [InlineData(TokenCase.UpdateEnabled)]
        [InlineData(TokenCase.DeleteAlert)]
        [InlineData(TokenCase.AcknowledgeAlert)]
        public async Task AlertCall_CancelledToken_ShouldFailWithoutWriteOrAudit(
            TokenCase tokenCase
        )
        {
            // Arrange: a triggered, unacknowledged row, which every write would change.
            Guid id = UnacknowledgedNotification.Id;
            AlertService service = BuildFixtureService([UnacknowledgedNotification]);
            using CancellationTokenSource caller = new();
            caller.Cancel();
            CancellationToken token = caller.Token;
            (Func<Task> Act, FakeAlertRepositoryMethod? FirstCall) testCase = tokenCase switch
            {
                TokenCase.CreateAlert => (
                    () =>
                        service.CreateAlertAsync(
                            Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m),
                            token
                        ),
                    null
                ),
                TokenCase.GetAlerts => (() => service.GetAlertsAsync(AccountId, token), null),
                TokenCase.GetNotifications => (
                    () => service.GetNotificationsAsync(AccountId, false, token),
                    null
                ),
                TokenCase.UpdateEnabled => (
                    () =>
                        service.UpdateEnabledAsync(
                            id,
                            new UpdateAlertDTO { Enabled = true },
                            token
                        ),
                    FakeAlertRepositoryMethod.UpdateEnabled
                ),
                TokenCase.DeleteAlert => (
                    () => service.DeleteAlertAsync(id, token),
                    FakeAlertRepositoryMethod.Get
                ),
                TokenCase.AcknowledgeAlert => (
                    () => service.AcknowledgeAlertAsync(id, token),
                    FakeAlertRepositoryMethod.Get
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(tokenCase), tokenCase, null),
            };

            // Act: bounded, so a call that never ends fails the test instead of hanging it.
            DbException error = await Assert.ThrowsAsync<DbException>(
                () => testCase.Act().WaitAsync(TimeSpan.FromSeconds(5))
            );

            // Assert: the failure carries this very token and names the call that saw it, which
            // was the only alert repository call, if any; no row changed and no audit line
            // followed.
            OperationCanceledException cancellation = Assert.IsType<OperationCanceledException>(
                error.InnerException
            );
            Assert.Equal(token, cancellation.CancellationToken);
            if (testCase.FirstCall is null)
            {
                Assert.Equal(
                    "Db Adapter call error in \"GetBalanceOfAccountAsync\" method: "
                        + "the caller cancelled before a reply",
                    error.Message
                );
            }
            Assert.All(
                Enum.GetValues<FakeAlertRepositoryMethod>(),
                method =>
                    Assert.Equal(
                        method == testCase.FirstCall ? 1 : 0,
                        _alertRepository!.CallCount(method)
                    )
            );
            Assert.Equal(UnacknowledgedNotification, Assert.Single(_alertRepository!.All()));
            Assert.Empty(_logger!.Entries);
        }

        [Fact]
        public async Task Acknowledge_NotTriggered_ShouldChangeNothing()
        {
            // Arrange
            AlertService service = BuildFixtureService([ArmedAlert]);

            // Act
            await service.AcknowledgeAlertAsync(ArmedAlert.Id);

            // Assert: no notification is acknowledged in advance of a future trigger, and the
            // acknowledgement still reaches db-adapter, exactly once: only db-adapter's write sees
            // whether the arming has triggered by then, so the broker never skips it on its read.
            Assert.Equal(
                (ArmedAlert, 1),
                (
                    _alertRepository!.Get(ArmedAlert.Id),
                    _alertRepository.CallCount(FakeAlertRepositoryMethod.Acknowledge)
                )
            );
        }

        // The arming triggers after the service's lookup read it untriggered and before that
        // stale snapshot reaches the service. The acknowledgement must still reach db-adapter and
        // acknowledge the notification the arming now has, as an acknowledgement decided from the
        // lookup would not. The strict wrapper answers only the lookup and the acknowledgement,
        // each through the store, so any other alert repository call fails the test.
        [Fact]
        public async Task Acknowledge_TriggeredAfterLookup_ShouldAcknowledgeCurrentArming()
        {
            // Arrange
            Guid id = ArmedAlert.Id;
            AlertService service = BuildFixtureService(
                [ArmedAlert],
                store =>
                {
                    Mock<IAlertRepository> wrapper = new(MockBehavior.Strict);
                    wrapper
                        .Setup(repository =>
                            repository.GetAlertAsync(id, It.IsAny<CancellationToken>())
                        )
                        .Returns(
                            async (Guid alertId, CancellationToken token) =>
                            {
                                Alert? lookedUp = await store.GetAlertAsync(alertId, token);
                                _ = await store.TriggerAsync(
                                    alertId,
                                    lookedUp!.ArmingRevision,
                                    HandoffTriggerValue,
                                    token
                                );
                                return lookedUp;
                            }
                        );
                    wrapper
                        .Setup(repository =>
                            repository.AcknowledgeAsync(id, It.IsAny<CancellationToken>())
                        )
                        .Returns(
                            (Guid alertId, CancellationToken token) =>
                                store.AcknowledgeAsync(alertId, token)
                        );
                    return wrapper.Object;
                }
            );

            // Act
            await service.AcknowledgeAlertAsync(id);

            // Assert: the stored row is the arming the evaluator triggered, now acknowledged,
            // and the one entry logged at any level is the accepted line naming the alert and
            // its account.
            Assert.Equal(
                (
                    (
                        ArmedAlert with
                        {
                            TriggerValue = HandoffTriggerValue,
                            Acknowledged = true,
                        },
                        true
                    ),
                    LogLine(
                        LogLevel.Information,
                        AcknowledgeAcceptedTemplate,
                        ("alertId", id),
                        ("accountId", AccountId)
                    )
                ),
                (Stored(id), Logged())
            );
        }

        public enum AcknowledgeAuditCase
        {
            Triggered,
            NotTriggered,
        }

        // db-adapter acknowledges only an arming that has triggered when it writes, and the
        // broker learns only that the alert exists, so a real acknowledgement and the no-op on an
        // untriggered arming write the same outcome-neutral line.
        [Theory]
        [InlineData(AcknowledgeAuditCase.Triggered)]
        [InlineData(AcknowledgeAuditCase.NotTriggered)]
        public async Task Acknowledge_ArmingState_ShouldLogAcceptedRequest(
            AcknowledgeAuditCase auditCase
        )
        {
            // Arrange
            Alert seeded = auditCase switch
            {
                AcknowledgeAuditCase.Triggered => UnacknowledgedNotification,
                AcknowledgeAuditCase.NotTriggered => ArmedAlert,
                _ => throw new ArgumentOutOfRangeException(nameof(auditCase), auditCase, null),
            };
            (string Name, object Value)[] expectedFields =
            [
                ("alertId", seeded.Id),
                ("accountId", AccountId),
            ];
            AlertService service = BuildFixtureService([seeded]);

            // Act
            await service.AcknowledgeAlertAsync(seeded.Id);

            // Assert: exactly one line, with the accepted template and only the alert and account
            // ids as named fields, and its rendered text claims neither outcome.
            LogEntry entry = Assert.Single(_logger!.Sink.ByLevel(LogLevel.Information));
            Assert.Equal(
                "Alert [{alertId}] of account [{accountId}] acknowledgement request accepted",
                entry.GetField("{OriginalFormat}")
            );
            Assert.Equal(
                expectedFields.Select(field => field.Name).Append("{OriginalFormat}"),
                entry.State.Select(pair => pair.Key)
            );
            Assert.All(
                expectedFields,
                field => Assert.Equal(field.Value, entry.GetField(field.Name))
            );
            Assert.DoesNotContain(
                "acknowledged",
                entry.Message,
                StringComparison.OrdinalIgnoreCase
            );
            Assert.DoesNotContain(
                "changed nothing",
                entry.Message,
                StringComparison.OrdinalIgnoreCase
            );
        }

        [Theory]
        [InlineData(ListCase.AlertsOfUnknownAccount)]
        [InlineData(ListCase.NotificationsOfUnknownAccount)]
        [InlineData(ListCase.AlertsOfAccountWithoutAlerts)]
        [InlineData(ListCase.AlertsOfAccount)]
        [InlineData(ListCase.AllNotifications)]
        [InlineData(ListCase.UnacknowledgedNotifications)]
        public async Task ListAlerts_Account_ShouldMatchContract(ListCase listCase)
        {
            // Arrange: a null expectation means the account is unknown.
            Alert[] seeded =
                listCase == ListCase.AlertsOfAccountWithoutAlerts
                    ? []
                    :
                    [
                        ArmedAlert,
                        AcknowledgedNotification,
                        UnacknowledgedNotification,
                        OtherAccountNotification,
                    ];
            AlertService service = BuildFixtureService(seeded);
            (
                Func<Task<IEnumerable<AlertDTO>>> Act,
                Guid[]? ExpectedIds,
                string ListedTemplate
            ) testCase = listCase switch
            {
                ListCase.AlertsOfUnknownAccount => (
                    () => service.GetAlertsAsync(UnknownAccountId),
                    null,
                    AlertsListedTemplate
                ),
                ListCase.NotificationsOfUnknownAccount => (
                    () => service.GetNotificationsAsync(UnknownAccountId, true),
                    null,
                    NotificationsListedTemplate
                ),
                ListCase.AlertsOfAccountWithoutAlerts => (
                    () => service.GetAlertsAsync(AccountId),
                    [],
                    AlertsListedTemplate
                ),
                // Newest created first.
                ListCase.AlertsOfAccount => (
                    () => service.GetAlertsAsync(AccountId),
                    [UnacknowledgedNotification.Id, AcknowledgedNotification.Id, ArmedAlert.Id],
                    AlertsListedTemplate
                ),
                // Triggered alerts only, newest trigger first.
                ListCase.AllNotifications => (
                    () => service.GetNotificationsAsync(AccountId, false),
                    [AcknowledgedNotification.Id, UnacknowledgedNotification.Id],
                    NotificationsListedTemplate
                ),
                ListCase.UnacknowledgedNotifications => (
                    () => service.GetNotificationsAsync(AccountId, true),
                    [UnacknowledgedNotification.Id],
                    NotificationsListedTemplate
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(listCase), listCase, null),
            };

            // Act & Assert: an unknown account is a 404 that lists nothing and logs no entry at
            // any level.
            if (testCase.ExpectedIds is null)
            {
                Exception? error = await Record.ExceptionAsync(testCase.Act);
                Assert.Equal((typeof(BalanceNotFoundException), ""), (error?.GetType(), Logged()));
                return;
            }

            // Act
            IEnumerable<AlertDTO> results = await testCase.Act();

            // Assert: the listed ids in contract order, and the one entry logged at any level is
            // the Debug line that counts exactly those alerts for the account.
            Assert.Equal(
                (
                    string.Join(", ", testCase.ExpectedIds),
                    LogLine(
                        LogLevel.Debug,
                        testCase.ListedTemplate,
                        ("count", testCase.ExpectedIds.Length),
                        ("accountId", AccountId)
                    )
                ),
                (string.Join(", ", results.Select(alert => alert.Id)), Logged())
            );
        }

        [Fact]
        public async Task GetNotifications_RepositoryOrder_ShouldBePreserved()
        {
            // Arrange: db-adapter's order, newest trigger first, then two alerts triggered at the
            // same instant in ascending id order. The fake store breaks such ties by id
            // descending, so a stub returns this order; any service-side re-sort with an id
            // tie-break would swap the last two.
            Alert[] listed =
            [
                AcknowledgedNotification,
                UnacknowledgedNotification with
                {
                    TriggeredAt = TriggerTime,
                },
                TriggeredAlert,
            ];
            Mock<IAlertRepository> alertRepository = new(MockBehavior.Strict);
            alertRepository
                .Setup(repository =>
                    repository.ListAsync(
                        AccountId,
                        false,
                        true,
                        false,
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync(listed);
            AlertService service = new(
                alertRepository.Object,
                new FakeBalanceRepository([new Balance(AccountId, 1000)], []),
                new FakeInstrumentRepository(),
                new ExistingCallLimits(),
                TimeProvider.System,
                new RecordingLogger<AlertService>()
            );

            // Act
            IEnumerable<AlertDTO> results = await service.GetNotificationsAsync(AccountId, false);

            // Assert
            Assert.Equal(listed.Select(alert => alert.Id), results.Select(alert => alert.Id));
        }

        // Public, not private, like the case enums above: xUnit passes it to the public theories
        // below, and a public method cannot take a parameter of a less accessible type.
        public enum ReferenceCheck
        {
            AccountOnCreate,
            AccountOnList,
            AccountOnNotifications,
            InstrumentOnCreate,
            HoldingOnProfitLossCreate,
        }

        // The account, instrument and holding checks read through existing repositories that set
        // no deadline and take no token. The checked read never answers, as on a db-adapter that
        // accepted the call and stopped: the request stays pending until the alert call budget has
        // passed, then fails as a db-adapter failure naming that read, before any alert call and
        // without a log line.
        [Theory]
        [InlineData(
            ReferenceCheck.AccountOnCreate,
            nameof(IBalanceRepository.GetBalanceOfAccountAsync)
        )]
        [InlineData(
            ReferenceCheck.AccountOnList,
            nameof(IBalanceRepository.GetBalanceOfAccountAsync)
        )]
        [InlineData(
            ReferenceCheck.AccountOnNotifications,
            nameof(IBalanceRepository.GetBalanceOfAccountAsync)
        )]
        [InlineData(
            ReferenceCheck.InstrumentOnCreate,
            nameof(IInstrumentRepository.GetInstrumentAsync)
        )]
        [InlineData(
            ReferenceCheck.HoldingOnProfitLossCreate,
            nameof(IInstrumentRepository.GetOwnedInstrumentsOfAccountAsync)
        )]
        public async Task ReferenceCheck_ReadNeverAnswers_ShouldFailAtCallTimeoutWithoutAlertCall(
            ReferenceCheck check,
            string operation
        )
        {
            // Arrange
            ManualTimeProvider time = new();
            AlertService service = BuildUnansweredCheckService(check, time);
            Task request = StartCheckedRequest(service, check, CancellationToken.None);

            // Act
            (bool pendingBeforeBudget, Exception? error) = await ExpireCallBudgetAsync(
                time,
                request
            );

            // Assert
            Assert.Equal(
                (true, typeof(DbException), typeof(TimeoutException), true, 0, 0),
                (
                    pendingBeforeBudget,
                    error?.GetType(),
                    error?.InnerException?.GetType(),
                    NamesOperation(error, operation),
                    TotalAlertCalls(),
                    _logger!.Entries.Count
                )
            );
        }

        // The caller's token cancels while the checked read is pending: the wait ends at once,
        // with no time passing, as a db-adapter failure that wraps the cancellation of that very
        // token, before any alert call and without a log line.
        [Theory]
        [InlineData(
            ReferenceCheck.AccountOnCreate,
            nameof(IBalanceRepository.GetBalanceOfAccountAsync)
        )]
        [InlineData(
            ReferenceCheck.AccountOnList,
            nameof(IBalanceRepository.GetBalanceOfAccountAsync)
        )]
        [InlineData(
            ReferenceCheck.AccountOnNotifications,
            nameof(IBalanceRepository.GetBalanceOfAccountAsync)
        )]
        [InlineData(
            ReferenceCheck.InstrumentOnCreate,
            nameof(IInstrumentRepository.GetInstrumentAsync)
        )]
        [InlineData(
            ReferenceCheck.HoldingOnProfitLossCreate,
            nameof(IInstrumentRepository.GetOwnedInstrumentsOfAccountAsync)
        )]
        public async Task ReferenceCheck_CallerCancelsDuringRead_ShouldFailWithCancellation(
            ReferenceCheck check,
            string operation
        )
        {
            // Arrange
            ManualTimeProvider time = new();
            AlertService service = BuildUnansweredCheckService(check, time);
            using CancellationTokenSource caller = new();
            Task request = StartCheckedRequest(service, check, caller.Token);
            await time.WaitForCreatedTimersAsync(1).WaitAsync(WaitBound);

            // Act
            await caller.CancelAsync();
            Exception? error = await Record.ExceptionAsync(() => request.WaitAsync(WaitBound));

            // Assert
            Assert.Equal(
                (typeof(DbException), true, true, ManualTimeProvider.DefaultStart, 0, 0),
                (
                    error?.GetType(),
                    error?.InnerException is OperationCanceledException cancellation
                        && (cancellation.CancellationToken == caller.Token),
                    NamesOperation(error, operation),
                    time.GetUtcNow(),
                    TotalAlertCalls(),
                    _logger!.Entries.Count
                )
            );
        }

        // The 404 body message BrokerExceptionFilter returns for an alert id that does not exist.
        [Fact]
        public void AlertNotFoundException_AlertId_ShouldNameAlertInMessage()
        {
            // Arrange
            Guid alertId = new("0b3e6f7a-2c41-4d8e-9f10-5a6b7c8d9e0f");

            // Act
            AlertNotFoundException exception = new(alertId);

            // Assert
            Assert.Equal(
                "Alert with id 0b3e6f7a-2c41-4d8e-9f10-5a6b7c8d9e0f doesn't exist",
                exception.Message
            );
        }

        // Without arguments each alert exception leaves its message to the runtime, which names
        // the exception type, and carries no inner exception.
        [Theory]
        [InlineData(typeof(AlertNotFoundException))]
        [InlineData(typeof(InvalidAlertException))]
        public void AlertExceptionConstructor_NoArguments_ShouldUseDefaultMessageWithoutInner(
            Type exceptionType
        )
        {
            // Act
            Exception exception = (Exception)Activator.CreateInstance(exceptionType)!;

            // Assert
            Assert.Equal(
                ($"Exception of type '{exceptionType.FullName}' was thrown.", true),
                (exception.Message, exception.InnerException is null)
            );
        }

        // Built from a message and an underlying failure, each alert exception keeps the message
        // and that very failure instance as its inner exception.
        [Theory]
        [InlineData(typeof(AlertNotFoundException))]
        [InlineData(typeof(InvalidAlertException))]
        public void AlertExceptionConstructor_MessageAndInner_ShouldKeepMessageAndSameInner(
            Type exceptionType
        )
        {
            // Arrange
            string message = $"{exceptionType.Name} wraps an underlying failure";
            InvalidOperationException inner = new("Underlying failure.");

            // Act
            Exception exception = (Exception)
                Activator.CreateInstance(exceptionType, message, inner)!;

            // Assert
            Assert.Equal(
                (message, true),
                (exception.Message, ReferenceEquals(inner, exception.InnerException))
            );
        }

        // Waits until the code under test has started its bound, moves the clock to one tick
        // short of the alert call budget and notes whether the request is still pending with that
        // bound scheduled, then moves the last tick and returns the request's exception.
        private static async Task<(
            bool PendingBeforeBudget,
            Exception? Error
        )> ExpireCallBudgetAsync(ManualTimeProvider time, Task request)
        {
            await time.WaitForCreatedTimersAsync(1).WaitAsync(WaitBound);
            time.Advance(AlertRepository.CallTimeout - TimeSpan.FromTicks(1));
            bool pending = !request.IsCompleted && (time.ScheduledTimerCount == 1);
            time.Advance(TimeSpan.FromTicks(1));
            Exception? error = await Record.ExceptionAsync(() => request.WaitAsync(WaitBound));
            return (pending, error);
        }

        // GrpcHelper's prefix, which the exception filter reads the failed call's name from.
        private static bool NamesOperation(Exception? error, string operation)
        {
            return error?.Message.StartsWith(
                    $"Db Adapter call error in \"{operation}\" method: ",
                    StringComparison.Ordinal
                ) == true;
        }

        // The request whose first unanswered read is the given check's.
        private static Task StartCheckedRequest(
            AlertService service,
            ReferenceCheck check,
            CancellationToken cancellationToken
        )
        {
            switch (check)
            {
                case ReferenceCheck.AccountOnCreate:
                case ReferenceCheck.InstrumentOnCreate:
                    return service.CreateAlertAsync(
                        Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m),
                        cancellationToken
                    );
                case ReferenceCheck.AccountOnList:
                    return service.GetAlertsAsync(AccountId, cancellationToken);
                case ReferenceCheck.AccountOnNotifications:
                    return service.GetNotificationsAsync(AccountId, true, cancellationToken);
                case ReferenceCheck.HoldingOnProfitLossCreate:
                    return service.CreateAlertAsync(
                        Request("PROFIT_LOSS", HeldInstrumentId, "ABOVE", 5m),
                        cancellationToken
                    );
                default:
                    throw new ArgumentOutOfRangeException(nameof(check), check, null);
            }
        }

        // Strict mocks answer the account, instrument and holding reads of the fixture account
        // and its held instrument, except the read of the given check, whose task never
        // completes. The fake alert repository counts any alert call that follows.
        private AlertService BuildUnansweredCheckService(ReferenceCheck check, TimeProvider time)
        {
            Mock<IBalanceRepository> balances = new(MockBehavior.Strict);
            balances
                .Setup(repository => repository.GetBalanceOfAccountAsync(AccountId))
                .Returns(
                    check
                        is ReferenceCheck.AccountOnCreate
                            or ReferenceCheck.AccountOnList
                            or ReferenceCheck.AccountOnNotifications
                        ? NeverAnswered<Balance?>()
                        : Task.FromResult<Balance?>(new Balance(AccountId, 1000))
                );
            Mock<IInstrumentRepository> instruments = new(MockBehavior.Strict);
            instruments
                .Setup(repository => repository.GetInstrumentAsync(HeldInstrumentId))
                .Returns(
                    check == ReferenceCheck.InstrumentOnCreate
                        ? NeverAnswered<Instrument?>()
                        : Task.FromResult<Instrument?>(
                            new Instrument(HeldInstrumentId, ProductId, "HELD", "Held", "Held")
                        )
                );
            instruments
                .Setup(repository => repository.GetOwnedInstrumentsOfAccountAsync(AccountId))
                .Returns(
                    check == ReferenceCheck.HoldingOnProfitLossCreate
                        ? NeverAnswered<List<OwnedInstrument>>()
                        : Task.FromResult(
                            new List<OwnedInstrument>
                            {
                                new(AccountId, HeldInstrumentId, 5, CreatedTime),
                            }
                        )
                );
            _alertRepository = new FakeAlertRepository();
            _logger = new RecordingLogger<AlertService>();
            return new AlertService(
                _alertRepository,
                balances.Object,
                instruments.Object,
                new ExistingCallLimits(),
                time,
                _logger
            );
        }

        private static Task<T> NeverAnswered<T>()
        {
            return new TaskCompletionSource<T>().Task;
        }

        private int TotalAlertCalls()
        {
            return Enum.GetValues<FakeAlertRepositoryMethod>().Sum(_alertRepository!.CallCount);
        }

        // A failed create as the real repository reports it: GrpcHelper wraps the RpcException.
        private static DbException CreateFailure(StatusCode status, string detail)
        {
            return new DbException(
                $"Db Adapter call error in \"CreateAsync\" method: {detail}",
                new RpcException(new Status(status, detail))
            );
        }

        private static CreateAlertDTO Request(
            string type,
            Guid instrumentId,
            string direction,
            decimal threshold
        )
        {
            return new CreateAlertDTO
            {
                AccountId = AccountId,
                Type = type,
                InstrumentId = instrumentId,
                Direction = direction,
                Threshold = threshold,
            };
        }

        // A valid TARGET_PRICE request with exactly the fields of the case changed.
        private static CreateAlertDTO InvalidRequest(CreateCase createCase)
        {
            CreateAlertDTO request = Request("TARGET_PRICE", HeldInstrumentId, "ABOVE", 10m);
            switch (createCase)
            {
                case CreateCase.MissingAccountId:
                    request.AccountId = null;
                    break;
                case CreateCase.MissingAccountAndInstrumentId:
                    request.AccountId = null;
                    request.InstrumentId = null;
                    break;
                case CreateCase.MissingInstrumentId:
                    request.InstrumentId = null;
                    break;
                case CreateCase.LowercaseType:
                    request.Type = "target_price";
                    break;
                case CreateCase.LowercaseDirection:
                    request.Direction = "above";
                    break;
                case CreateCase.MissingThreshold:
                    request.Threshold = null;
                    break;
                case CreateCase.ThresholdTooManyIntegerDigits:
                    request.Threshold = 10000000000m;
                    break;
                case CreateCase.ThresholdTooManyFractionalDigits:
                    request.Threshold = 0.000000001m;
                    break;
                case CreateCase.TargetPriceZeroThreshold:
                    request.Threshold = 0m;
                    break;
                case CreateCase.TargetPriceNegativeThreshold:
                    request.Threshold = -1m;
                    break;
                case CreateCase.ProfitLossUnheldInstrument:
                    request.Type = "PROFIT_LOSS";
                    request.InstrumentId = UnheldInstrumentId;
                    break;
                case CreateCase.ProfitLossZeroQuantityInstrument:
                    request.Type = "PROFIT_LOSS";
                    request.InstrumentId = ZeroQuantityInstrumentId;
                    break;
                case CreateCase.MissingThresholdUnknownAccount:
                    request.Threshold = null;
                    request.AccountId = UnknownAccountId;
                    break;
                case CreateCase.UnknownAccount:
                    request.AccountId = UnknownAccountId;
                    break;
                case CreateCase.UnknownAccountAndInstrument:
                    request.AccountId = UnknownAccountId;
                    request.InstrumentId = UnknownInstrumentId;
                    break;
                case CreateCase.UnknownInstrument:
                    request.InstrumentId = UnknownInstrumentId;
                    break;
                case CreateCase.ProfitLossUnknownInstrument:
                    request.Type = "PROFIT_LOSS";
                    request.InstrumentId = UnknownInstrumentId;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(createCase), createCase, null);
            }
            return request;
        }

        // The exception the first failing check of the case throws, and its message, which the
        // error mapping returns as the 400 or 404 body.
        private static (Type Type, string Message) ExpectedRejection(CreateCase createCase)
        {
            return createCase switch
            {
                CreateCase.MissingAccountId or CreateCase.MissingAccountAndInstrumentId => (
                    typeof(InvalidAlertException),
                    "Field accountId is required"
                ),
                CreateCase.MissingInstrumentId => (
                    typeof(InvalidAlertException),
                    "Field instrumentId is required"
                ),
                CreateCase.LowercaseType => (
                    typeof(InvalidAlertException),
                    "Field type must be TARGET_PRICE or PROFIT_LOSS"
                ),
                CreateCase.LowercaseDirection => (
                    typeof(InvalidAlertException),
                    "Field direction must be ABOVE or BELOW"
                ),
                CreateCase.MissingThreshold or CreateCase.MissingThresholdUnknownAccount => (
                    typeof(InvalidAlertException),
                    "Field threshold is required"
                ),
                CreateCase.ThresholdTooManyIntegerDigits
                or CreateCase.ThresholdTooManyFractionalDigits => (
                    typeof(InvalidAlertException),
                    "Field threshold must have at most 10 integer and 8 fractional digits"
                ),
                CreateCase.TargetPriceZeroThreshold or CreateCase.TargetPriceNegativeThreshold => (
                    typeof(InvalidAlertException),
                    "Field threshold must be greater than 0 for TARGET_PRICE alerts"
                ),
                CreateCase.ProfitLossUnheldInstrument
                or CreateCase.ProfitLossZeroQuantityInstrument => (
                    typeof(InvalidAlertException),
                    "PROFIT_LOSS alerts require a holding of the instrument"
                ),
                CreateCase.UnknownAccount or CreateCase.UnknownAccountAndInstrument => (
                    typeof(BalanceNotFoundException),
                    $"Balance for account {UnknownAccountId} not found"
                ),
                CreateCase.UnknownInstrument or CreateCase.ProfitLossUnknownInstrument => (
                    typeof(InstrumentNotFoundException),
                    $"Instrument with id {UnknownInstrumentId} doesn't exist"
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(createCase), createCase, null),
            };
        }

        // The alerts that bring a budget to its limit less shortBy, every one in the given state.
        // An account budget is filled with alerts of accountId; the store budget with alerts of
        // other accounts, MaxAlertsPerAccount at most each, so no requesting account holds any.
        private static Alert[] BudgetAlerts(
            BudgetState budget,
            Guid accountId,
            StoredState state,
            int shortBy = 0
        )
        {
            return budget switch
            {
                BudgetState.Open => [],
                BudgetState.AccountFull =>
                [
                    .. Enumerable
                        .Range(0, AlertService.MaxAlertsPerAccount - shortBy)
                        .Select(_ => StoredAlert(accountId, state)),
                ],
                BudgetState.StoreFull =>
                [
                    .. Enumerable
                        .Range(0, AlertService.MaxStoredAlerts - shortBy)
                        .Select(index => StoredAlert(StoreAccountId(index), state)),
                ],
                _ => throw new ArgumentOutOfRangeException(nameof(budget), budget, null),
            };
        }

        // The account the store fill puts its alert of this index under.
        private static Guid StoreAccountId(int index)
        {
            return new Guid(
                FormattableString.Invariant(
                    $"a3000000-0000-4000-8000-{index / AlertService.MaxAlertsPerAccount:D12}"
                )
            );
        }

        // A stored alert of the account under a fresh id: armed, disabled before any trigger, or
        // enabled with its arming triggered.
        private static Alert StoredAlert(Guid accountId, StoredState state)
        {
            Alert armed = ArmedAlert with { Id = Guid.NewGuid(), AccountId = accountId };
            return state switch
            {
                StoredState.Armed => armed,
                StoredState.Disabled => armed with { Enabled = false },
                StoredState.Triggered => armed with
                {
                    TriggeredAt = TriggerTime,
                    TriggerValue = 12.5m,
                },
                _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
            };
        }

        // AlertDTO has reference equality, so its fields are compared, as one value, with the
        // alert it must represent. Enum member names are the exact wire names.
        private static void AssertDtoRepresents(Alert expected, AlertDTO actual)
        {
            Assert.Equal(DtoView(expected), DtoView(actual));
        }

        // The fields an AlertDTO carries, for the alert it must represent, as one value whose
        // anonymous type is the one the DTO overload below builds, so the two compare by value.
        private static object DtoView(Alert alert)
        {
            return new
            {
                alert.Id,
                alert.AccountId,
                alert.InstrumentId,
                Type = alert.Type.ToString(),
                Direction = alert.Direction.ToString(),
                alert.Threshold,
                alert.Enabled,
                alert.ArmingRevision,
                alert.TriggeredAt,
                alert.TriggerValue,
                alert.Acknowledged,
                alert.CreatedAt,
            };
        }

        private static object DtoView(AlertDTO dto)
        {
            return new
            {
                dto.Id,
                dto.AccountId,
                dto.InstrumentId,
                dto.Type,
                dto.Direction,
                dto.Threshold,
                dto.Enabled,
                dto.ArmingRevision,
                dto.TriggeredAt,
                dto.TriggerValue,
                dto.Acknowledged,
                dto.CreatedAt,
            };
        }

        // The stored row with any trigger stamp the store's clock wrote during the test set aside,
        // and whether there is one. Fixture times all precede FakeAlertRepository.BaseTime, and
        // the store stamps every trigger after it, so a later trigger is told from fixture data.
        private (Alert? Row, bool StampedByStore) Stored(Guid id)
        {
            Alert? row = _alertRepository!.Get(id);
            bool stamped = row?.TriggeredAt > FakeAlertRepository.BaseTime;
            return (stamped ? row! with { TriggeredAt = null } : row, stamped);
        }

        // Every entry the service's logger recorded, at any level, one per line, each as LogLine
        // renders it, so one comparison fixes their count, levels, templates, exact key sets and
        // values, and a copy of a line at another level does not pass.
        private string Logged()
        {
            return string.Join(
                Environment.NewLine,
                _logger!.Entries.Select(entry => Render(entry.Level, entry.State))
            );
        }

        // The entry a call with this template and these named fields records: its state lists
        // the fields in template order, then {OriginalFormat}.
        private static string LogLine(
            LogLevel level,
            string template,
            params (string Name, object Value)[] fields
        )
        {
            return Render(
                level,
                fields
                    .Select(field => new KeyValuePair<string, object?>(field.Name, field.Value))
                    .Append(new KeyValuePair<string, object?>("{OriginalFormat}", template))
            );
        }

        // The level, then each state pair in order with the runtime type of its value, so a value
        // of another type with the same text does not pass.
        private static string Render(
            LogLevel level,
            IEnumerable<KeyValuePair<string, object?>> state
        )
        {
            return $"{level}: "
                + string.Join(
                    ", ",
                    state.Select(pair =>
                        FormattableString.Invariant(
                            $"{pair.Key}={pair.Value} ({pair.Value?.GetType().Name})"
                        )
                    )
                );
        }

        // The known account with a balance; three known instruments, of which the account holds
        // one with a positive quantity and one at quantity 0. The unheld instrument is held only
        // by another account, so a holding check that ignored the account would accept it.
        // A given wrap builds the alert repository the service calls over the backing store,
        // which _alertRepository keeps for seeding and inspection.
        private AlertService BuildFixtureService(
            Alert[] seeded,
            Func<FakeAlertRepository, IAlertRepository>? wrap = null
        )
        {
            return BuildService(
                [new Balance(AccountId, 1000)],
                [
                    new Instrument(HeldInstrumentId, ProductId, "HELD", "Held", "Held instrument"),
                    new Instrument(
                        ZeroQuantityInstrumentId,
                        ProductId,
                        "ZERO",
                        "Zero",
                        "Instrument held at quantity 0"
                    ),
                    new Instrument(
                        UnheldInstrumentId,
                        ProductId,
                        "UNHELD",
                        "Unheld",
                        "Instrument the account does not hold"
                    ),
                ],
                [
                    new OwnedInstrument(AccountId, HeldInstrumentId, 5, CreatedTime),
                    new OwnedInstrument(AccountId, ZeroQuantityInstrumentId, 0, CreatedTime),
                    new OwnedInstrument(OtherAccountId, UnheldInstrumentId, 7, CreatedTime),
                ],
                seeded,
                wrap
            );
        }

        private AlertService BuildService(
            Balance[] balances,
            Instrument[] instruments,
            OwnedInstrument[] owned,
            Alert[] seeded,
            Func<FakeAlertRepository, IAlertRepository>? wrap = null
        )
        {
            _balanceRepository = new FakeBalanceRepository([.. balances], []);
            _instrumentRepository = new FakeInstrumentRepository([.. instruments], [.. owned]);
            _alertRepository = new FakeAlertRepository();
            foreach (Alert alert in seeded)
            {
                _alertRepository.Seed(alert);
            }
            _logger = new RecordingLogger<AlertService>();
            return new AlertService(
                wrap is null ? _alertRepository : wrap(_alertRepository),
                _balanceRepository,
                _instrumentRepository,
                new ExistingCallLimits(),
                TimeProvider.System,
                _logger
            );
        }
    }
}
