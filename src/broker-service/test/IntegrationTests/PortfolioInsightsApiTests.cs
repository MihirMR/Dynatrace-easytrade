using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EasyTrade.BrokerService.Connectors;
using EasyTrade.BrokerService.Entities.Alerts.Repository;
using EasyTrade.BrokerService.Entities.Balances;
using EasyTrade.BrokerService.Entities.Balances.Repository;
using EasyTrade.BrokerService.Entities.Instruments;
using EasyTrade.BrokerService.Entities.Instruments.Repository;
using EasyTrade.BrokerService.Entities.Prices;
using EasyTrade.BrokerService.Entities.Prices.ServiceConnector;
using EasyTrade.BrokerService.Entities.Products.Repository;
using EasyTrade.BrokerService.Entities.Trades;
using EasyTrade.BrokerService.Entities.Trades.Repository;
using EasyTrade.BrokerService.ExceptionHandling;
using EasyTrade.BrokerService.Helpers;
using EasyTrade.BrokerService.Helpers.FeatureFlags;
using EasyTrade.BrokerService.Test.Fakes;
using Grpc.Core;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;

namespace EasyTrade.BrokerService.Test.IntegrationTests
{
    [Collection(BrokerHostCollection.Name)]
    public class PortfolioInsightsApiTests
    {
        /// <summary>The existing db-adapter read of the insights path that fails.</summary>
        public enum LegacyRead
        {
            Balance,
            Holdings,
            Trades,
        }

        /// <summary>
        /// A gated endpoint whose first db-adapter call is the existing account check.
        /// </summary>
        public enum AccountCheckedEndpoint
        {
            CreateAlert,
            ListAlerts,
            Notifications,
            Insights,
        }

        private const string InsightsPath = "v1/portfolio/insights/";
        private const string HistoryPath = "v1/portfolio/history/";
        private const string AlertsPath = "v1/alerts";

        // The gRPC method of IBalanceRepository.GetBalanceOfAccountAsync, the account check.
        private const string BalanceReadPath =
            "/easytrade.dbadapter.balance.BalanceService/GetBalanceByAccountId";
        private const string AlphaName = "Alpha";
        private const string BetaName = "Beta";
        private const decimal AccountBalance = 10000;

        // Decimal division keeps 28 significant digits, so a percent computed in another order
        // than the endpoint's may differ in its last digits.
        private const decimal PercentTolerance = 0.000000000001m;

        private static readonly Guid ProductId = Guid.NewGuid();
        private static readonly DateTimeOffset Time = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);

        // Bounds each wait for the held request's progress, so a request that never reaches its
        // account check, or never answers, fails the row instead of hanging the run.
        private static readonly TimeSpan HeldCallWait = TimeSpan.FromSeconds(10);

        [Fact]
        public async Task GetInsights_FlagDisabled_ShouldReturn403FeatureDisabled()
        {
            // Arrange: a known account holding a priced instrument, so past the gate the request
            // would answer 200 after reading the balance, holdings, instruments, trades and
            // prices; every seam records its calls.
            GateDataSeams seams = new();
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.ConfigureServices = seams.Register
            );
            seams.AnswerReadsFrom(host);
            host.Flag.SetEnabled(false);
            SeededAccount account = SeedAccount(host, (AlphaName, 10m));
            host.Prices.AddPrice(new Price(account.InstrumentIds[0], Time, 100m, 112m, 99m, 110m));

            // Act
            using HttpResponseMessage response = await GetInsightsAsync(host, account.AccountId);

            // Assert
            // The gate's exact answer: 403, application/json, {"error":"feature_disabled"}.
            await BrokerTestHost.AssertFeatureDisabledAsync(response);
            // The gate read the flag once.
            Assert.Equal(1, host.Flag.CallCount);
            // No balance, instrument, trade, product or price call ran before the 403.
            seams.VerifyNoCalls();
            // Nor any alert call.
            Assert.Equal(0, Enum.GetValues<FakeAlertRepositoryMethod>().Sum(host.Alerts.CallCount));
        }

        /// <summary>
        /// Every data seam a gated endpoint can reach besides the alert fake: the balance,
        /// instrument, trade and product repositories and the price connector, each a mock that
        /// records every call made to it. The reads the endpoints make past the gate answer as
        /// the host's seeded fakes do, so such a request finds the arranged references; any other
        /// call answers Moq's default and is recorded all the same.
        /// </summary>
        private sealed class GateDataSeams
        {
            private readonly Mock<IBalanceRepository> _balances = new();
            private readonly Mock<IInstrumentRepository> _instruments = new();
            private readonly Mock<ITradeRepository> _trades = new();
            private readonly Mock<IProductRepository> _products = new();
            private readonly Mock<IPriceServiceConnector> _prices = new();

            // For ConfigureServices, which runs after the host's own registrations, so each mock
            // replaces the fake registered for its interface.
            public void Register(IServiceCollection services)
            {
                services.AddSingleton(_balances.Object);
                services.AddSingleton(_instruments.Object);
                services.AddSingleton(_trades.Object);
                services.AddSingleton(_products.Object);
                services.AddSingleton(_prices.Object);
            }

            public void AnswerReadsFrom(BrokerTestHost host)
            {
                _balances
                    .Setup(repository => repository.GetBalanceOfAccountAsync(It.IsAny<Guid>()))
                    .Returns((Guid accountId) => host.Balances.GetBalanceOfAccountAsync(accountId));
                _instruments
                    .Setup(repository => repository.GetInstrumentAsync(It.IsAny<Guid>()))
                    .Returns(
                        (Guid instrumentId) => host.Instruments.GetInstrumentAsync(instrumentId)
                    );
                _instruments
                    .Setup(repository => repository.GetAllInstrumentsAsync())
                    .Returns(() => host.Instruments.GetAllInstrumentsAsync());
                _instruments
                    .Setup(repository =>
                        repository.GetOwnedInstrumentsOfAccountAsync(It.IsAny<Guid>())
                    )
                    .Returns(
                        (Guid accountId) =>
                            host.Instruments.GetOwnedInstrumentsOfAccountAsync(accountId)
                    );
                _trades
                    .Setup(repository =>
                        repository.GetAccountTradesAsync(
                            It.IsAny<Guid>(),
                            It.IsAny<bool>(),
                            It.IsAny<bool>()
                        )
                    )
                    .Returns(
                        (Guid accountId, bool onlyOpen, bool onlyLong) =>
                            host.Trades.GetAccountTradesAsync(accountId, onlyOpen, onlyLong)
                    );
                _prices
                    .Setup(connector => connector.GetLatestPrices())
                    .Returns(() => host.Prices.GetLatestPrices());
            }

            // No Verify precedes it, so VerifyNoOtherCalls fails on any call to a seam at all.
            public void VerifyNoCalls()
            {
                _balances.VerifyNoOtherCalls();
                _instruments.VerifyNoOtherCalls();
                _trades.VerifyNoOtherCalls();
                _products.VerifyNoOtherCalls();
                _prices.VerifyNoOtherCalls();
            }
        }

        [Fact]
        public async Task GetInsights_UnknownAccount_ShouldReturn404()
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);

            // Act
            using HttpResponseMessage response = await GetInsightsAsync(host, Guid.NewGuid());

            // Assert
            await BrokerTestHost.AssertErrorResponseAsync(response, HttpStatusCode.NotFound);
        }

        [Theory]
        [InlineData("noRows")]
        [InlineData("zeroQuantityRow")]
        public async Task GetInsights_NoHoldingsPricingUnreachable_ShouldReturnEmpty200(
            string ownedRows
        )
        {
            // Arrange
            Mock<IPriceServiceConnector> prices = UnreachablePricing();
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.PriceServiceConnectorOverride = prices.Object
            );
            host.Flag.SetEnabled(true);
            SeededAccount account = ownedRows switch
            {
                "noRows" => SeedAccount(host),
                // A zero quantity is not a holding.
                "zeroQuantityRow" => SeedAccount(host, (AlphaName, 0m)),
                _ => throw new ArgumentOutOfRangeException(nameof(ownedRows), ownedRows, null),
            };

            // Act
            using HttpResponseMessage response = await GetInsightsAsync(host, account.AccountId);
            JsonElement body = await ReadOkJsonAsync(response);

            // Assert
            Assert.Equal(0m, body.GetProperty("totalValue").GetDecimal());
            Assert.Equal(0m, body.GetProperty("totalInvested").GetDecimal());
            Assert.Equal(0m, body.GetProperty("unrealizedPnl").GetDecimal());
            Assert.Equal(0m, body.GetProperty("unrealizedPnlPercent").GetDecimal());
            JsonElement allocations = body.GetProperty("allocations");
            Assert.Equal(JsonValueKind.Array, allocations.ValueKind);
            Assert.Equal(0, allocations.GetArrayLength());
            // GetProperty throws for a missing member, so both nulls are present, not omitted.
            Assert.Equal(JsonValueKind.Null, body.GetProperty("largestPosition").ValueKind);
            Assert.Equal(JsonValueKind.Null, body.GetProperty("riskLevel").ValueKind);
            prices.Verify(p => p.GetLatestPrices(), Times.Never());
        }

        [Fact]
        public async Task GetInsights_TwoHoldings_ShouldReturnCalculatedFigures()
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            SeededAccount account = SeedAccount(host, (AlphaName, 10m), (BetaName, 5m));
            Guid alphaId = account.InstrumentIds[0];
            Guid betaId = account.InstrumentIds[1];
            // The executed buy explains all 10 Alpha units, so Alpha has no opening lot and
            // costs 10 x 100. Beta has no trades, so its 5 units are an opening lot at the latest
            // close and cost 5 x 60.
            host.Trades.Add(
                new Trade(
                    Guid.NewGuid(),
                    account.AccountId,
                    alphaId,
                    "buy",
                    10m,
                    100m,
                    Time.AddHours(-1),
                    Time.AddHours(-1),
                    true,
                    true,
                    "Instant Buy done."
                )
            );
            // Alpha has two candles at the newest timestamp; the greater close, 110, prices it.
            host.Prices.AddPrice(new Price(alphaId, Time, 100m, 112m, 99m, 105m))
                .AddPrice(new Price(alphaId, Time, 100m, 112m, 99m, 110m))
                .AddPrice(new Price(betaId, Time, 58m, 61m, 57m, 60m));

            // Act
            using HttpResponseMessage response = await GetInsightsAsync(host, account.AccountId);
            JsonElement body = await ReadOkJsonAsync(response);

            // Assert
            // Value 10 x 110 + 5 x 60 = 1400; invested 1000 + 300 = 1300.
            Assert.Equal(1400m, body.GetProperty("totalValue").GetDecimal());
            Assert.Equal(1300m, body.GetProperty("totalInvested").GetDecimal());
            Assert.Equal(100m, body.GetProperty("unrealizedPnl").GetDecimal());
            AssertWithinTolerance(
                (100m / 1300m) * 100m,
                body.GetProperty("unrealizedPnlPercent").GetDecimal()
            );

            JsonElement[] allocations = [.. body.GetProperty("allocations").EnumerateArray()];
            Assert.Equal(2, allocations.Length);
            AssertAllocation(allocations[0], alphaId, AlphaName, 10m, 1100m, 1100m / 1400m);
            AssertAllocation(allocations[1], betaId, BetaName, 5m, 300m, 300m / 1400m);
            AssertWithinTolerance(
                100m,
                allocations.Sum(allocation => allocation.GetProperty("percent").GetDecimal())
            );

            JsonElement largest = body.GetProperty("largestPosition");
            AssertAllocation(largest, alphaId, AlphaName, 10m, 1100m, 1100m / 1400m);
            // Alpha holds 78.57 % of the value, above the 50 % HIGH boundary.
            Assert.Equal("HIGH", body.GetProperty("riskLevel").GetString());
        }

        [Theory]
        [InlineData("throws")]
        [InlineData("empty")]
        public async Task GetInsights_PricingFailure_ShouldReturn503(string failure)
        {
            // Arrange
            // "empty" keeps the host's own price fake, which holds no candle.
            IPriceServiceConnector? priceOverride = failure switch
            {
                "throws" => UnreachablePricing().Object,
                "empty" => null,
                _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
            };
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.PriceServiceConnectorOverride = priceOverride
            );
            host.Flag.SetEnabled(true);
            SeededAccount account = SeedAccount(host, (AlphaName, 3m));

            // Act
            using HttpResponseMessage response = await GetInsightsAsync(host, account.AccountId);

            // Assert
            await BrokerTestHost.AssertErrorResponseAsync(
                response,
                HttpStatusCode.ServiceUnavailable
            );
        }

        [Fact]
        public async Task GetInsights_PricingTransportFailure_ShouldLogNoUpstreamOrigin()
        {
            // Arrange: the transport error names the pricing service's internal origin, as a
            // failed name lookup reports it.
            string marker = $"pricing-origin-{Guid.NewGuid():N}";
            Mock<IPriceServiceConnector> prices = new();
            prices
                .Setup(connector => connector.GetLatestPrices())
                .ThrowsAsync(
                    new HttpRequestException(
                        HttpRequestError.NameResolutionError,
                        $"Name does not resolve ({marker}:8080)",
                        new SocketException((int)SocketError.HostNotFound)
                    )
                );
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.PriceServiceConnectorOverride = prices.Object
            );
            host.Flag.SetEnabled(true);
            SeededAccount account = SeedAccount(host, (AlphaName, 3m));

            // Act
            using HttpResponseMessage response = await GetInsightsAsync(host, account.AccountId);

            // Assert: the handled 503 line keeps the error's category and types; no entry's
            // message, field or exception holds the origin.
            LogEntry handled = Assert.Single(host.Logs.ByCategory<BrokerExceptionFilter>());
            Assert.Equal(
                "Exception handled with status [503]: (PricingUnavailableException: Latest "
                    + "prices are unavailable ---> HttpRequestException: request error "
                    + "[NameResolutionError] ---> SocketException: message withheld)",
                handled.Message
            );
            AssertNoEntryContains(host.Logs, marker);
        }

        [Theory]
        [InlineData(LegacyRead.Balance, nameof(IBalanceRepository.GetBalanceOfAccountAsync))]
        [InlineData(
            LegacyRead.Holdings,
            nameof(IInstrumentRepository.GetOwnedInstrumentsOfAccountAsync)
        )]
        [InlineData(LegacyRead.Trades, nameof(ITradeRepository.GetAccountTradesAsync))]
        public async Task GetInsights_LegacyReadFails_ShouldReturn503WithoutLoggingDriverDetail(
            LegacyRead failingRead,
            string operation
        )
        {
            // Arrange: the failing read's driver diagnostic names a database login.
            string marker = $"driver-diagnostic-{Guid.NewGuid():N}";
            string diagnostic = $"login error: Login failed for user '{marker}' at db:1433";
            Mock<IBalanceRepository> balances = new();
            balances
                .Setup(repository => repository.GetBalanceOfAccountAsync(It.IsAny<Guid>()))
                .Returns(() => FailLikeDbAdapter<Balance?>(operation, diagnostic));
            Mock<IInstrumentRepository> instruments = new();
            instruments
                .Setup(repository => repository.GetOwnedInstrumentsOfAccountAsync(It.IsAny<Guid>()))
                .Returns(() => FailLikeDbAdapter<List<OwnedInstrument>>(operation, diagnostic));
            Mock<ITradeRepository> trades = new();
            trades
                .Setup(repository =>
                    repository.GetAccountTradesAsync(
                        It.IsAny<Guid>(),
                        It.IsAny<bool>(),
                        It.IsAny<bool>()
                    )
                )
                .Returns(() => FailLikeDbAdapter<List<Trade>>(operation, diagnostic));
            // The reads before the failing one succeed on the host's fakes.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.ConfigureServices = services =>
                {
                    switch (failingRead)
                    {
                        case LegacyRead.Balance:
                            services.AddSingleton(balances.Object);
                            break;
                        case LegacyRead.Holdings:
                            services.AddSingleton(instruments.Object);
                            break;
                        case LegacyRead.Trades:
                            services.AddSingleton(trades.Object);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(
                                nameof(failingRead),
                                failingRead,
                                null
                            );
                    }
                }
            );
            host.Flag.SetEnabled(true);
            SeededAccount account = SeedAccount(host, (AlphaName, 3m));

            // Act
            using HttpResponseMessage response = await GetInsightsAsync(host, account.AccountId);

            // Assert: the body and the log line name no driver detail; the line keeps the
            // failing call and its gRPC status.
            await BrokerTestHost.AssertErrorResponseAsync(
                response,
                HttpStatusCode.ServiceUnavailable
            );
            JsonElement body = await BrokerTestHost.ReadJsonAsync(response);
            Assert.Equal("Database is unavailable", body.GetProperty("message").GetString());
            LogEntry handled = Assert.Single(host.Logs.ByCategory<BrokerExceptionFilter>());
            Assert.Equal(
                "Exception handled with status [503]: (DbException: db-adapter call "
                    + $"[{operation}] failed with status [Unknown])",
                handled.Message
            );
            AssertNoEntryContains(host.Logs, marker);
        }

        // The real repositories run over a db-adapter channel that accepts every call and never
        // answers, as a paused db-adapter does, so each endpoint's first db-adapter call, the
        // existing account check, is held with no deadline of its own. Once the clock passes the
        // alert call budget, the endpoint answers the stable 503 body instead of holding the
        // request until its caller, or the reverse proxy, gives up.
        [Theory]
        [InlineData(AccountCheckedEndpoint.CreateAlert)]
        [InlineData(AccountCheckedEndpoint.ListAlerts)]
        [InlineData(AccountCheckedEndpoint.Notifications)]
        [InlineData(AccountCheckedEndpoint.Insights)]
        public async Task GatedEndpoint_DbAdapterNeverAnswers_ShouldReturn503AfterCallTimeout(
            AccountCheckedEndpoint endpoint
        )
        {
            // Arrange
            GrpcStatusHandler dbAdapter = new();
            dbAdapter.Hold();
            using FixedChannelDbAdapterConnector connector = new(dbAdapter);
            ManualTimeProvider time = new();
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.ConfigureServices = services =>
                {
                    services.AddSingleton<IDbAdapterConnector>(connector);
                    services.AddTransient<IBalanceRepository, BalanceRepository>();
                    services.AddTransient<IInstrumentRepository, InstrumentRepository>();
                    services.AddTransient<ITradeRepository, TradeRepository>();
                    services.AddTransient<IAlertRepository, AlertRepository>();
                    services.AddSingleton<TimeProvider>(time);
                }
            );
            host.Flag.SetEnabled(true);
            Task<HttpResponseMessage> responseTask = SendAccountCheckedAsync(host, endpoint);
            await dbAdapter.CallReceived.WaitAsync(HeldCallWait);
            await time.WaitForCreatedTimersAsync(1).WaitAsync(HeldCallWait);

            // Act
            time.Advance(AlertRepository.CallTimeout);
            using HttpResponseMessage response = await responseTask.WaitAsync(HeldCallWait);

            // Assert: the held account check was the only db-adapter call.
            Assert.Equal(
                (
                    HttpStatusCode.ServiceUnavailable,
                    """{"statusCode":503,"message":"Database is unavailable"}""",
                    BalanceReadPath
                ),
                (
                    response.StatusCode,
                    await response.Content.ReadAsStringAsync(),
                    string.Join(", ", dbAdapter.RequestPaths)
                )
            );
        }

        // The insights action passes the request's abort token on: a client that gives up while
        // a paused db-adapter holds the account check aborts the request, and its token ends the
        // read's wait as a cancellation, although the clock never moves, so the call budget is
        // not what ended it. The held read keeps its slot until it ends, and no later read starts.
        [Fact]
        public async Task GetInsights_ClientAborts_ShouldEndHeldReadWaitThroughRequestToken()
        {
            // Arrange
            GrpcStatusHandler dbAdapter = new();
            dbAdapter.Hold();
            using FixedChannelDbAdapterConnector connector = new(dbAdapter);
            ManualTimeProvider time = new();
            ExistingCallLimits limits = new();
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.ConfigureServices = services =>
                {
                    services.AddSingleton<IDbAdapterConnector>(connector);
                    services.AddTransient<IBalanceRepository, BalanceRepository>();
                    services.AddTransient<IInstrumentRepository, InstrumentRepository>();
                    services.AddTransient<ITradeRepository, TradeRepository>();
                    services.AddSingleton<TimeProvider>(time);
                    services.AddSingleton(limits);
                }
            );
            host.Flag.SetEnabled(true);
            using CancellationTokenSource client = new();
            Task<HttpResponseMessage> responseTask = host.Client.GetAsync(
                $"{InsightsPath}{Guid.NewGuid()}",
                client.Token
            );
            await dbAdapter.CallReceived.WaitAsync(HeldCallWait);
            int outstandingWhileHeld = limits.DbAdapterReads.Outstanding;

            // Act
            await client.CancelAsync();
            Exception? clientError = await Record.ExceptionAsync(
                () => responseTask.WaitAsync(HeldCallWait)
            );
            LogEntry handled = await host.Logs.WaitForMessageStartingWithAsync(
                "Exception handled with status [",
                HeldCallWait
            );

            // Assert: the account check was the only db-adapter call, and it is still held.
            Assert.IsAssignableFrom<OperationCanceledException>(clientError);
            Assert.Equal(
                (
                    "Exception handled with status [503]: (DbException: db-adapter call "
                        + "[GetBalanceOfAccountAsync] failed with cause [TaskCanceledException])",
                    BalanceReadPath,
                    1,
                    1,
                    0
                ),
                (
                    handled.Message,
                    string.Join(", ", dbAdapter.RequestPaths),
                    outstandingWhileHeld,
                    limits.DbAdapterReads.Outstanding,
                    limits.PriceFetches.Outstanding
                )
            );
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GetInsights_NonGuidAccount_ShouldReturn404(bool flagEnabled)
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(flagEnabled);

            // Act
            using HttpResponseMessage response = await host.Client.GetAsync(
                $"{InsightsPath}not-a-guid"
            );

            // Assert
            // The {accountId:guid} constraint matches no route, so the gate never runs.
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(0, host.Flag.CallCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GetInsights_MalformedMultipartBody_ShouldAnswerWithoutReadingForm(
            bool flagEnabled
        )
        {
            // Arrange: a known account holding 10 units priced at a close of 110.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(flagEnabled);
            SeededAccount account = SeedAccount(host, (AlphaName, 10m));
            host.Prices.AddPrice(new Price(account.InstrumentIds[0], Time, 100m, 112m, 99m, 110m));

            // Act
            using HttpResponseMessage response = await BrokerTestHost.SendMalformedMultipartAsync(
                host.Client,
                HttpMethod.Get,
                $"{InsightsPath}{account.AccountId}"
            );

            // Assert: off, the gate answers before binding. On, the route is bound without
            // reading the form, a read that would have answered the 400 problem of an unreadable
            // form, and the insights are computed.
            if (flagEnabled)
            {
                JsonElement body = await ReadOkJsonAsync(response);
                Assert.Equal(1100m, body.GetProperty("totalValue").GetDecimal());
                Assert.Equal(1, body.GetProperty("allocations").GetArrayLength());
            }
            else
            {
                await BrokerTestHost.AssertFeatureDisabledAsync(response);
            }
        }

        [Fact]
        public async Task GetPortfolioHistory_FlagDisabled_ShouldReturn200()
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(false);
            SeededAccount account = SeedAccount(host, (AlphaName, 2m));
            // Inside the route's 24 h window; earlier points fall back to this oldest candle.
            host.Prices.AddPrice(
                new Price(
                    account.InstrumentIds[0],
                    DateTimeOffset.UtcNow.AddMinutes(-30),
                    49m,
                    51m,
                    48m,
                    50m
                )
            );

            // Act
            using HttpResponseMessage response = await host.Client.GetAsync(
                $"{HistoryPath}{account.AccountId}"
            );
            JsonElement body = await ReadOkJsonAsync(response);

            // Assert
            JsonElement results = body.GetProperty("results");
            Assert.Equal(JsonValueKind.Array, results.ValueKind);
            Assert.NotEqual(0, results.GetArrayLength());
            Assert.All(
                results.EnumerateArray(),
                point => Assert.Equal(100m, point.GetProperty("totalValue").GetDecimal())
            );
            // The gate is attached to the insights action only, so history never reads the flag.
            Assert.Equal(0, host.Flag.CallCount);
        }

        [Fact]
        public async Task GetInsights_UnexpectedFailureInDevelopment_ShouldReturnGeneric500()
        {
            // Arrange: the holdings read fails with an exception no status maps, on a host that
            // installs the developer exception page as the broker image does.
            InvalidOperationException failure = new($"internal-detail-{Guid.NewGuid():N}");
            await using BrokerTestHost host = await StartDevelopmentHostAsync(failure);
            host.Flag.SetEnabled(true);
            SeededAccount account = SeedAccount(host, (AlphaName, 3m));

            // Act
            using HttpResponseMessage response = await GetInsightsAsync(host, account.AccountId);

            // Assert
            await BrokerTestHost.AssertInternalErrorAsync(response, failure);
        }

        [Fact]
        public async Task GetPortfolioHistory_UnexpectedFailureInDevelopment_ShouldStayUnhandled()
        {
            // Arrange: the same failing holdings read the history action makes too.
            InvalidOperationException failure = new($"internal-detail-{Guid.NewGuid():N}");
            await using BrokerTestHost host = await StartDevelopmentHostAsync(failure);
            SeededAccount account = SeedAccount(host, (AlphaName, 3m));

            // Act
            using HttpResponseMessage response = await host.Client.GetAsync(
                $"{HistoryPath}{account.AccountId}"
            );
            string body = await response.Content.ReadAsStringAsync();

            // Assert: the ungated endpoint leaves it unhandled, so the developer page answers
            // with the exception itself, not the feature's generic body.
            Assert.Equal(
                (HttpStatusCode.InternalServerError, "text/plain", true),
                (
                    response.StatusCode,
                    response.Content.Headers.ContentType?.MediaType,
                    body.StartsWith(
                        $"{typeof(InvalidOperationException).FullName}: {failure.Message}",
                        StringComparison.Ordinal
                    )
                )
            );
        }

        [Theory]
        [InlineData("Portfolio", "GetPortfolioInsights")]
        [InlineData("Alert", "CreateAlert")]
        [InlineData("Alert", "GetAlerts")]
        [InlineData("Alert", "GetNotifications")]
        [InlineData("Alert", "UpdateAlert")]
        [InlineData("Alert", "DeleteAlert")]
        [InlineData("Alert", "AcknowledgeAlert")]
        public async Task GatedEndpoint_ApiMetadata_ShouldDeclareFeatureDisabledJson403(
            string controller,
            string action
        )
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            IApiDescriptionGroupCollectionProvider explorer =
                host.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>();

            // Act
            ApiDescription description = Assert.Single(
                explorer.ApiDescriptionGroups.Items.SelectMany(group => group.Items),
                candidate =>
                    candidate.ActionDescriptor is ControllerActionDescriptor descriptor
                    && string.Equals(
                        descriptor.ControllerName,
                        controller,
                        StringComparison.Ordinal
                    )
                    && string.Equals(descriptor.ActionName, action, StringComparison.Ordinal)
            );
            ApiResponseType forbidden = Assert.Single(
                description.SupportedResponseTypes,
                response => response.StatusCode == (int)HttpStatusCode.Forbidden
            );

            // Assert
            // The body the gate writes, not the ProblemDetails [ApiController] infers for an
            // untyped 403, in the gate's one content type.
            Assert.Equal(typeof(FeatureDisabledResponse), forbidden.Type);
            ApiResponseFormat format = Assert.Single(forbidden.ApiResponseFormats);
            Assert.Equal("application/json", format.MediaType);
        }

        // Adds an account with a balance and, per entry, a new instrument and an owned row of it.
        private static SeededAccount SeedAccount(
            BrokerTestHost host,
            params (string Name, decimal Quantity)[] ownedRows
        )
        {
            Guid accountId = Guid.NewGuid();
            host.Balances.AddBalance(new Balance(accountId, AccountBalance));
            List<Guid> instrumentIds = [];
            foreach ((string name, decimal quantity) in ownedRows)
            {
                Guid instrumentId = Guid.NewGuid();
                host.Instruments.AddInstrument(
                    new Instrument(
                        instrumentId,
                        ProductId,
                        name.ToUpperInvariant(),
                        name,
                        $"{name} instrument"
                    )
                );
                host.Instruments.AddOwned(new OwnedInstrument(accountId, instrumentId, quantity));
                instrumentIds.Add(instrumentId);
            }
            return new SeededAccount(accountId, instrumentIds);
        }

        // A composed host in the Development environment whose holdings read, the existing call
        // the insights and history actions both make, fails with the given exception.
        private static Task<BrokerTestHost> StartDevelopmentHostAsync(Exception holdingsFailure)
        {
            Mock<IInstrumentRepository> instruments = new();
            instruments
                .Setup(repository => repository.GetOwnedInstrumentsOfAccountAsync(It.IsAny<Guid>()))
                .ThrowsAsync(holdingsFailure);
            return BrokerTestHost.StartComposedAsync(options =>
            {
                options.DevelopmentEnvironment = true;
                options.ConfigureServices = services => services.AddSingleton(instruments.Object);
            });
        }

        private static Mock<IPriceServiceConnector> UnreachablePricing()
        {
            Mock<IPriceServiceConnector> prices = new();
            prices
                .Setup(p => p.GetLatestPrices())
                .ThrowsAsync(new HttpRequestException("Simulated pricing service outage"));
            return prices;
        }

        private static Task<HttpResponseMessage> GetInsightsAsync(
            BrokerTestHost host,
            Guid accountId
        )
        {
            return host.Client.GetAsync($"{InsightsPath}{accountId}");
        }

        // Every account and instrument id is new: the held account check never lets a request
        // reach anything else.
        private static Task<HttpResponseMessage> SendAccountCheckedAsync(
            BrokerTestHost host,
            AccountCheckedEndpoint endpoint
        )
        {
            Guid accountId = Guid.NewGuid();
            return endpoint switch
            {
                AccountCheckedEndpoint.CreateAlert => BrokerTestHost.SendJsonAsync(
                    host.Client,
                    HttpMethod.Post,
                    AlertsPath,
                    $"{{\"accountId\":\"{accountId}\",\"type\":\"TARGET_PRICE\","
                        + $"\"instrumentId\":\"{Guid.NewGuid()}\",\"direction\":\"ABOVE\","
                        + "\"threshold\":100}"
                ),
                AccountCheckedEndpoint.ListAlerts => host.Client.GetAsync(
                    $"{AlertsPath}?accountId={accountId}"
                ),
                AccountCheckedEndpoint.Notifications => host.Client.GetAsync(
                    $"{AlertsPath}/notifications?accountId={accountId}&unacknowledged=true"
                ),
                AccountCheckedEndpoint.Insights => GetInsightsAsync(host, accountId),
                _ => throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint, null),
            };
        }

        // Fails as a db-adapter read fails: GrpcHelper wraps the RPC error, whose detail is the
        // driver's diagnostic, in a DbException naming the repository method.
        private static Task<T> FailLikeDbAdapter<T>(string operation, string diagnostic)
        {
            RpcException driverError = new(new Status(StatusCode.Unknown, diagnostic));
            return GrpcHelper.ExecuteAsync(() => Task.FromException<T>(driverError), operation);
        }

        // Neither the rendered message, nor any structured field, nor the exception of any entry
        // holds the text.
        private static void AssertNoEntryContains(RecordingLogSink logs, string text)
        {
            Assert.All(
                logs.Entries,
                entry =>
                {
                    Assert.DoesNotContain(text, entry.Message, StringComparison.Ordinal);
                    Assert.All(
                        entry.State,
                        pair =>
                            Assert.DoesNotContain(
                                text,
                                pair.Value?.ToString() ?? string.Empty,
                                StringComparison.Ordinal
                            )
                    );
                    AssertExceptionOmits(entry.Exception, text);
                }
            );
        }

        // A logging provider renders a logged exception through ToString(), which covers every
        // inner exception and aggregate entry. A custom message can leave a gRPC status detail
        // or debug exception out of that rendering, so each exception of the chain is also
        // searched: its message, and for an RpcException its status detail and debug exception.
        private static void AssertExceptionOmits(Exception? exception, string text)
        {
            if (exception is null)
            {
                return;
            }

            Assert.DoesNotContain(text, exception.ToString(), StringComparison.Ordinal);
            HashSet<Exception> seen = new(ReferenceEqualityComparer.Instance);
            Stack<Exception> pending = new();
            pending.Push(exception);
            while (pending.Count > 0)
            {
                Exception current = pending.Pop();
                if (!seen.Add(current))
                {
                    continue;
                }

                Assert.DoesNotContain(text, current.Message, StringComparison.Ordinal);
                if (current is RpcException rpcException)
                {
                    Assert.DoesNotContain(
                        text,
                        rpcException.Status.Detail,
                        StringComparison.Ordinal
                    );
                    if (rpcException.Status.DebugException is Exception debugException)
                    {
                        pending.Push(debugException);
                    }
                }
                if (current is AggregateException aggregate)
                {
                    foreach (Exception aggregated in aggregate.InnerExceptions)
                    {
                        pending.Push(aggregated);
                    }
                }
                else if (current.InnerException is Exception inner)
                {
                    pending.Push(inner);
                }
            }
        }

        // Parses the body first, so a wrong status reports the body it came with.
        private static async Task<JsonElement> ReadOkJsonAsync(HttpResponseMessage response)
        {
            JsonElement body = await BrokerTestHost.ReadJsonAsync(response);
            Assert.True(
                response.StatusCode == HttpStatusCode.OK,
                $"Expected 200 OK, got {(int)response.StatusCode} with body [{body.GetRawText()}]."
            );
            return body;
        }

        private static void AssertAllocation(
            JsonElement allocation,
            Guid instrumentId,
            string name,
            decimal quantity,
            decimal value,
            decimal share
        )
        {
            Assert.Equal(instrumentId, allocation.GetProperty("instrumentId").GetGuid());
            Assert.Equal(name, allocation.GetProperty("name").GetString());
            Assert.Equal(quantity, allocation.GetProperty("quantity").GetDecimal());
            Assert.Equal(value, allocation.GetProperty("value").GetDecimal());
            AssertWithinTolerance(share * 100m, allocation.GetProperty("percent").GetDecimal());
        }

        private static void AssertWithinTolerance(decimal expected, decimal actual)
        {
            Assert.True(
                Math.Abs(expected - actual) <= PercentTolerance,
                $"Expected {expected} within {PercentTolerance}, got {actual}."
            );
        }

        private sealed record SeededAccount(Guid AccountId, IReadOnlyList<Guid> InstrumentIds);
    }
}
