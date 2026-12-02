using System.Net;
using EasyTrade.BrokerService.Connectors;
using EasyTrade.BrokerService.Entities.Alerts.Controllers;
using EasyTrade.BrokerService.Entities.Alerts.Repository;
using EasyTrade.BrokerService.Entities.Alerts.Scheduler;
using EasyTrade.BrokerService.Entities.Alerts.Service;
using EasyTrade.BrokerService.Entities.Balances.Service;
using EasyTrade.BrokerService.Entities.Instruments.Service;
using EasyTrade.BrokerService.Entities.Portfolio.Service;
using EasyTrade.BrokerService.Entities.Trades.Scheduler;
using EasyTrade.BrokerService.Entities.Trades.Service;
using EasyTrade.BrokerService.Helpers;
using EasyTrade.BrokerService.Helpers.FeatureFlags;
using EasyTrade.BrokerService.Helpers.Metrics;
using EasyTrade.BrokerService.ProblemPatterns.OpenFeature;
using EasyTrade.BrokerService.ProblemPatterns.OpenFeature.Providers;
using EasyTrade.BrokerService.Test.Fakes;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenFeature;
using OpenFeature.Model;

namespace EasyTrade.BrokerService.Test.IntegrationTests
{
    /// <summary>
    /// The shipped composition root, <c>AddBrokerServiceDependencyGroup()</c>, as the broker
    /// process builds it: what it registers for Portfolio Insights, the lifetimes it gives them,
    /// that the existing registrations stay in place, that the host starts and skips its startup
    /// evaluation cycle while the flag service refuses connections, and that the health endpoints
    /// Program.cs maps after the controllers answer while the alert routes keep their answers.
    /// Over a plain service collection, it also keeps a clock registered before it, the feature
    /// reads the flag through whichever FeatureProvider is registered, and the alert body
    /// formatter binds over the application's JSON options, ahead of MVC's own formatter. It also
    /// holds the test host's own guarantees: disposal restores the process-wide OpenFeature
    /// providers that its production start found, and its start, its cycles and a failed start's
    /// release are bounded by their deadlines.
    /// </summary>
    [Collection(BrokerHostCollection.Name)]
    public class BrokerRegistrationTests
    {
        private const string AnsweredFlagId = "broker-host-answered-flag";

        // A domain the tests bind a provider to, standing for bindings the host must not touch.
        private const string NamedDomain = "broker-host-tests-named-domain";

        // The starts of the host's deadline messages: a wait its bound ended, and work that
        // ended only after the deadline cancelled its token.
        private const string CycleHeldStart = "The alert evaluation cycle had not ended";
        private const string CyclePastStart =
            "The alert evaluation cycle ended only after its deadline";
        private const string StartHeldStart = "The broker host had not started";
        private const string StartPastStart =
            "The broker host's start ended only after its deadline";
        private const string TeardownHeldStart = "The broker host had not stopped";

        // Bounds the schedulers' startup run, far inside the 3,600 s interval the host sets, so
        // the startup cycle is the only alert evaluation cycle a test can see.
        private static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(10);

        // How long both hosted services may take to stop.
        private static readonly TimeSpan StopDeadline = TimeSpan.FromSeconds(5);

        // The deadline of the bound tests, kept on a ManualTimeProvider they advance, so none of
        // them waits for it; the host's bound adds as much again.
        private static readonly TimeSpan ShortDeadline = TimeSpan.FromSeconds(1);

        // A real-time watchdog over waits the tests drive, far beyond anything they take, so only
        // a host that never ends its own wait meets it, and that TimeoutException carries none
        // of the host's messages.
        private static readonly TimeSpan AssertionLimit = TimeSpan.FromSeconds(20);

        [Fact]
        public async Task AddBrokerServiceDependencyGroup_NewServices_ShouldResolve()
        {
            // Arrange
            // The stub starts with the flag off, as BrokerTestHost asks, so the startup cycle
            // takes its skip path; the flag reads below switch it on, then off again.
            await using StubHttpServer stub = await StubHttpServer.StartAsync(
                enableGrpcListener: true
            );
            stub.SetFlagEnabled(false);
            // The real gRPC repositories stay registered, so the resolutions below see the
            // composition root's own AlertRepository rather than the host's fake.
            await using BrokerTestHost host = await BrokerTestHost.StartProductionAsync(
                stub,
                options => options.KeepRealRepositories = true
            );
            await host.WaitForStartupLinesAsync(StartupWait);
            stub.ClearRecordings();
            IServiceProvider root = host.Services;

            // Act
            await using AsyncServiceScope scope = root.CreateAsyncScope();
            await using AsyncServiceScope otherScope = root.CreateAsyncScope();
            IServiceProvider services = scope.ServiceProvider;
            IServiceProvider otherServices = otherScope.ServiceProvider;

            IPortfolioInsightsFeature feature =
                services.GetRequiredService<IPortfolioInsightsFeature>();
            PortfolioInsightsMetrics? metrics = services.GetService<PortfolioInsightsMetrics>();
            ExistingCallLimits? callLimits = services.GetService<ExistingCallLimits>();
            PortfolioInsightsFeatureGate? gate =
                services.GetService<PortfolioInsightsFeatureGate>();
            FeatureProvider? featureProvider = services.GetService<FeatureProvider>();
            IHostedService[] hostedServices = root.GetServices<IHostedService>().ToArray();
            MatcherPolicy[] matcherPolicies = root.GetServices<MatcherPolicy>().ToArray();

            stub.SetFlagEnabled(true);
            bool enabledRead = await feature.IsEnabledAsync(CancellationToken.None);
            StubRecordedRequest[] readsAfterEnabled = FlagReads(stub);
            stub.SetFlagEnabled(false);
            bool disabledRead = await feature.IsEnabledAsync(CancellationToken.None);
            StubRecordedRequest[] readsAfterDisabled = FlagReads(stub);

            // Assert
            // The Portfolio Insights registrations, each with its planned implementation; the
            // four transients give a new instance on every resolution.
            AssertTransient<IAlertRepository, AlertRepository>(services);
            AssertTransient<IPortfolioInsightsService, PortfolioInsightsService>(services);
            AssertTransient<IAlertService, AlertService>(services);
            AssertTransient<IAlertEvaluationService, AlertEvaluationService>(services);
            Assert.IsType<PortfolioInsightsFeature>(feature);
            Assert.NotNull(gate);
            Assert.NotNull(metrics);
            Assert.NotNull(callLimits);

            // Singletons are shared across scopes; the gate is created per resolution. The call
            // limits must be one instance, or each scope's requests would get pools of their own
            // and the cap would bound nothing.
            Assert.Same(feature, otherServices.GetService<IPortfolioInsightsFeature>());
            Assert.Same(metrics, otherServices.GetService<PortfolioInsightsMetrics>());
            Assert.Same(callLimits, otherServices.GetService<ExistingCallLimits>());
            Assert.Same(callLimits, root.GetService<ExistingCallLimits>());
            Assert.NotSame(gate, services.GetService<PortfolioInsightsFeatureGate>());

            // Routing takes the gate's decision through one shared matcher policy.
            PortfolioInsightsFeatureMatcherPolicy routingPolicy = Assert.Single(
                root.GetServices<MatcherPolicy>().OfType<PortfolioInsightsFeatureMatcherPolicy>()
            );
            Assert.Same(
                routingPolicy,
                Assert.Single(
                    otherServices
                        .GetServices<MatcherPolicy>()
                        .OfType<PortfolioInsightsFeatureMatcherPolicy>()
                )
            );

            // Both periodic jobs run as hosted services.
            Assert.Contains(hostedServices, service => service is LongTradeSchedulerService);
            Assert.Contains(hostedServices, service => service is AlertEvaluationSchedulerService);

            // Routing holds the notifications-literal policy once, beside the framework's own, as
            // one shared instance.
            AlertController.NotificationsMatcherPolicy notificationsPolicy = Assert.Single(
                matcherPolicies.OfType<AlertController.NotificationsMatcherPolicy>()
            );
            Assert.Same(
                notificationsPolicy,
                Assert.Single(
                    otherServices
                        .GetServices<MatcherPolicy>()
                        .OfType<AlertController.NotificationsMatcherPolicy>()
                )
            );

            // MVC tries the budgeted alert body formatter first, once. It binds over the shared
            // JSON options, which keep the framework's duplicate handling for every other body.
            MvcOptions mvcOptions = root.GetRequiredService<IOptions<MvcOptions>>().Value;
            AlertController.AlertBodyInputFormatter alertBodies =
                Assert.IsType<AlertController.AlertBodyInputFormatter>(
                    mvcOptions.InputFormatters[0]
                );
            Assert.Single(
                mvcOptions.InputFormatters.OfType<AlertController.AlertBodyInputFormatter>()
            );
            JsonOptions sharedJson = root.GetRequiredService<IOptions<JsonOptions>>().Value;
            Assert.Same(sharedJson.JsonSerializerOptions, alertBodies.SerializerOptions);
            Assert.True(sharedJson.JsonSerializerOptions.AllowDuplicateProperties);

            // The OpenFeature provider is the one PluginProvider singleton.
            Assert.IsType<PluginProvider>(featureProvider);
            Assert.Same(featureProvider, otherServices.GetService<FeatureProvider>());
            Assert.Same(featureProvider, root.GetService<FeatureProvider>());

            // The feature reads that provider's flag-service request afresh on every call.
            Assert.True(enabledRead);
            StubRecordedRequest enabledRequest = Assert.Single(readsAfterEnabled);
            Assert.Equal(HttpMethod.Get.Method, enabledRequest.Method);
            Assert.False(disabledRead);
            Assert.Equal(2, readsAfterDisabled.Length);
            Assert.All(
                readsAfterDisabled,
                request => Assert.Equal(HttpMethod.Get.Method, request.Method)
            );

            // The registrations the existing trading flows and problem patterns rely on.
            Assert.NotNull(services.GetService<IPortfolioService>());
            Assert.NotNull(services.GetService<ITradeService>());
            Assert.NotNull(services.GetService<ILongTradeService>());
            Assert.NotNull(services.GetService<IBalanceService>());
            Assert.NotNull(services.GetService<IInstrumentService>());
            Assert.NotNull(services.GetService<IPluginManager>());
        }

        [Fact]
        public async Task StartHost_FlagServiceRefused_ShouldStartAndSkipStartupCycle()
        {
            // Arrange
            await using StubHttpServer stub = await StubHttpServer.StartAsync();
            await stub.SetModeAsync(StubRoute.Flag, StubMode.Refuse);
            stub.SetLatestPrices([]);

            // Act
            await using BrokerTestHost host = await BrokerTestHost.StartProductionAsync(stub);
            LogEntry skipLine = await host.Logs.WaitForAsync(IsEvaluationSkipLine, StartupWait);
            Exception? stopFailure = await Record.ExceptionAsync(
                () => host.StopAsync().WaitAsync(StopDeadline)
            );

            // Assert
            Assert.Equal(LogLevel.Debug, skipLine.Level);
            // Refused connections reach nothing, so the skip follows a failed read.
            Assert.Equal(0, stub.Count(StubHttpServer.FlagPath));
            Assert.Equal(0, host.Alerts.ListCallCount);
            Assert.Empty(
                host.Logs.WithMessageStartingWith(BrokerTestHost.AlertCycleFinishedPrefix)
            );
            Assert.Null(stopFailure);
        }

        [Fact]
        public async Task HealthEndpoints_BesideControllers_ShouldAnswerAndKeepAlertRouting()
        {
            // Arrange
            // The health endpoints are mapped after the controllers, as Program.cs maps them, so
            // routing builds its nodes over MVC and non-MVC endpoints together. The flag is off,
            // so the startup cycle takes its skip path and the gate answers a routed request.
            await using StubHttpServer stub = await StubHttpServer.StartAsync();
            stub.SetFlagEnabled(false);
            await using BrokerTestHost host = await BrokerTestHost.StartProductionAsync(
                stub,
                options => options.MapHealthChecks = true
            );
            // Disposed first: the readiness check starts connecting it to the placeholder
            // db-adapter address, where nothing listens, and only disposal ends those attempts.
            using GrpcChannel dbAdapterChannel = host
                .Services.GetRequiredService<IDbAdapterConnector>()
                .GetChannel();
            await host.WaitForStartupLinesAsync(StartupWait);
            stub.ClearRecordings();

            // Act
            using HttpResponseMessage liveness = await host.Client.GetAsync("livez");
            using HttpResponseMessage readiness = await host.Client.GetAsync("readyz");
            using HttpResponseMessage patched = await BrokerTestHost.SendJsonAsync(
                host.Client,
                HttpMethod.Patch,
                "v1/alerts/notifications",
                """{"enabled":true}"""
            );
            int flagReadsBeforeGet = stub.Count(StubHttpServer.FlagPath);
            using HttpResponseMessage notifications = await host.Client.GetAsync(
                $"v1/alerts/notifications?accountId={Guid.NewGuid()}"
            );

            // Assert
            // Liveness runs no check. Readiness runs the db-adapter check, whose channel is not
            // ready, so it answers with the Unhealthy status instead of failing.
            await AssertHealthAnswerAsync(liveness, HttpStatusCode.OK, "OK");
            await AssertHealthAnswerAsync(
                readiness,
                HttpStatusCode.ServiceUnavailable,
                "Service Unavailable"
            );
            // The notifications literal still sends PATCH to routing's 404 without an Allow
            // header, so the gate reads no flag, and GET to the action, whose gate answers.
            Assert.Equal(HttpStatusCode.NotFound, patched.StatusCode);
            Assert.Empty(patched.Content.Headers.Allow);
            Assert.Equal(0, flagReadsBeforeGet);
            await BrokerTestHost.AssertFeatureDisabledAsync(notifications);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AddBrokerServiceDependencyGroup_TimeProvider_ShouldKeepExplicitOverride(
            bool registeredFirst
        )
        {
            // Arrange
            // A plain collection, because the host's own overrides are registered after the
            // composition root and would win whatever the root registers.
            ServiceCollection services = new();
            TimeProvider expected = registeredFirst
                ? new ManualTimeProvider()
                : TimeProvider.System;
            if (registeredFirst)
            {
                services.AddSingleton(expected);
            }

            // Act
            services.AddBrokerServiceDependencyGroup();
            using ServiceProvider provider = services.BuildServiceProvider();
            TimeProvider resolved = provider.GetRequiredService<TimeProvider>();

            // Assert
            // A clock registered first is kept; otherwise the system clock is the only one.
            Assert.Same(expected, resolved);
            Assert.Single(services, descriptor => descriptor.ServiceType == typeof(TimeProvider));
        }

        [Fact]
        public async Task AddBrokerServiceDependencyGroup_SubstitutedProvider_ShouldReadThroughIt()
        {
            // Arrange
            // No flag-service address is registered, so a feature that built its own provider
            // over the flag connector could not read the flag: only a read through the
            // registered FeatureProvider singleton answers enabled.
            ServiceCollection services = new();
            services.AddLogging();
            services.AddBrokerServiceDependencyGroup();
            RecordingFeatureProvider substitute = new();
            services.Replace(ServiceDescriptor.Singleton<FeatureProvider>(substitute));
            await using ServiceProvider provider = services.BuildServiceProvider();
            IPortfolioInsightsFeature feature =
                provider.GetRequiredService<IPortfolioInsightsFeature>();

            // Act
            bool enabled = await feature.IsEnabledAsync(CancellationToken.None);

            // Assert
            Assert.True(enabled);
            string resolvedKey = Assert.Single(substitute.ResolvedKeys);
            Assert.Equal(Constants.PortfolioInsightsEnabled, resolvedKey);
        }

        [Fact]
        public void AddBrokerServiceDependencyGroup_JsonOptions_ShouldBindAlertBodiesOverThem()
        {
            // Arrange: the application's JSON configuration sets a depth the alert body
            // formatter must read with, as MVC's own formatter does.
            ServiceCollection services = new();
            services.AddLogging();
            services
                .AddControllers()
                .AddJsonOptions(options => options.JsonSerializerOptions.MaxDepth = 7);
            services.AddBrokerServiceDependencyGroup();
            using ServiceProvider provider = services.BuildServiceProvider();

            // Act
            MvcOptions mvcOptions = provider.GetRequiredService<IOptions<MvcOptions>>().Value;
            JsonOptions shared = provider.GetRequiredService<IOptions<JsonOptions>>().Value;
            AlertController.AlertBodyInputFormatterSetup setup = new(
                Options.Create(shared),
                NullLogger<SystemTextJsonInputFormatter>.Instance
            );
            ArgumentNullException nullOptions = Assert.Throws<ArgumentNullException>(
                () => setup.Configure(null!)
            );

            // Assert
            AlertController.AlertBodyInputFormatter alertBodies =
                Assert.IsType<AlertController.AlertBodyInputFormatter>(
                    mvcOptions.InputFormatters[0]
                );
            Assert.Single(
                mvcOptions.InputFormatters.OfType<AlertController.AlertBodyInputFormatter>()
            );
            Assert.Same(shared.JsonSerializerOptions, alertBodies.SerializerOptions);
            Assert.Equal(7, alertBodies.SerializerOptions.MaxDepth);
            // MVC's own formatter still reads every other body, over the same options, which
            // keep the framework's duplicate handling.
            SystemTextJsonInputFormatter general = Assert.Single(
                mvcOptions.InputFormatters.OfType<SystemTextJsonInputFormatter>(),
                formatter => formatter is not AlertController.AlertBodyInputFormatter
            );
            Assert.Same(shared.JsonSerializerOptions, general.SerializerOptions);
            Assert.True(shared.JsonSerializerOptions.AllowDuplicateProperties);
            Assert.Equal("options", nullOptions.ParamName);
        }

        // The cases below cover the test host's own guarantees: what production startup changes
        // in the process is undone on disposal, and nothing else of the process is touched.

        [Fact]
        public async Task DisposeHost_AfterProductionStart_ShouldRestorePriorOpenFeatureProviders()
        {
            // Arrange
            (PluginProvider earlier, PluginProvider named) = await InstallPriorProvidersAsync();
            await using StubHttpServer stub = await StubHttpServer.StartAsync();
            stub.SetFlagEnabled(false);
            FeatureProvider whileRunning;
            FeatureProvider? registered;
            bool namedWhileRunning;

            // Act
            await using (BrokerTestHost host = await BrokerTestHost.StartProductionAsync(stub))
            {
                await host.WaitForStartupLinesAsync(StartupWait);
                whileRunning = Api.Instance.GetProvider();
                registered = host.Services.GetService<FeatureProvider>();
                namedWhileRunning = await AnswersAsync(Api.Instance.GetClient(NamedDomain));
            }
            ProvidersAfterRelease after = await ReadProvidersAfterReleaseAsync();

            // Assert
            // While the host runs, the shipped init action has made its provider the default,
            // and the binding the test made under its own domain keeps answering.
            Assert.IsType<PluginProvider>(registered);
            Assert.Same(registered, whileRunning);
            Assert.True(namedWhileRunning);
            AssertPriorProvidersRestored(after, earlier, named);
        }

        [Fact]
        public async Task StartHost_StartupFails_ShouldRestorePriorOpenFeatureProviders()
        {
            // Arrange
            (PluginProvider earlier, PluginProvider named) = await InstallPriorProvidersAsync();
            await using StubHttpServer stub = await StubHttpServer.StartAsync();
            stub.SetFlagEnabled(false);
            // Registered after the composition root, so it starts after the init action that
            // installs the host's provider, and fails the start there.
            FailingStartService failing = new();

            // Act
            Exception? startFailure = await Record.ExceptionAsync(
                () =>
                    BrokerTestHost.StartProductionAsync(
                        stub,
                        options =>
                            options.ConfigureServices = services =>
                                services.AddHostedService(_ => failing)
                    )
            );
            ProvidersAfterRelease after = await ReadProvidersAfterReleaseAsync();

            // Assert
            InvalidOperationException failure = Assert.IsType<InvalidOperationException>(
                startFailure
            );
            Assert.Equal(FailingStartService.FailureMessage, failure.Message);
            // The host had installed its own provider, one the test did not create, before its
            // start failed, and the test's domain binding answered then.
            Assert.IsType<PluginProvider>(failing.ProviderAtStart);
            Assert.NotSame(earlier, failing.ProviderAtStart);
            Assert.NotSame(named, failing.ProviderAtStart);
            Assert.True(failing.NamedAnswerAtStart);
            AssertPriorProvidersRestored(after, earlier, named);
        }

        [Fact]
        public async Task DisposeHosts_NestedProductionStarts_ShouldRestoreEachPriorProvider()
        {
            // Arrange
            (PluginProvider earlier, PluginProvider named) = await InstallPriorProvidersAsync();
            await using StubHttpServer stub = await StubHttpServer.StartAsync();
            stub.SetFlagEnabled(false);
            FeatureProvider? outerRegistered;
            FeatureProvider? innerRegistered;
            FeatureProvider whileInnerRuns;
            FeatureProvider afterInner;

            // Act
            // Nested declarations dispose the inner host first, the order the host requires.
            await using (BrokerTestHost outer = await BrokerTestHost.StartProductionAsync(stub))
            {
                await outer.WaitForStartupLinesAsync(StartupWait);
                outerRegistered = outer.Services.GetService<FeatureProvider>();
                await using (BrokerTestHost inner = await BrokerTestHost.StartProductionAsync(stub))
                {
                    await inner.WaitForStartupLinesAsync(StartupWait);
                    innerRegistered = inner.Services.GetService<FeatureProvider>();
                    whileInnerRuns = Api.Instance.GetProvider();
                }
                afterInner = Api.Instance.GetProvider();
            }
            ProvidersAfterRelease after = await ReadProvidersAfterReleaseAsync();

            // Assert
            // Each host's start made its own provider the default, and each disposal made the
            // default of that start current again: the outer host's, then the test's.
            Assert.IsType<PluginProvider>(outerRegistered);
            Assert.IsType<PluginProvider>(innerRegistered);
            Assert.NotSame(outerRegistered, innerRegistered);
            Assert.Same(innerRegistered, whileInnerRuns);
            Assert.Same(outerRegistered, afterInner);
            AssertPriorProvidersRestored(after, earlier, named);
        }

        // The host bounds its own start, cycles and a failed start's release, so a hang fails the
        // test instead of stalling the run, whatever the hung code does with its token. Each
        // case runs the deadlines on a ManualTimeProvider and advances it once the host has
        // created the timers it drives.

        [Fact]
        public async Task RunCycle_EvaluatorIgnoresDeadline_ShouldThrowTimeoutAndKeepScopeUntilEnd()
        {
            // Arrange
            ManualTimeProvider clock = new();
            HeldEvaluator evaluator = new(HeldCycleEnd.OnRelease);
            await using BrokerTestHost host = await StartHeldCycleHostAsync(evaluator, clock);
            try
            {
                // Act
                Task<AlertEvaluationResult> cycle = await StartTimedCycleAsync(host, clock);
                // The deadline fires, which the evaluator ignores, and then the bound.
                clock.Advance(ShortDeadline + ShortDeadline);
                TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(
                    () => cycle.WaitAsync(AssertionLimit)
                );
                bool disposedWhileHeld = evaluator.Disposed;
                evaluator.Release();
                // Waits, bounded, for the released cycle's scope.
                await host.DisposeAsync();

                // Assert
                // The host's own bound ended the wait: it wraps the timed-out wait for the cycle.
                Assert.StartsWith(CycleHeldStart, timeout.Message);
                Assert.IsType<TimeoutException>(timeout.InnerException);
                Assert.True(evaluator.Token.IsCancellationRequested);
                // The scope outlived the call while the cycle ran, and was released after it.
                Assert.False(disposedWhileHeld);
                Assert.True(evaluator.Disposed);
            }
            finally
            {
                evaluator.Release();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RunCycle_EvaluatorHonoursDeadline_ShouldThrowTimeoutAfterCancellingToken(
            bool throwsCancellation
        )
        {
            // Arrange
            ManualTimeProvider clock = new();
            HeldEvaluator evaluator = new(
                throwsCancellation ? HeldCycleEnd.ThrowsCancellation : HeldCycleEnd.ReportsCancelled
            );
            await using BrokerTestHost host = await StartHeldCycleHostAsync(evaluator, clock);

            // Act
            Task<AlertEvaluationResult> cycle = await StartTimedCycleAsync(host, clock);
            // Only the deadline fires, so the bound cannot end the wait before the evaluator has
            // seen its token cancelled.
            clock.Advance(ShortDeadline);
            TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(
                () => cycle.WaitAsync(AssertionLimit)
            );

            // Assert
            // The cycle ended, as cancelled or by throwing, only once the deadline cancelled it.
            Assert.StartsWith(CyclePastStart, timeout.Message);
            Assert.Equal(throwsCancellation, timeout.InnerException is OperationCanceledException);
            Assert.Equal(throwsCancellation, timeout.InnerException is not null);
            Assert.True(evaluator.Token.IsCancellationRequested);
            // The cycle ended, so its scope was released before the call failed.
            Assert.True(evaluator.Disposed);
        }

        [Fact]
        public async Task RunCycle_CallerCancels_ShouldReturnEvaluatorOutcome()
        {
            // Arrange
            HeldEvaluator evaluator = new(HeldCycleEnd.ReportsCancelled);
            await using BrokerTestHost host = await StartHeldCycleHostAsync(
                evaluator,
                new ManualTimeProvider()
            );
            using CancellationTokenSource caller = new();
            await caller.CancelAsync();

            // Act
            AlertEvaluationResult result = await host.RunCycleAsync(caller.Token)
                .WaitAsync(AssertionLimit);

            // Assert
            // The caller's own cancellation is the evaluator's to report, not a timeout.
            Assert.Equal(AlertEvaluationOutcome.Cancelled, result.Outcome);
            Assert.True(evaluator.Token.IsCancellationRequested);
            Assert.True(evaluator.Disposed);
        }

        [Fact]
        public async Task RunCycle_CallerCancelsAndEvaluatorThrows_ShouldRethrowCancellation()
        {
            // Arrange
            HeldEvaluator evaluator = new(HeldCycleEnd.ThrowsCancellation);
            await using BrokerTestHost host = await StartHeldCycleHostAsync(
                evaluator,
                new ManualTimeProvider()
            );
            using CancellationTokenSource caller = new();
            await caller.CancelAsync();

            // Act
            Exception? failure = await Record.ExceptionAsync(
                () => host.RunCycleAsync(caller.Token).WaitAsync(AssertionLimit)
            );

            // Assert
            // The caller's cancellation travels as thrown, never as the host's deadline.
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
            Assert.True(evaluator.Disposed);
        }

        [Theory]
        [InlineData(false, StartHeldStart)]
        [InlineData(true, StartPastStart)]
        public async Task StartHost_StartExceedsDeadline_ShouldThrowTimeout(
            bool honoursToken,
            string expectedStart
        )
        {
            // Arrange
            ManualTimeProvider clock = new();
            HeldStartService held = new(honoursToken);
            try
            {
                // Act
                Task<BrokerTestHost> start = StartHeldHostAsync(held, clock);
                // The start's deadline and bound.
                await clock.WaitForCreatedTimersAsync(2).WaitAsync(AssertionLimit);
                // A start that honours its token ends once the deadline fires; one that ignores
                // it is left to the bound.
                clock.Advance(honoursToken ? ShortDeadline : ShortDeadline + ShortDeadline);
                TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(
                    () => start.WaitAsync(AssertionLimit)
                );

                // Assert
                // The host's own bound ended the start, through its release-and-throw path.
                Assert.StartsWith(expectedStart, timeout.Message);
                Assert.True(held.Token.IsCancellationRequested);
            }
            finally
            {
                held.Release();
            }
        }

        [Fact]
        public async Task StartHost_StartAndStopHeld_ShouldThrowHostTimeouts()
        {
            // Arrange
            ManualTimeProvider clock = new();
            HeldStartService held = new(honoursToken: false, holdsStop: true);
            try
            {
                // Act
                Task<BrokerTestHost> start = StartHeldHostAsync(held, clock);
                // The start's deadline fires, which the service ignores, and then its bound,
                // which sends the host into the release a failed start makes.
                await clock.WaitForCreatedTimersAsync(2).WaitAsync(AssertionLimit);
                clock.Advance(ShortDeadline + ShortDeadline);
                // The release's teardown bound, once the held service has been asked to stop.
                await clock.WaitForCreatedTimersAsync(3).WaitAsync(AssertionLimit);
                await held.StopRequested.WaitAsync(AssertionLimit);
                // The release a failed start makes gets the start's own bound, so advancing by
                // that alone ends it; the 15 s TeardownTimeout of a disposal is never reached.
                clock.Advance(ShortDeadline + ShortDeadline);
                AggregateException failure = await Assert.ThrowsAsync<AggregateException>(
                    () => start.WaitAsync(AssertionLimit)
                );

                // Assert
                // The host's own bounds ended both the start and its release, in that order.
                Assert.Collection(
                    failure.InnerExceptions,
                    startFailure =>
                        Assert.StartsWith(
                            StartHeldStart,
                            Assert.IsType<TimeoutException>(startFailure).Message
                        ),
                    releaseFailure =>
                        Assert.StartsWith(
                            TeardownHeldStart,
                            Assert.IsType<TimeoutException>(releaseFailure).Message
                        )
                );
                Assert.True(held.StopRequested.IsCompleted);
            }
            finally
            {
                // Ends the held start and stop, so the release ends in the background.
                held.Release();
            }
        }

        [Theory]
        [InlineData(nameof(BrokerTestHostOptions.CycleTimeout), 0)]
        [InlineData(nameof(BrokerTestHostOptions.CycleTimeout), 600_001)]
        [InlineData(nameof(BrokerTestHostOptions.StartTimeout), -1)]
        [InlineData(nameof(BrokerTestHostOptions.StartTimeout), 600_001)]
        public async Task StartHost_DeadlineOutOfRange_ShouldThrowArgumentOutOfRange(
            string option,
            int milliseconds
        )
        {
            // Arrange
            TimeSpan deadline = TimeSpan.FromMilliseconds(milliseconds);

            // Act
            ArgumentOutOfRangeException failure =
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                    () =>
                        BrokerTestHost.StartComposedAsync(options =>
                        {
                            if (option == nameof(BrokerTestHostOptions.CycleTimeout))
                            {
                                options.CycleTimeout = deadline;
                            }
                            else
                            {
                                options.StartTimeout = deadline;
                            }
                        })
                );

            // Assert
            Assert.Equal(option, failure.ParamName);
        }

        [Fact]
        public async Task StartHost_DeadlineClockNull_ShouldThrowArgumentNull()
        {
            // Arrange
            TimeProvider? clock = null;

            // Act
            ArgumentNullException failure = await Assert.ThrowsAsync<ArgumentNullException>(
                () => BrokerTestHost.StartComposedAsync(options => options.DeadlineClock = clock!)
            );

            // Assert
            Assert.Equal(nameof(BrokerTestHostOptions.DeadlineClock), failure.ParamName);
        }

        // Resolves the service twice from one scope: the planned implementation both times, as
        // two distinct instances, which neither a scoped nor a singleton registration gives.
        private static void AssertTransient<TService, TImplementation>(IServiceProvider scope)
            where TService : class
            where TImplementation : TService
        {
            TService first = scope.GetRequiredService<TService>();
            TService second = scope.GetRequiredService<TService>();
            Assert.IsType<TImplementation>(first);
            Assert.IsType<TImplementation>(second);
            Assert.NotSame(first, second);
        }

        // A health endpoint's answer: the status, a text/plain body and its exact text.
        private static async Task AssertHealthAnswerAsync(
            HttpResponseMessage response,
            HttpStatusCode expectedStatus,
            string expectedBody
        )
        {
            string body = await response.Content.ReadAsStringAsync();
            Assert.Equal((expectedStatus, expectedBody), (response.StatusCode, body));
            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        }

        private static StubRecordedRequest[] FlagReads(StubHttpServer stub)
        {
            return stub
                .Requests.Where(request =>
                    string.Equals(request.Path, StubHttpServer.FlagPath, StringComparison.Ordinal)
                )
                .ToArray();
        }

        private static bool IsEvaluationSkipLine(LogEntry entry)
        {
            return string.Equals(
                    entry.Category,
                    RecordingLogSink.CategoryOf<AlertEvaluationService>(),
                    StringComparison.Ordinal
                )
                && string.Equals(
                    entry.Message,
                    BrokerTestHost.AlertEvaluationSkippedMessage,
                    StringComparison.Ordinal
                );
        }

        // Installs through the global API an answering default provider, as OpenFeatureTests
        // leaves one, and another under NamedDomain, a binding no host may touch, so the host's
        // start replaces a provider the API holds, and any other PluginProvider seen afterwards
        // is the host's.
        private static async Task<(
            PluginProvider Earlier,
            PluginProvider Named
        )> InstallPriorProvidersAsync()
        {
            PluginProvider earlier = CreateAnsweringProvider();
            PluginProvider named = CreateAnsweringProvider();
            await Api.Instance.SetProviderAsync(earlier);
            await Api.Instance.SetProviderAsync(NamedDomain, named);
            return (earlier, named);
        }

        // Reads both providers and their answers after a host released the API, then installs a
        // fresh default, as the next host start or OpenFeatureTests does, which OpenFeature
        // refuses once the default it replaces was re-installed after it had been shut down.
        private static async Task<ProvidersAfterRelease> ReadProvidersAfterReleaseAsync()
        {
            FeatureProvider restoredDefault = Api.Instance.GetProvider();
            bool defaultAnswer = await AnswersAsync(Api.Instance.GetClient());
            FeatureProvider restoredNamed = Api.Instance.GetProvider(NamedDomain);
            bool namedAnswer = await AnswersAsync(Api.Instance.GetClient(NamedDomain));
            PluginProvider next = CreateAnsweringProvider();
            Exception? replaceFailure = await Record.ExceptionAsync(
                () => Api.Instance.SetProviderAsync(next)
            );
            bool replaced = ReferenceEquals(next, Api.Instance.GetProvider());
            bool replacementAnswer = await AnswersAsync(Api.Instance.GetClient());
            return new ProvidersAfterRelease(
                restoredDefault,
                defaultAnswer,
                restoredNamed,
                namedAnswer,
                replaceFailure,
                replaced,
                replacementAnswer
            );
        }

        // The default the test installed is current again and answers, the test's domain still
        // holds its own provider, which answers, and the restored default is replaceable: the
        // fresh default installs, becomes current and answers.
        private static void AssertPriorProvidersRestored(
            ProvidersAfterRelease after,
            PluginProvider earlier,
            PluginProvider named
        )
        {
            Assert.Same(earlier, after.Default);
            Assert.True(after.DefaultAnswer);
            Assert.Same(named, after.Named);
            Assert.True(after.NamedAnswer);
            Assert.Null(after.ReplaceFailure);
            Assert.True(after.Replaced);
            Assert.True(after.ReplacementAnswer);
        }

        // Resolves AnsweredFlagId through client; true only from an answering provider.
        private static Task<bool> AnswersAsync(FeatureClient client)
        {
            return client.GetBooleanValueAsync(AnsweredFlagId, false);
        }

        // Answers only AnsweredFlagId, and with true, so a true read shows it current and ready.
        private static PluginProvider CreateAnsweringProvider()
        {
            return new PluginProvider(
                new SwitchableFeatureFlagServiceConnector(
                    AnsweredFlagId,
                    SwitchableFlagMode.Enabled
                )
            );
        }

        // The process-wide OpenFeature state ReadProvidersAfterReleaseAsync observed.
        private sealed record ProvidersAfterRelease(
            FeatureProvider Default,
            bool DefaultAnswer,
            FeatureProvider Named,
            bool NamedAnswer,
            Exception? ReplaceFailure,
            bool Replaced,
            bool ReplacementAnswer
        );

        // Fails the host's start once the hosted services registered before it have started,
        // recording the process-wide default provider and the NamedDomain answer at that moment.
        private sealed class FailingStartService : IHostedService
        {
            public const string FailureMessage = "The host start fails after the init action.";

            public FeatureProvider? ProviderAtStart { get; private set; }

            public bool NamedAnswerAtStart { get; private set; }

            public async Task StartAsync(CancellationToken cancellationToken)
            {
                ProviderAtStart = Api.Instance.GetProvider();
                NamedAnswerAtStart = await AnswersAsync(Api.Instance.GetClient(NamedDomain));
                throw new InvalidOperationException(FailureMessage);
            }

            public Task StopAsync(CancellationToken cancellationToken)
            {
                return Task.CompletedTask;
            }
        }

        // A composed host whose cycles run evaluator under ShortDeadline on clock.
        private static Task<BrokerTestHost> StartHeldCycleHostAsync(
            HeldEvaluator evaluator,
            ManualTimeProvider clock
        )
        {
            return BrokerTestHost.StartComposedAsync(options =>
            {
                options.CycleTimeout = ShortDeadline;
                options.DeadlineClock = clock;
                options.ConfigureServices = services =>
                    services.AddScoped<IAlertEvaluationService>(_ => evaluator);
            });
        }

        // Starts a cycle on host and hands it back once the host has created the cycle's
        // deadline and bound on clock, so an advance reaches both. Read after the host started,
        // the count leaves out the timers of the start, which creates its bound only when it
        // does not end at once.
        private static async Task<Task<AlertEvaluationResult>> StartTimedCycleAsync(
            BrokerTestHost host,
            ManualTimeProvider clock
        )
        {
            int timersBefore = clock.CreatedTimerCount;
            Task<AlertEvaluationResult> cycle = host.RunCycleAsync();
            await clock.WaitForCreatedTimersAsync(timersBefore + 2).WaitAsync(AssertionLimit);
            return cycle;
        }

        // Starts a composed host in which the supplied held service, registered as a hosted
        // service, holds the start; the start's deadline is ShortDeadline on the supplied clock.
        private static Task<BrokerTestHost> StartHeldHostAsync(
            HeldStartService held,
            ManualTimeProvider clock
        )
        {
            return BrokerTestHost.StartComposedAsync(options =>
            {
                options.StartTimeout = ShortDeadline;
                options.DeadlineClock = clock;
                options.ConfigureServices = services => services.AddHostedService(_ => held);
            });
        }

        private enum HeldCycleEnd
        {
            // Ignores its token and ends, Completed, only on Release.
            OnRelease,

            // Ends on Release, or reports Cancelled once its token is cancelled.
            ReportsCancelled,

            // Ends on Release, or throws once its token is cancelled.
            ThrowsCancellation,
        }

        // An evaluator whose cycle is held until Release or, as its mode says, its token; the
        // scope that resolved it disposes it.
        private sealed class HeldEvaluator(HeldCycleEnd end) : IAlertEvaluationService, IDisposable
        {
            private readonly TaskCompletionSource _released = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            private int _disposed;

            public CancellationToken Token { get; private set; }

            public bool Disposed => Volatile.Read(ref _disposed) == 1;

            public void Release()
            {
                _released.TrySetResult();
            }

            public async Task<AlertEvaluationResult> RunCycleAsync(
                CancellationToken cancellationToken
            )
            {
                Token = cancellationToken;
                if (end == HeldCycleEnd.OnRelease)
                {
                    await _released.Task;
                    return Result(AlertEvaluationOutcome.Completed);
                }

                try
                {
                    await _released.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (end == HeldCycleEnd.ReportsCancelled)
                {
                    return Result(AlertEvaluationOutcome.Cancelled);
                }
                return Result(AlertEvaluationOutcome.Completed);
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _disposed, 1);
            }

            private static AlertEvaluationResult Result(AlertEvaluationOutcome outcome)
            {
                return new AlertEvaluationResult(outcome, 0, 0, 0, 0, TimeSpan.Zero);
            }
        }

        // Holds the host's start until its token is cancelled, when honoursToken is set, or until
        // Release, which fails it, so a released start never goes on to start Kestrel on the
        // host the start's failure path disposed. When holdsStop is set, it also holds its stop
        // until Release, ignoring the stop token.
        private sealed class HeldStartService(bool honoursToken, bool holdsStop = false)
            : IHostedService
        {
            private readonly TaskCompletionSource _released = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            private readonly TaskCompletionSource _stopReleased = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            private readonly TaskCompletionSource _stopRequested = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            public CancellationToken Token { get; private set; }

            // Completes once the host has called StopAsync.
            public Task StopRequested => _stopRequested.Task;

            public Task StartAsync(CancellationToken cancellationToken)
            {
                Token = cancellationToken;
                return honoursToken ? _released.Task.WaitAsync(cancellationToken) : _released.Task;
            }

            public Task StopAsync(CancellationToken cancellationToken)
            {
                _stopRequested.TrySetResult();
                return holdsStop ? _stopReleased.Task : Task.CompletedTask;
            }

            public void Release()
            {
                _released.TrySetException(
                    new InvalidOperationException("The test released the held start.")
                );
                _stopReleased.TrySetResult();
            }
        }

        /// <summary>
        /// Stands in for the registered <see cref="FeatureProvider"/> singleton and records the
        /// key of every boolean read. It answers the portfolio insights flag enabled, naming that
        /// flag as <see cref="PluginProvider"/> names the flag the service answered with; any
        /// other key gets its default, as when the service gives no answer. The feature reads
        /// only a boolean, so the other value types are never resolved.
        /// </summary>
        private sealed class RecordingFeatureProvider : FeatureProvider
        {
            private readonly Lock _gate = new();
            private readonly List<string> _resolvedKeys = [];

            public string[] ResolvedKeys
            {
                get
                {
                    lock (_gate)
                    {
                        return _resolvedKeys.ToArray();
                    }
                }
            }

            public override Metadata GetMetadata()
            {
                return new Metadata("Recording feature provider");
            }

            public override Task<ResolutionDetails<bool>> ResolveBooleanValueAsync(
                string flagKey,
                bool defaultValue,
                EvaluationContext? context = null,
                CancellationToken cancellationToken = default
            )
            {
                lock (_gate)
                {
                    _resolvedKeys.Add(flagKey);
                }
                if (flagKey != Constants.PortfolioInsightsEnabled)
                {
                    return Task.FromResult(new ResolutionDetails<bool>(flagKey, defaultValue));
                }
                return Task.FromResult(
                    new ResolutionDetails<bool>(
                        flagKey,
                        true,
                        flagMetadata: new ImmutableMetadata(
                            new Dictionary<string, object>
                            {
                                [PluginProvider.FlagIdMetadataKey] = flagKey,
                            }
                        )
                    )
                );
            }

            public override Task<ResolutionDetails<string>> ResolveStringValueAsync(
                string flagKey,
                string defaultValue,
                EvaluationContext? context = null,
                CancellationToken cancellationToken = default
            )
            {
                throw new NotSupportedException();
            }

            public override Task<ResolutionDetails<int>> ResolveIntegerValueAsync(
                string flagKey,
                int defaultValue,
                EvaluationContext? context = null,
                CancellationToken cancellationToken = default
            )
            {
                throw new NotSupportedException();
            }

            public override Task<ResolutionDetails<double>> ResolveDoubleValueAsync(
                string flagKey,
                double defaultValue,
                EvaluationContext? context = null,
                CancellationToken cancellationToken = default
            )
            {
                throw new NotSupportedException();
            }

            public override Task<ResolutionDetails<Value>> ResolveStructureValueAsync(
                string flagKey,
                Value defaultValue,
                EvaluationContext? context = null,
                CancellationToken cancellationToken = default
            )
            {
                throw new NotSupportedException();
            }
        }
    }
}
