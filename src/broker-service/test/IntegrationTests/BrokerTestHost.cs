using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using EasyTrade.BrokerService.Connectors;
using EasyTrade.BrokerService.Entities.Alerts.Controllers;
using EasyTrade.BrokerService.Entities.Alerts.Repository;
using EasyTrade.BrokerService.Entities.Alerts.Service;
using EasyTrade.BrokerService.Entities.Balances.Repository;
using EasyTrade.BrokerService.Entities.Instruments.Repository;
using EasyTrade.BrokerService.Entities.Portfolio.Controllers;
using EasyTrade.BrokerService.Entities.Portfolio.Service;
using EasyTrade.BrokerService.Entities.Prices.ServiceConnector;
using EasyTrade.BrokerService.Entities.Products.Repository;
using EasyTrade.BrokerService.Entities.Trades.Repository;
using EasyTrade.BrokerService.Entities.Trades.Scheduler;
using EasyTrade.BrokerService.Helpers;
using EasyTrade.BrokerService.Helpers.FeatureFlags;
using EasyTrade.BrokerService.Helpers.Health;
using EasyTrade.BrokerService.Helpers.Metrics;
using EasyTrade.BrokerService.Middleware.CreditCardValidation;
using EasyTrade.BrokerService.ProblemPatterns.HighCpuUsage;
using EasyTrade.BrokerService.ProblemPatterns.OpenFeature.Providers;
using EasyTrade.BrokerService.ProblemPatterns.OpenFeature.Providers.FeatureFlagService;
using EasyTrade.BrokerService.Test.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenFeature;
using OpenFeature.Providers.Memory;

namespace EasyTrade.BrokerService.Test.IntegrationTests
{
    /// <summary>How a <see cref="BrokerTestHost"/> composes the broker.</summary>
    public enum BrokerHostMode
    {
        /// <summary>
        /// The real Portfolio Insights controllers, filters and services over in-memory fakes,
        /// with the flag read from <see cref="BrokerTestHost.Flag"/> and no hosted service, so
        /// tests drive evaluation through <see cref="BrokerTestHost.RunCycleAsync"/>.
        /// </summary>
        Composed,

        /// <summary>
        /// The shipped <c>AddBrokerServiceDependencyGroup()</c> registrations, both hosted
        /// services included, and Program.cs's middleware in its order, the problem-pattern
        /// middleware included, with the flag and pricing services served by a
        /// <see cref="StubHttpServer"/>. Only the db-adapter repositories are fakes, unless
        /// <see cref="BrokerTestHostOptions.KeepRealRepositories"/> is set.
        /// </summary>
        ProductionRegistrations,
    }

    /// <summary>Settings a test applies through the factories' <c>configure</c> callback.</summary>
    public sealed class BrokerTestHostOptions
    {
        /// <summary>
        /// The longest <see cref="CycleTimeout"/> or <see cref="StartTimeout"/> the factories
        /// accept.
        /// </summary>
        public static readonly TimeSpan MaxDeadline = TimeSpan.FromMinutes(10);

        // Far above any start or cycle the tests make, a held flag read included, which the
        // feature's 2 s deadline ends, so only a hang reaches it.
        private static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long <see cref="BrokerTestHost.RunCycleAsync"/> lets a cycle run before it cancels
        /// the cycle's token: 30 s unless set, positive and at most <see cref="MaxDeadline"/>.
        /// </summary>
        public TimeSpan CycleTimeout { get; set; } = DefaultDeadline;

        /// <summary>
        /// How long the factories let the host start before they cancel the start's token: 30 s
        /// unless set, positive and at most <see cref="MaxDeadline"/>.
        /// </summary>
        public TimeSpan StartTimeout { get; set; } = DefaultDeadline;

        /// <summary>
        /// The clock of <see cref="CycleTimeout"/> and <see cref="StartTimeout"/>, of the bounds
        /// that follow them and of the release a failed start makes; the system clock unless
        /// set. A <c>ManualTimeProvider</c> makes them expire only when the test advances it.
        /// Ordinary disposal, <see cref="BrokerTestHost.DisposeAsync"/>, stays on the system
        /// clock, so a test never hangs in its teardown. It is not registered as the host's
        /// <see cref="TimeProvider"/>.
        /// </summary>
        public TimeProvider DeadlineClock { get; set; } = TimeProvider.System;

        /// <summary>
        /// Composed mode only: registered as <see cref="IPriceServiceConnector"/> instead of
        /// <see cref="BrokerTestHost.Prices"/>, for example a mock that throws.
        /// </summary>
        public IPriceServiceConnector? PriceServiceConnectorOverride { get; set; }

        /// <summary>
        /// Production-registration mode only: keeps the gRPC repositories the composition root
        /// registers, so they dial the stub's gRPC listener, which the stub must then have.
        /// </summary>
        public bool KeepRealRepositories { get; set; }

        /// <summary>
        /// Production-registration mode only: registers the broker's health checks and maps
        /// <c>/livez</c> and <c>/readyz</c> after the controllers, as Program.cs does, so routing
        /// builds its nodes over MVC and non-MVC endpoints together. The readiness check reports
        /// the db-adapter channel; with the fake repositories its address has no listener, so the
        /// check reports Unhealthy, and its connection attempt retries until the channel of the
        /// host's <c>IDbAdapterConnector</c> is disposed.
        /// </summary>
        public bool MapHealthChecks { get; set; }

        /// <summary>
        /// Runs the host in the Development environment, as the broker image does, and installs
        /// the developer exception page first, as Program.cs does there, so an exception left
        /// unhandled is answered with its type, message and stack. Unset, the environment is
        /// Production and no developer page is installed.
        /// </summary>
        public bool DevelopmentEnvironment { get; set; }

        /// <summary>
        /// Applied after every other registration, so it can replace any of them. The host's
        /// fakes are also registered under their own concrete types, so a replacement can
        /// resolve them, for example
        /// <c>services.AddSingleton&lt;IBalanceRepository&gt;(sp =&gt;
        /// sp.GetRequiredService&lt;FakeBalanceRepository&gt;())</c>.
        /// </summary>
        public Action<IServiceCollection>? ConfigureServices { get; set; }

        /// <summary>In-memory configuration keys merged over the host's defaults.</summary>
        public Dictionary<string, string?> Configuration { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The broker on real Kestrel at a free loopback port, built for the integration tests. It
    /// is the only place in this folder that builds a <see cref="WebApplication"/>. Each host
    /// owns fresh fakes, a recording log sink and an <see cref="HttpClient"/> bound to it, and
    /// releases its port on <see cref="StopAsync"/> or <see cref="DisposeAsync"/>. Disposal of a
    /// production-registration host also restores the process-wide OpenFeature default provider
    /// of its start, which the shipped startup replaced; a composed host never touches it.
    /// </summary>
    /// <remarks>
    /// Configuration holds only in-memory keys, so neither <c>appsettings.json</c> nor a
    /// developer's environment variables reach the host. The only logging provider is a
    /// <see cref="RecordingLoggerProvider"/>; while it is enabled, ASP.NET Core hosting starts
    /// the request <c>Activity</c> that the outbound clients propagate. No
    /// <c>ActivityListener</c> is registered: one would make <see cref="HttpClient"/> start root
    /// activities outside requests and send trace headers the evaluator must not send.
    /// </remarks>
    public sealed class BrokerTestHost : IAsyncDisposable
    {
        /// <summary>The exact body of the Portfolio Insights gate's 403.</summary>
        public const string FeatureDisabledBody = "{\"error\":\"feature_disabled\"}";

        /// <summary>
        /// The exact body a Portfolio Insights endpoint answers an exception no status maps with.
        /// </summary>
        public const string InternalErrorBody =
            "{\"statusCode\":500,\"message\":\"Internal server error\"}";

        /// <summary>
        /// The Debug line <see cref="AlertEvaluationService"/> logs when the flag is off or
        /// unreadable; a copy of its private message, kept identical to it.
        /// </summary>
        public const string AlertEvaluationSkippedMessage =
            "Alert evaluation skipped: portfolio insights flag disabled or unreadable";

        /// <summary>
        /// Start of the summary line of every completed or failed evaluation cycle.
        /// </summary>
        public const string AlertCycleFinishedPrefix = "Alert evaluation cycle finished";

        // LongTradeSchedulerService prefixes both with a Unix-ms timestamp.
        private const string LongTradeFinishedText = "TradeLogic finished.";
        private const string LongTradeErrorText = "Error running tradeLogic";

        // An explicit IP, because Kestrel binds a dynamic port only for an IP address.
        private const string LoopbackUrl = "http://127.0.0.1:0";

        // DbAdapterConnector requires an address and builds its channel lazily; with the fake
        // repositories registered only the readiness check of MapHealthChecks resolves the
        // connector, and it dials this port, where nothing listens.
        private const string PlaceholderDbAdapterAddress = "127.0.0.1:1";

        // Longer than any test, so the scheduler's startup cycle is the only one a test sees.
        private const string StartupOnlyIntervalSeconds = "3600";

        private const int MaxListedEntries = 50;

        private const string CyclePastDeadline =
            "The alert evaluation cycle ended only after its deadline";
        private const string StartPastDeadline =
            "The broker host's start ended only after its deadline";

        // The host's own stop deadline, which cancels the hosted services' stop tokens; longer
        // than the 5 s a startup test allows StopAsync, so that test still detects a slow stop.
        private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(10);

        // The test client's watchdog, not a bound the broker keeps: a hung broker request fails
        // its test after 30 s instead of waiting for HttpClient's 100 s default.
        private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(30);

        // The most a start or cycle gets, once its deadline cancelled its token, to end before
        // the wait for it fails regardless; the deadline itself when that is shorter.
        private static readonly TimeSpan MaxCancellationGrace = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How long <see cref="DisposeAsync"/> lets the host stop and be disposed before it
        /// raises a <see cref="TimeoutException"/> and leaves the rest to end in the background:
        /// 15 s, longer than the 10 s <c>HostOptions.ShutdownTimeout</c> that cancels the hosted
        /// services' stop tokens, so a stop that honours its token always ends first. The
        /// release a failed start makes gets the start's own bound instead when that is shorter:
        /// its <see cref="BrokerTestHostOptions.StartTimeout"/> and as long again, at most 5 s
        /// more, so the factory's failure never waits longer on the release than on the start.
        /// </summary>
        // Declared after the two spans it adds, so they are initialized before it.
        public static readonly TimeSpan TeardownTimeout = ShutdownTimeout + MaxCancellationGrace;

        private static readonly string AlertEvaluationCategory =
            typeof(AlertEvaluationService).FullName ?? nameof(AlertEvaluationService);

        private static readonly string LongTradeSchedulerCategory =
            typeof(LongTradeSchedulerService).FullName ?? nameof(LongTradeSchedulerService);

        // Host-private OpenFeature domains, each keeping one production host's prior default
        // provider bound while it runs. A released name returns here, so there are only as many
        // as production hosts ever ran at once, and nested hosts each hold their own.
        private static readonly ConcurrentQueue<string> FreePriorProviderDomains = new();
        private static int _priorProviderDomainCount;

        private readonly RecordingLoggerProvider _loggerProvider = new();
        private readonly SwitchableFeatureFlagServiceConnector? _flag;
        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private readonly TimeSpan _cycleTimeout;
        private readonly TimeSpan _startTimeout;
        private readonly TimeProvider _deadlineClock;

        // The scope releases of cycles that outlived RunCycleAsync's bound.
        private readonly ConcurrentQueue<Task> _abandonedCycleReleases = new();
        private TaskCompletionSource? _stopCompletion;

        // Production mode only: the default provider of the start, and the private domain that
        // keeps it bound until disposal makes it the default again.
        private FeatureProvider? _priorProvider;
        private string? _priorProviderDomain;
        private int _disposed;

        private BrokerTestHost(
            BrokerHostMode mode,
            BrokerTestHostOptions options,
            StubHttpServer? stub
        )
        {
            Mode = mode;
            _cycleTimeout = options.CycleTimeout;
            _startTimeout = options.StartTimeout;
            _deadlineClock = options.DeadlineClock;
            _flag =
                mode == BrokerHostMode.Composed
                    ? new SwitchableFeatureFlagServiceConnector()
                    : null;
            _app = BuildApp(options, stub);
            _client = new HttpClient { Timeout = ClientTimeout };
        }

        public BrokerHostMode Mode { get; }

        /// <summary>Client whose base address is the host's bound address.</summary>
        public HttpClient Client => _client;

        /// <summary>
        /// The bound address with a trailing slash, for example <c>http://127.0.0.1:54321/</c>.
        /// </summary>
        public Uri BaseAddress =>
            _client.BaseAddress ?? throw new InvalidOperationException("The host has not started.");

        public IServiceProvider Services => _app.Services;

        /// <summary>
        /// Every log line of the host: categories under <c>EasyTrade</c> from Debug, the
        /// framework at the shipped levels. It stays readable after the host is disposed.
        /// </summary>
        public RecordingLogSink Logs => _loggerProvider.Sink;

        public FakeInstrumentRepository Instruments { get; } = new();

        public FakeTradeRepository Trades { get; } = new();

        public FakeBalanceRepository Balances { get; } = new();

        public FakePriceServiceConnector Prices { get; } = new();

        public FakeProductRepository Products { get; } = new();

        public FakeAlertRepository Alerts { get; } = new();

        /// <summary>
        /// The flag-service connector of a composed host, disabled at start. A
        /// production-registration host reads the flag from its <see cref="StubHttpServer"/>
        /// instead, so there this throws <see cref="InvalidOperationException"/>.
        /// </summary>
        public SwitchableFeatureFlagServiceConnector Flag =>
            _flag
            ?? throw new InvalidOperationException(
                "A production-registration host reads the flag from its StubHttpServer."
            );

        /// <summary>
        /// Starts a composed host: the controllers, <see cref="PortfolioInsightsFeatureGate"/>,
        /// the real insights, alert and evaluation services, and
        /// <see cref="PortfolioInsightsFeature"/> over a real <see cref="PluginProvider"/> on
        /// <see cref="Flag"/>, with the fakes as repositories and no hosted service.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <see cref="BrokerTestHostOptions.CycleTimeout"/> or
        /// <see cref="BrokerTestHostOptions.StartTimeout"/> is not positive or exceeds
        /// <see cref="BrokerTestHostOptions.MaxDeadline"/>.
        /// </exception>
        /// <exception cref="ArgumentNullException">
        /// <see cref="BrokerTestHostOptions.DeadlineClock"/> is null.
        /// </exception>
        /// <exception cref="TimeoutException">
        /// The start had not ended by the bound of
        /// <see cref="BrokerTestHostOptions.StartTimeout"/>, as for <see cref="RunCycleAsync"/>,
        /// or ended only after that deadline cancelled its token. The host is released first.
        /// </exception>
        /// <exception cref="AggregateException">
        /// The start failed and so did its release, which runs as <see cref="DisposeAsync"/>
        /// describes but on <see cref="BrokerTestHostOptions.DeadlineClock"/> and with the
        /// start's own bound, at most <see cref="TeardownTimeout"/>, for stopping and disposing
        /// the app: the inner exceptions are the start's failure, then the release's, such as
        /// the <see cref="TimeoutException"/> of a teardown past that bound. The factory thus
        /// waits on the start and on that stop and disposal at most twice the start's bound.
        /// </exception>
        public static async Task<BrokerTestHost> StartComposedAsync(
            Action<BrokerTestHostOptions>? configure = null
        )
        {
            BrokerTestHostOptions options = CreateOptions(configure);
            if (options.KeepRealRepositories)
            {
                throw new ArgumentException(
                    "KeepRealRepositories applies to production-registration hosts only.",
                    nameof(configure)
                );
            }
            if (options.MapHealthChecks)
            {
                throw new ArgumentException(
                    "MapHealthChecks applies to production-registration hosts only; a composed "
                        + "host registers no IDbAdapterConnector for the readiness check.",
                    nameof(configure)
                );
            }

            BrokerTestHost host = new(BrokerHostMode.Composed, options, null);
            await host.StartServerAsync();
            return host;
        }

        /// <summary>
        /// Starts a host with the shipped composition root, both hosted services included,
        /// whose flag and pricing addresses are those of <paramref name="stub"/> and whose alert
        /// interval is 3,600 s, so the startup cycle is the only one during a test.
        /// </summary>
        /// <remarks>
        /// The caller owns <paramref name="stub"/>; declaring it first with <c>await using</c>
        /// disposes the host before the stub. Start the stub with the flag answering
        /// <c>enabled: false</c>, so the startup cycle takes the deterministic skip path, and
        /// switch it on after <see cref="WaitForStartupLinesAsync"/>. The long-trade scheduler
        /// requests <c>/v1/prices/latest</c> at start and every 60 s after, so a test clears the
        /// stub's recordings after that wait and finishes well inside the 60 s.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">
        /// A deadline option is out of range, as for <see cref="StartComposedAsync"/>.
        /// </exception>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="stub"/> or <see cref="BrokerTestHostOptions.DeadlineClock"/> is null.
        /// </exception>
        /// <exception cref="TimeoutException">
        /// The start exceeded <see cref="BrokerTestHostOptions.StartTimeout"/>, as for
        /// <see cref="StartComposedAsync"/>.
        /// </exception>
        /// <exception cref="AggregateException">
        /// The start and its release both failed, as for <see cref="StartComposedAsync"/>,
        /// whose release bound and failure time this start shares.
        /// </exception>
        public static async Task<BrokerTestHost> StartProductionAsync(
            StubHttpServer stub,
            Action<BrokerTestHostOptions>? configure = null
        )
        {
            ArgumentNullException.ThrowIfNull(stub);
            BrokerTestHostOptions options = CreateOptions(configure);
            if (options.PriceServiceConnectorOverride is not null)
            {
                throw new ArgumentException(
                    "PriceServiceConnectorOverride applies to composed hosts only; a "
                        + "production-registration host prices through the stub.",
                    nameof(configure)
                );
            }

            BrokerTestHost host = new(BrokerHostMode.ProductionRegistrations, options, stub);
            await host.StartServerAsync();
            return host;
        }

        /// <summary>
        /// Runs one alert evaluation cycle with an evaluator from a new service scope, under the
        /// host's own <see cref="BrokerTestHostOptions.CycleTimeout"/> deadline.
        /// </summary>
        /// <remarks>
        /// The evaluator gets a token linked to <paramref name="cancellationToken"/> that the
        /// deadline cancels. The cycle then has as long again, at most 5 s, to end before this
        /// call fails without it; both run on <see cref="BrokerTestHostOptions.DeadlineClock"/>.
        /// The scope is disposed only once the cycle has ended, so a cycle that outlives the call
        /// never meets a disposed scope; <see cref="DisposeAsync"/> waits for it, bounded. A
        /// cancellation of <paramref name="cancellationToken"/> reaches the evaluator through the
        /// linked token and is not classified as the deadline: a cycle that ends with the caller's
        /// token cancelled returns the evaluator's result or rethrows its exception.
        /// </remarks>
        /// <exception cref="TimeoutException">
        /// The cycle had not ended by the bound, or ended, whatever its outcome, only after the
        /// deadline, not the caller, cancelled its token; a failure it ended with is the inner
        /// exception. The message lists the recorded entries.
        /// </exception>
        public async Task<AlertEvaluationResult> RunCycleAsync(
            CancellationToken cancellationToken = default
        )
        {
            AsyncServiceScope scope = Services.CreateAsyncScope();
            CancellationTokenSource? deadline = null;
            CancellationTokenSource? cycleTokenSource = null;
            // Read once: the source is disposed as soon as the cycle ends.
            CancellationToken deadlineToken = CancellationToken.None;
            Task<AlertEvaluationResult> cycle;
            try
            {
                IAlertEvaluationService evaluator =
                    scope.ServiceProvider.GetRequiredService<IAlertEvaluationService>();
                // CancelAfter has no clock parameter, so the deadline is a source of its own on
                // the deadline clock, linked with the caller's token for the evaluator.
                deadline = new CancellationTokenSource(_cycleTimeout, _deadlineClock);
                deadlineToken = deadline.Token;
                cycleTokenSource = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    deadlineToken
                );
                cycle = evaluator.RunCycleAsync(cycleTokenSource.Token);
            }
            catch
            {
                await ReleaseCycleAsync(Task.CompletedTask, scope, cycleTokenSource, deadline);
                throw;
            }

            Task release = ReleaseCycleAsync(cycle, scope, cycleTokenSource, deadline);
            TimeSpan bound = CompletionBound(_cycleTimeout);
            AlertEvaluationResult result;
            try
            {
                result = await cycle.WaitAsync(bound, _deadlineClock);
            }
            catch (TimeoutException exception) when (!cycle.IsCompleted)
            {
                _abandonedCycleReleases.Enqueue(release);
                throw DeadlineExceeded(
                    $"The alert evaluation cycle had not ended {bound.TotalSeconds} s after it "
                        + "started, so its scope stays undisposed until it does",
                    _cycleTimeout,
                    exception
                );
            }
            catch (Exception exception) when (PassedDeadline(deadlineToken, cancellationToken))
            {
                await release;
                throw DeadlineExceeded(CyclePastDeadline, _cycleTimeout, exception);
            }
            catch
            {
                await release;
                throw;
            }

            await release;
            if (PassedDeadline(deadlineToken, cancellationToken))
            {
                throw DeadlineExceeded(CyclePastDeadline, _cycleTimeout, null);
            }
            return result;
        }

        /// <summary>
        /// Resolves an evaluator in a new service scope, so several can run at once, each in
        /// its own scope. The caller disposes <paramref name="scope"/> once its cycle ended.
        /// </summary>
        public IAlertEvaluationService CreateEvaluator(out AsyncServiceScope scope)
        {
            scope = Services.CreateAsyncScope();
            try
            {
                return scope.ServiceProvider.GetRequiredService<IAlertEvaluationService>();
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Waits until both schedulers have finished their startup run: the alert evaluator's
        /// summary or flag-disabled skip line, and the long-trade scheduler's finished or error
        /// line. Production-registration hosts only.
        /// </summary>
        /// <exception cref="TimeoutException">
        /// Either line is missing after <paramref name="timeout"/>; the message lists the
        /// recorded entries.
        /// </exception>
        public async Task WaitForStartupLinesAsync(TimeSpan timeout)
        {
            if (Mode != BrokerHostMode.ProductionRegistrations)
            {
                throw new InvalidOperationException(
                    "Only a production-registration host runs the schedulers."
                );
            }

            Task<LogEntry> alertLine = Logs.WaitForAsync(
                IsAlertStartupLine,
                timeout,
                "alert evaluation summary or flag-disabled skip line"
            );
            Task<LogEntry> longTradeLine = Logs.WaitForAsync(
                IsLongTradeStartupLine,
                timeout,
                "long-trade scheduler finished or error line"
            );
            try
            {
                await Task.WhenAll(alertLine, longTradeLine);
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException(
                    $"{exception.Message} Recorded entries:{Environment.NewLine}"
                        + DescribeEntries(),
                    exception
                );
            }
        }

        /// <summary>
        /// Stops the host and its hosted services and releases its port. Every call returns
        /// the task of the first.
        /// </summary>
        public Task StopAsync()
        {
            TaskCompletionSource created = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource? existing = Interlocked.CompareExchange(
                ref _stopCompletion,
                created,
                null
            );
            if (existing is not null)
            {
                return existing.Task;
            }

            // Completes the source in every case, so the discarded task never faults.
            _ = CompleteStopAsync(created);
            return created.Task;
        }

        /// <summary>
        /// Disposes the client, stops the host unless it already stopped, disposes it and waits,
        /// bounded, for the scopes of cycles <see cref="RunCycleAsync"/> gave up on. For a
        /// production-registration host it then restores the process-wide OpenFeature default
        /// provider of its start. A second call does nothing.
        /// </summary>
        /// <remarks>
        /// Each step runs whatever the steps before it reported. Their failures are raised
        /// together at the end, one as itself and several as an
        /// <see cref="AggregateException"/>; a stop failure that an earlier
        /// <see cref="StopAsync"/> call already reported is not raised again. Stopping and
        /// disposing the host get <see cref="TeardownTimeout"/> together, on the system clock;
        /// past it, a <see cref="TimeoutException"/> joins the failures and the release goes on
        /// in the background. The restore comes last and is attempted regardless of those
        /// failures and of releases still running in the background. Production hosts whose
        /// lives overlap must be disposed in the reverse order of their starts, as nested
        /// <c>await using</c> declarations dispose them, so each restores the provider that the
        /// host started before it installed.
        /// </remarks>
        public ValueTask DisposeAsync()
        {
            return new ValueTask(ReleaseAsync(TimeProvider.System, TeardownTimeout));
        }

        // DisposeAsync's work with its bounds on clock, stopping and disposing the app within
        // teardownBound: the system clock and TeardownTimeout for a disposal; for the release a
        // failed start makes, the deadline clock, so a test that drives the start's deadline
        // drives that release's bounds too, and FailedStartTeardownBound.
        private async Task ReleaseAsync(TimeProvider clock, TimeSpan teardownBound)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            List<Exception> failures = [];
            bool stopRequested = Volatile.Read(ref _stopCompletion) is not null;
            // First, so no pooled connection keeps Kestrel's graceful shutdown waiting.
            _client.Dispose();
            // Bounded here, since the host's ShutdownTimeout only cancels the stop tokens: a
            // hosted service that ignores its token, or a disposal that hangs, outlasts it.
            Task<List<Exception>> teardown = TearDownAppAsync(stopRequested);
            try
            {
                failures.AddRange(await teardown.WaitAsync(teardownBound, clock));
            }
            catch (TimeoutException exception) when (!teardown.IsCompleted)
            {
                failures.Add(
                    new TimeoutException(
                        "The broker host had not stopped and been disposed "
                            + $"{teardownBound.TotalSeconds} s after its release began; it goes "
                            + "on releasing in the background. Recorded entries:"
                            + $"{Environment.NewLine}{DescribeEntries()}",
                        exception
                    )
                );
            }
            catch (TimeoutException)
            {
                // The teardown ended as the bound fired; it never faults, so its list is whole.
                failures.AddRange(await teardown);
            }

            // A cycle RunCycleAsync gave up on has its scope disposed only once it ends; stopping
            // and disposing the host does not mean that the cycle, or a dependency it waits on, has
            // ended. The wait for those releases has its own bound, ShutdownTimeout on clock. A
            // release still unfinished after it belongs to a cycle whose TimeoutException
            // RunCycleAsync already raised, so only a failed release joins the failures.
            Task[] abandonedReleases = [.. _abandonedCycleReleases];
            if (abandonedReleases.Length > 0)
            {
                await Task.WhenAll(abandonedReleases)
                    .WaitAsync(ShutdownTimeout, clock)
                    .ConfigureAwait(
                        ConfigureAwaitOptions.SuppressThrowing
                            | ConfigureAwaitOptions.ContinueOnCapturedContext
                    );
                foreach (Task release in abandonedReleases)
                {
                    if (release.Exception is AggregateException releaseFailure)
                    {
                        failures.AddRange(releaseFailure.InnerExceptions);
                    }
                }
            }

            // Last, so a host that stops and is disposed within its bound keeps its own provider as
            // the default until it has. It is attempted after the bounded waits whatever failures
            // they recorded, also while a timed-out teardown or an abandoned cycle may still be
            // releasing in the background. Only a restore that succeeds keeps later readers from
            // inheriting the host's provider; a failed restore is raised with the other failures.
            await RestorePriorProviderAsync(failures);

            if (failures.Count == 1)
            {
                ExceptionDispatchInfo.Throw(failures[0]);
            }
            if (failures.Count > 1)
            {
                throw new AggregateException(
                    "The broker host could not release all it held.",
                    failures
                );
            }
        }

        // Stops the host, then disposes it. It never faults: it returns the failures to raise,
        // leaving out a stop failure that an earlier StopAsync call already reported.
        private async Task<List<Exception>> TearDownAppAsync(bool stopRequested)
        {
            List<Exception> failures = [];
            try
            {
                await StopAsync();
            }
            catch (Exception exception)
            {
                if (!stopRequested)
                {
                    failures.Add(exception);
                }
            }

            try
            {
                await _app.DisposeAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
            return failures;
        }

        /// <summary>
        /// Sends <paramref name="rawJson"/> exactly as given, so a threshold travels as the
        /// literal JSON token the test wrote; <c>null</c> sends no body. Each header is added
        /// unvalidated, as a <c>traceparent</c> needs.
        /// </summary>
        /// <exception cref="ArgumentException">A header is not a request header.</exception>
        public static async Task<HttpResponseMessage> SendJsonAsync(
            HttpClient client,
            HttpMethod method,
            string path,
            string? rawJson,
            IEnumerable<KeyValuePair<string, string>>? headers = null
        )
        {
            ArgumentNullException.ThrowIfNull(client);
            ArgumentNullException.ThrowIfNull(method);
            ArgumentNullException.ThrowIfNull(path);
            using HttpRequestMessage request = new(method, path);
            if (rawJson is not null)
            {
                request.Content = new StringContent(rawJson, Encoding.UTF8, "application/json");
            }
            if (headers is not null)
            {
                foreach (KeyValuePair<string, string> header in headers)
                {
                    if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                    {
                        throw new ArgumentException(
                            $"[{header.Key}] cannot be sent as a request header.",
                            nameof(headers)
                        );
                    }
                }
            }
            return await client.SendAsync(request);
        }

        /// <summary>
        /// Sends a body in which the boundary of its Content-Type,
        /// <c>multipart/form-data; boundary=x</c>, never occurs, so every read of the request
        /// form fails on it. MVC binding answers such a failure with a 400 problem saying it
        /// failed to read the request form; any other answer from past the gate shows that the
        /// request was bound without reading the form.
        /// </summary>
        public static async Task<HttpResponseMessage> SendMalformedMultipartAsync(
            HttpClient client,
            HttpMethod method,
            string path
        )
        {
            ArgumentNullException.ThrowIfNull(client);
            ArgumentNullException.ThrowIfNull(method);
            ArgumentNullException.ThrowIfNull(path);
            StringContent content = new("this is not a multipart body");
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(
                "multipart/form-data; boundary=x"
            );
            // The request disposes its content.
            using HttpRequestMessage request = new(method, path) { Content = content };
            return await client.SendAsync(request);
        }

        /// <summary>The response body parsed as JSON, detached from its document.</summary>
        /// <exception cref="JsonException">The body is not JSON; the message holds it.</exception>
        public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
        {
            ArgumentNullException.ThrowIfNull(response);
            string body = await response.Content.ReadAsStringAsync();
            return ParseJson(response.StatusCode, body);
        }

        /// <summary>
        /// Asserts the gate's answer: 403, media type <c>application/json</c> and a body equal
        /// to <see cref="FeatureDisabledBody"/>.
        /// </summary>
        public static async Task AssertFeatureDisabledAsync(HttpResponseMessage response)
        {
            ArgumentNullException.ThrowIfNull(response);
            string body = await response.Content.ReadAsStringAsync();
            AssertStatus(response, HttpStatusCode.Forbidden, body);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(FeatureDisabledBody, body);
        }

        /// <summary>
        /// Asserts a Portfolio Insights endpoint's answer to an exception no status maps: 500,
        /// media type <c>application/json</c> and a body equal to
        /// <see cref="InternalErrorBody"/>, which names neither <paramref name="thrown"/>'s
        /// message nor its type, and holds no stack frame or source path.
        /// </summary>
        public static async Task AssertInternalErrorAsync(
            HttpResponseMessage response,
            Exception thrown
        )
        {
            ArgumentNullException.ThrowIfNull(response);
            ArgumentNullException.ThrowIfNull(thrown);
            string body = await response.Content.ReadAsStringAsync();
            AssertStatus(response, HttpStatusCode.InternalServerError, body);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(InternalErrorBody, body);
            Assert.DoesNotContain(thrown.Message, body, StringComparison.Ordinal);
            Assert.DoesNotContain(thrown.GetType().Name, body, StringComparison.Ordinal);
            Assert.DoesNotContain(" at ", body, StringComparison.Ordinal);
            Assert.DoesNotContain(".cs:line", body, StringComparison.Ordinal);
        }

        /// <summary>
        /// Asserts <paramref name="expected"/> and an <c>ErrorResponse</c> body: a
        /// <c>statusCode</c> equal to it and a non-empty <c>message</c>.
        /// </summary>
        public static async Task AssertErrorResponseAsync(
            HttpResponseMessage response,
            HttpStatusCode expected
        )
        {
            ArgumentNullException.ThrowIfNull(response);
            string body = await response.Content.ReadAsStringAsync();
            AssertStatus(response, expected, body);
            JsonElement error = ParseJson(response.StatusCode, body);
            Assert.Equal(JsonValueKind.Object, error.ValueKind);
            Assert.True(
                error.TryGetProperty("statusCode", out JsonElement statusCode)
                    && (statusCode.ValueKind == JsonValueKind.Number),
                $"No numeric statusCode in the error body [{body}]."
            );
            Assert.Equal((int)expected, statusCode.GetInt32());
            Assert.True(
                error.TryGetProperty("message", out JsonElement message)
                    && (message.ValueKind == JsonValueKind.String)
                    && !string.IsNullOrWhiteSpace(message.GetString()),
                $"No non-empty message in the error body [{body}]."
            );
        }

        private static BrokerTestHostOptions CreateOptions(Action<BrokerTestHostOptions>? configure)
        {
            BrokerTestHostOptions options = new();
            configure?.Invoke(options);
            RequireDeadline(options.CycleTimeout, nameof(BrokerTestHostOptions.CycleTimeout));
            RequireDeadline(options.StartTimeout, nameof(BrokerTestHostOptions.StartTimeout));
            ArgumentNullException.ThrowIfNull(
                options.DeadlineClock,
                nameof(BrokerTestHostOptions.DeadlineClock)
            );
            return options;
        }

        private static void RequireDeadline(TimeSpan deadline, string name)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadline, TimeSpan.Zero, name);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(
                deadline,
                BrokerTestHostOptions.MaxDeadline,
                name
            );
        }

        // How long a start or cycle may take in all: its deadline, then the grace to end.
        private static TimeSpan CompletionBound(TimeSpan deadline)
        {
            return deadline + (deadline < MaxCancellationGrace ? deadline : MaxCancellationGrace);
        }

        // How long the release a failed start makes lets the app stop and be disposed: the
        // start's own bound, at most TeardownTimeout, so the factory's failure ends within twice
        // the start's bound. A stop and disposal that would end on their own, only later than
        // that, are reported as the teardown timeout and go on in the background.
        private TimeSpan FailedStartTeardownBound()
        {
            TimeSpan startBound = CompletionBound(_startTimeout);
            return startBound < TeardownTimeout ? startBound : TeardownTimeout;
        }

        // Whether the host's deadline, rather than the caller, cancelled the work's token.
        private static bool PassedDeadline(
            CancellationToken deadlineToken,
            CancellationToken callerToken
        )
        {
            return deadlineToken.IsCancellationRequested && !callerToken.IsCancellationRequested;
        }

        private TimeoutException DeadlineExceeded(string what, TimeSpan deadline, Exception? inner)
        {
            return new TimeoutException(
                $"{what}; its {deadline.TotalSeconds} s deadline cancelled its token. Recorded "
                    + $"entries:{Environment.NewLine}{DescribeEntries()}",
                inner
            );
        }

        // Disposes a cycle's scope, token source and deadline once the cycle has ended, whatever
        // its outcome, which RunCycleAsync reads from the cycle itself. The sources are null when
        // resolving the evaluator failed before they were created.
        private static async Task ReleaseCycleAsync(
            Task cycle,
            AsyncServiceScope scope,
            CancellationTokenSource? cycleTokenSource,
            CancellationTokenSource? deadline
        )
        {
            await cycle.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing
                    | ConfigureAwaitOptions.ContinueOnCapturedContext
            );
            try
            {
                await scope.DisposeAsync();
            }
            finally
            {
                cycleTokenSource?.Dispose();
                deadline?.Dispose();
            }
        }

        // Disposes the start's deadline once the start has ended, whatever its outcome, which
        // StartAppAsync reads from the start itself; it never faults.
        private static async Task DisposeWhenEndedAsync(
            Task start,
            CancellationTokenSource deadline
        )
        {
            await start.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing
                    | ConfigureAwaitOptions.ContinueOnCapturedContext
            );
            deadline.Dispose();
        }

        private static void AssertStatus(
            HttpResponseMessage response,
            HttpStatusCode expected,
            string body
        )
        {
            Assert.True(
                response.StatusCode == expected,
                $"Expected {(int)expected} {expected}, got {(int)response.StatusCode} "
                    + $"{response.StatusCode} with body [{body}]."
            );
        }

        private static JsonElement ParseJson(HttpStatusCode status, string body)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                return document.RootElement.Clone();
            }
            catch (JsonException exception)
            {
                throw new JsonException(
                    $"The {(int)status} response body is not JSON: [{body}].",
                    exception
                );
            }
        }

        private static bool IsAlertStartupLine(LogEntry entry)
        {
            return string.Equals(entry.Category, AlertEvaluationCategory, StringComparison.Ordinal)
                && (
                    entry.Message.StartsWith(AlertCycleFinishedPrefix, StringComparison.Ordinal)
                    || string.Equals(
                        entry.Message,
                        AlertEvaluationSkippedMessage,
                        StringComparison.Ordinal
                    )
                );
        }

        private static bool IsLongTradeStartupLine(LogEntry entry)
        {
            return string.Equals(
                    entry.Category,
                    LongTradeSchedulerCategory,
                    StringComparison.Ordinal
                )
                && (
                    entry.Message.Contains(LongTradeFinishedText, StringComparison.Ordinal)
                    || entry.Message.Contains(LongTradeErrorText, StringComparison.Ordinal)
                );
        }

        private async Task StartServerAsync()
        {
            try
            {
                if (Mode == BrokerHostMode.ProductionRegistrations)
                {
                    await KeepPriorProviderAsync();
                }
                await StartAppAsync();
                // Kestrel replaces the configured port 0 with the bound port once started.
                string address =
                    _app.Urls.FirstOrDefault()
                    ?? throw new InvalidOperationException("Kestrel reported no bound address.");
                _client.BaseAddress = new Uri(address.TrimEnd('/') + "/", UriKind.Absolute);
            }
            catch (Exception startException)
            {
                try
                {
                    // Bounded on the deadline clock by the start's own bound, so a stop that hangs
                    // fails the start instead of holding it, and never for longer than the start
                    // had: a short StartTimeout keeps the whole failure short.
                    await ReleaseAsync(_deadlineClock, FailedStartTeardownBound());
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException(
                        "The broker host failed to start, and releasing it failed too.",
                        startException,
                        cleanupException
                    );
                }
                throw;
            }
        }

        // Starts the app under the StartTimeout deadline, whose token reaches the init action,
        // the hosted services and Kestrel; the wait for the start ends at the bound even if
        // something ignores that token. Both run on the deadline clock.
        private async Task StartAppAsync()
        {
            CancellationTokenSource deadline = new(_startTimeout, _deadlineClock);
            // Read once: the source is disposed as soon as the start ends.
            CancellationToken deadlineToken = deadline.Token;
            Task start;
            try
            {
                start = _app.StartAsync(deadlineToken);
            }
            catch
            {
                deadline.Dispose();
                throw;
            }

            // Never faults, so it is not awaited; a start that outlives the bound keeps the
            // source until it ends.
            _ = DisposeWhenEndedAsync(start, deadline);
            TimeSpan bound = CompletionBound(_startTimeout);
            try
            {
                await start.WaitAsync(bound, _deadlineClock);
            }
            catch (TimeoutException exception) when (!start.IsCompleted)
            {
                throw DeadlineExceeded(
                    $"The broker host had not started {bound.TotalSeconds} s after its start "
                        + "began",
                    _startTimeout,
                    exception
                );
            }
            catch (Exception exception) when (deadlineToken.IsCancellationRequested)
            {
                throw DeadlineExceeded(StartPastDeadline, _startTimeout, exception);
            }

            if (deadlineToken.IsCancellationRequested)
            {
                throw DeadlineExceeded(StartPastDeadline, _startTimeout, null);
            }
        }

        // Taken before anything of the host runs, so the release, which a failed start reaches
        // too, restores it. Binding it to a private domain keeps it in use while the shipped init
        // action replaces the default, so OpenFeature neither shuts it down nor completes its
        // event channel, and it can be made the default again and later replaced as usual.
        private async Task KeepPriorProviderAsync()
        {
            _priorProvider = Api.Instance.GetProvider();
            if (!FreePriorProviderDomains.TryDequeue(out string? domain))
            {
                domain =
                    $"{typeof(BrokerTestHost).FullName}.PriorDefault."
                    + $"{Interlocked.Increment(ref _priorProviderDomainCount)}";
            }
            // Recorded before the bind, so a bind that fails is released all the same.
            _priorProviderDomain = domain;
            await Api.Instance.SetProviderAsync(domain, _priorProvider);
        }

        // Makes the default provider of the start the default again, unless it still is, then
        // releases the private domain. OpenFeature offers no public way to remove a domain, so
        // it is rebound to an empty InMemoryProvider that no client reads, a new one each time,
        // because OpenFeature shuts down the provider a rebinding replaces once nothing else
        // holds it. With the prior provider the default again, the rebinding leaves it held only
        // as the default, and whoever replaces it next has OpenFeature shut it down as usual. A
        // failed restore keeps the domain, so the prior provider stays usable. Providers bound
        // to other domains, hooks and the evaluation context are never touched.
        private async Task RestorePriorProviderAsync(List<Exception> failures)
        {
            string? domain = _priorProviderDomain;
            FeatureProvider? prior = _priorProvider;
            if (domain is null || prior is null)
            {
                return;
            }

            try
            {
                if (!ReferenceEquals(Api.Instance.GetProvider(), prior))
                {
                    await Api.Instance.SetProviderAsync(prior);
                }
            }
            catch (Exception exception)
            {
                failures.Add(
                    new InvalidOperationException(
                        "The OpenFeature default provider of the host's start could not be "
                            + "restored.",
                        exception
                    )
                );
                return;
            }

            try
            {
                await Api.Instance.SetProviderAsync(domain, new InMemoryProvider());
                FreePriorProviderDomains.Enqueue(domain);
            }
            catch (Exception exception)
            {
                failures.Add(
                    new InvalidOperationException(
                        $"The OpenFeature domain [{domain}] that kept the host's prior provider "
                            + "could not be released.",
                        exception
                    )
                );
            }
        }

        private async Task CompleteStopAsync(TaskCompletionSource completion)
        {
            try
            {
                await _app.StopAsync();
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }

        private WebApplication BuildApp(BrokerTestHostOptions options, StubHttpServer? stub)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(
                new WebApplicationOptions
                {
                    // Set by the options, so ValidateOnBuild and developer pages never follow the
                    // machine.
                    EnvironmentName = options.DevelopmentEnvironment
                        ? Environments.Development
                        : Environments.Production,
                    ContentRootPath = AppContext.BaseDirectory,
                }
            );

            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(BuildConfiguration(options, stub));

            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(_loggerProvider);
            builder.Logging.AddFilter<RecordingLoggerProvider>("EasyTrade", LogLevel.Debug);
            // The shipped appsettings.json levels. Critical stays enabled for
            // Microsoft.AspNetCore.Hosting.Diagnostics, which is what makes hosting start the
            // request Activity, so these must never be raised above Critical.
            builder.Logging.AddFilter<RecordingLoggerProvider>(
                "Microsoft.AspNetCore",
                LogLevel.Warning
            );
            builder.Logging.AddFilter<RecordingLoggerProvider>(
                "System.Net.Http.HttpClient",
                LogLevel.Warning
            );

            builder.Services.Configure<HostOptions>(hostOptions =>
                hostOptions.ShutdownTimeout = ShutdownTimeout
            );
            // The entry assembly is the test host, so the broker's controllers are added
            // explicitly. Controllers are activated per request, so one whose services a
            // composed host lacks is harmless until it is called.
            builder
                .Services.AddControllers()
                .AddApplicationPart(typeof(PortfolioController).Assembly);

            if (Mode == BrokerHostMode.Composed)
            {
                AddComposedServices(builder.Services, options);
            }
            else
            {
                AddProductionServices(builder.Services, options);
            }
            options.ConfigureServices?.Invoke(builder.Services);

            WebApplication app = builder.Build();
            // Program.cs's first middleware, installed under the same condition in both modes.
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            if (Mode == BrokerHostMode.ProductionRegistrations)
            {
                // Program.cs's middleware, in its order. As there, the automatic routing runs
                // before all of it, so a request meets the problem-pattern middleware, which read
                // their own flags from the stub's flag service, after the route is matched.
                app.UseHttpsRedirection();
                app.UseAuthorization();
                app.UseMiddleware<HighCpuUsageMiddleware>();
                app.UseMiddleware<CreditCardValidationMiddleware>();
            }
            // In composed mode no middleware but a Development host's developer page. The tests
            // reach the controllers, and with MapHealthChecks the health endpoints too, mapped
            // after them as Program.cs maps them.
            app.MapControllers();
            if (options.MapHealthChecks)
            {
                app.MapBrokerServiceHealthChecks();
            }
            app.Urls.Add(LoopbackUrl);
            return app;
        }

        private static Dictionary<string, string?> BuildConfiguration(
            BrokerTestHostOptions options,
            StubHttpServer? stub
        )
        {
            Dictionary<string, string?> values = new(StringComparer.OrdinalIgnoreCase);
            if (stub is not null)
            {
                // The connectors append "/v1/" and "/" themselves, so no trailing slash.
                values[Constants.FeatureFlagServiceAddress] =
                    stub.FeatureFlagServiceAddress.TrimEnd('/');
                values[Constants.PricingServiceAddress] = stub.PricingServiceAddress.TrimEnd('/');
                values[Constants.AlertEvaluationIntervalSeconds] = StartupOnlyIntervalSeconds;
                values[Constants.DbAdapterAddress] = options.KeepRealRepositories
                    ? stub.GrpcAddress
                    : PlaceholderDbAdapterAddress;
            }
            foreach (KeyValuePair<string, string?> pair in options.Configuration)
            {
                values[pair.Key] = pair.Value;
            }

            if (stub is not null && values.GetValueOrDefault(Constants.DbAdapterAddress) is null)
            {
                throw new ArgumentException(
                    "KeepRealRepositories needs a DB_ADAPTER_ADDRESS: start the StubHttpServer "
                        + "with its gRPC listener.",
                    nameof(options)
                );
            }
            return values;
        }

        private void AddComposedServices(IServiceCollection services, BrokerTestHostOptions options)
        {
            AddFakeInstances(services);
            AddFakeRepositories(services);
            services.AddSingleton<IPriceServiceConnector>(
                options.PriceServiceConnectorOverride ?? Prices
            );
            services.AddSingleton(Flag);
            services.AddSingleton<IFeatureFlagServiceConnector>(Flag);
            // The real provider over the switchable connector, so every flag read crosses the
            // same token-forwarding path as in production.
            services.AddSingleton<FeatureProvider, PluginProvider>();
            services.AddSingleton<IPortfolioInsightsFeature, PortfolioInsightsFeature>();
            services.AddTransient<PortfolioInsightsFeatureGate>();
            services.AddSingleton<PortfolioInsightsMetrics>();
            services.AddTransient<IPortfolioService, PortfolioService>();
            services.AddTransient<IPortfolioInsightsService, PortfolioInsightsService>();
            services.AddTransient<IAlertService, AlertService>();
            services.AddTransient<IAlertEvaluationService, AlertEvaluationService>();
            // As the composition root registers it; ConfigureServices may swap in a test clock.
            services.TryAddSingleton(TimeProvider.System);
            // One per host, as the composition root registers it, so slots a test leaves held
            // end with its host; ConfigureServices may swap in limits of its own.
            services.TryAddSingleton<ExistingCallLimits>();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<
                    MatcherPolicy,
                    AlertController.NotificationsMatcherPolicy
                >()
            );
            services.TryAddEnumerable(
                ServiceDescriptor.Transient<
                    IConfigureOptions<MvcOptions>,
                    AlertController.AlertBodyInputFormatterSetup
                >()
            );
        }

        // Program.cs's registrations without CORS and console logger, and without health checks
        // unless MapHealthChecks is set, so the shipped composition root, both hosted services
        // and the middleware BuildApp adds run as they do in production.
        private void AddProductionServices(
            IServiceCollection services,
            BrokerTestHostOptions options
        )
        {
            services.AddSingleton<IDbAdapterConnector, DbAdapterConnector>();
            if (options.MapHealthChecks)
            {
                services.AddBrokerServiceHealthChecks();
            }
            services.AddMemoryCache();
            services.AddBrokerServiceDependencyGroup();
            services.AddTransient<HighCpuUsageMiddleware>();
            services.AddHttpClient();
            AddFakeInstances(services);
            if (!options.KeepRealRepositories)
            {
                // Registered after the composition root, so these win.
                AddFakeRepositories(services);
            }
        }

        private void AddFakeInstances(IServiceCollection services)
        {
            services.AddSingleton(Instruments);
            services.AddSingleton(Trades);
            services.AddSingleton(Balances);
            services.AddSingleton(Prices);
            services.AddSingleton(Products);
            services.AddSingleton(Alerts);
        }

        private void AddFakeRepositories(IServiceCollection services)
        {
            services.AddSingleton<IInstrumentRepository>(Instruments);
            services.AddSingleton<ITradeRepository>(Trades);
            services.AddSingleton<IBalanceRepository>(Balances);
            services.AddSingleton<IProductRepository>(Products);
            services.AddSingleton<IAlertRepository>(Alerts);
        }

        private string DescribeEntries()
        {
            IReadOnlyList<LogEntry> entries = Logs.Entries;
            if (entries.Count == 0)
            {
                return "(none)";
            }

            IEnumerable<string> lines = entries
                .TakeLast(MaxListedEntries)
                .Select(entry => $"[{entry.Level}] {entry.Category}: {entry.Message}");
            string header =
                entries.Count > MaxListedEntries
                    ? $"(last {MaxListedEntries} of {entries.Count}){Environment.NewLine}"
                    : string.Empty;
            return header + string.Join(Environment.NewLine, lines);
        }
    }
}
