using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using EasyTrade.BrokerService.Entities.Alerts;
using EasyTrade.BrokerService.Entities.Alerts.Controllers;
using EasyTrade.BrokerService.Entities.Alerts.DTO;
using EasyTrade.BrokerService.Entities.Alerts.Repository;
using EasyTrade.BrokerService.Entities.Alerts.Service;
using EasyTrade.BrokerService.Entities.Balances;
using EasyTrade.BrokerService.Entities.Balances.Repository;
using EasyTrade.BrokerService.Entities.Instruments;
using EasyTrade.BrokerService.Entities.Instruments.Repository;
using EasyTrade.BrokerService.Entities.Prices.ServiceConnector;
using EasyTrade.BrokerService.Entities.Products.Repository;
using EasyTrade.BrokerService.Entities.Trades.Repository;
using EasyTrade.BrokerService.ExceptionHandling;
using EasyTrade.BrokerService.ExceptionHandling.Exceptions;
using EasyTrade.BrokerService.Helpers;
using EasyTrade.BrokerService.Test.Fakes;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace EasyTrade.BrokerService.Test.IntegrationTests
{
    /// <summary>
    /// The six <c>/v1/alerts</c> endpoints over real HTTP on a composed host: the feature gate,
    /// model binding with the exact threshold token, the CRUD rules, the error mapping and the
    /// <c>{"results": [...]}</c> list shape. Every body is sent as raw JSON text, so threshold
    /// tokens reach the converter byte for byte. The response-metadata case reads the same
    /// host's ApiExplorer instead of sending a request, the notifications routing-policy cases
    /// call the policy with what no request can produce, and the filter-binder case runs the
    /// notifications filter's binder directly, since no response shows the model-state entry it
    /// records.
    /// </summary>
    [Collection(BrokerHostCollection.Name)]
    public class AlertsApiTests
    {
        /// <summary>One of the six alert endpoints.</summary>
        public enum AlertEndpoint
        {
            Create,
            List,
            Notifications,
            UpdateEnabled,
            Delete,
            Acknowledge,
        }

        /// <summary>A request model binding cannot accept.</summary>
        public enum UnbindableRequest
        {
            MalformedJsonBody,
            QuotedThreshold,
            OverPrecisionThreshold,
            MissingAccountIdQuery,
            NonGuidAccountIdQuery,
            NotificationsMissingAccountIdQuery,
            NotificationsNonGuidAccountIdQuery,
            NonBooleanUnacknowledgedQuery,
            BlankUnacknowledgedQuery,
            WhitespaceUnacknowledgedQuery,
            RepeatedNonBooleanUnacknowledgedQuery,
            RepeatedBlankUnacknowledgedQuery,
            RepeatedWhitespaceUnacknowledgedQuery,
            TwoNonBooleanUnacknowledgedQuery,
        }

        /// <summary>A create request one rule of <c>POST /v1/alerts</c> rejects with 400.</summary>
        public enum InvalidCreateCase
        {
            ThresholdExponent,
            ThresholdElevenIntegerDigits,
            ThresholdNineFractionalDigits,
            MissingAccountId,
            MissingInstrumentId,
            LowercaseType,
            UnknownType,
            MissingType,
            LowercaseDirection,
            MissingDirection,
            MissingThreshold,
            TargetPriceZeroThreshold,
            TargetPriceNegativeThreshold,
            ProfitLossUnheldInstrument,
            ProfitLossZeroQuantityHolding,
        }

        /// <summary>Which layer answers a rejected create request.</summary>
        public enum CreateRejection
        {
            /// <summary>Model binding: the automatic <c>[ApiController]</c> 400 problem.</summary>
            Binding,

            /// <summary>The alert service: an <c>ErrorResponse</c> body.</summary>
            Rule,
        }

        /// <summary>The reference a create request names that does not exist.</summary>
        public enum UnknownReference
        {
            Account,
            Instrument,
        }

        /// <summary>
        /// A routing node holding an endpoint that is no action of <see cref="AlertController"/>.
        /// </summary>
        public enum ForeignEndpointNode
        {
            /// <summary>A route endpoint without action metadata, as a health check maps.</summary>
            NonMvcEndpoint,

            /// <summary>An action whose method is GetNotifications, on another type.</summary>
            OtherTypeGetNotifications,

            /// <summary>MVC's own GetNotifications endpoint, then a non-MVC one.</summary>
            GetNotificationsThenNonMvcEndpoint,
        }

        private const string AlertsPath = "v1/alerts";
        private const string TargetPrice = "TARGET_PRICE";
        private const string ProfitLoss = "PROFIT_LOSS";
        private const string Above = "ABOVE";
        private const string EnableBody = """{"enabled":true}""";
        private const string DisableBody = """{"enabled":false}""";
        private const string EmptyResultsBody = """{"results":[]}""";
        private const decimal HeldQuantity = 5m;

        // The framework's message for a [BindRequired] accountId that binding left without a value.
        private const string AccountIdNotBound =
            "A value for the 'accountId' parameter or property was not provided.";

        private static readonly Guid ProductId = new("b2000000-0000-4000-8000-000000000001");

        // Older than every time the fake's default clock stamps.
        private static readonly DateTimeOffset CreatedTime = FakeAlertRepository.BaseTime.AddDays(
            -1
        );

        private static readonly string[] AlertFieldNames =
        [
            "id",
            "accountId",
            "instrumentId",
            "type",
            "direction",
            "threshold",
            "enabled",
            "armingRevision",
            "triggeredAt",
            "triggerValue",
            "acknowledged",
            "createdAt",
        ];

        [Theory]
        [InlineData(AlertEndpoint.Create)]
        [InlineData(AlertEndpoint.List)]
        [InlineData(AlertEndpoint.Notifications)]
        [InlineData(AlertEndpoint.UpdateEnabled)]
        [InlineData(AlertEndpoint.Delete)]
        [InlineData(AlertEndpoint.Acknowledge)]
        public async Task AlertEndpoints_FlagDisabled_ShouldReturn403FeatureDisabled(
            AlertEndpoint endpoint
        )
        {
            // Arrange: a known account holding a known instrument and an alert of that account,
            // so past the gate every row's request would succeed and could reach any data seam;
            // every seam records its calls.
            GateDataSeams seams = new();
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.ConfigureServices = seams.Register
            );
            seams.AnswerReadsFrom(host);
            host.Flag.SetEnabled(false);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            Alert alert = ArmedAlert(fixture.AccountId, fixture.InstrumentId, CreatedTime);
            host.Alerts.Seed(alert);

            // Act
            using HttpResponseMessage response = await SendToEndpointAsync(
                host,
                endpoint,
                fixture.AccountId,
                fixture.InstrumentId,
                alert.Id
            );

            // Assert
            // The gate's exact answer: 403, application/json, {"error":"feature_disabled"}.
            await BrokerTestHost.AssertFeatureDisabledAsync(response);
            // The gate read the portfolio-insights-enabled flag, once.
            Assert.Equal([host.Flag.FlagId], host.Flag.RequestedIds);
            // No balance, instrument, trade, product or price call ran before the 403.
            seams.VerifyNoCalls();
            // Nor any alert call: the gate answered before the alert service ran.
            Assert.Equal(0, TotalAlertCalls(host.Alerts));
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

        [Theory]
        [InlineData(UnbindableRequest.MalformedJsonBody, false)]
        [InlineData(UnbindableRequest.MalformedJsonBody, true)]
        [InlineData(UnbindableRequest.QuotedThreshold, false)]
        [InlineData(UnbindableRequest.QuotedThreshold, true)]
        [InlineData(UnbindableRequest.OverPrecisionThreshold, false)]
        [InlineData(UnbindableRequest.OverPrecisionThreshold, true)]
        [InlineData(UnbindableRequest.MissingAccountIdQuery, false)]
        [InlineData(UnbindableRequest.MissingAccountIdQuery, true)]
        [InlineData(UnbindableRequest.NonGuidAccountIdQuery, false)]
        [InlineData(UnbindableRequest.NonGuidAccountIdQuery, true)]
        [InlineData(UnbindableRequest.NotificationsMissingAccountIdQuery, false)]
        [InlineData(UnbindableRequest.NotificationsMissingAccountIdQuery, true)]
        [InlineData(UnbindableRequest.NotificationsNonGuidAccountIdQuery, false)]
        [InlineData(UnbindableRequest.NotificationsNonGuidAccountIdQuery, true)]
        [InlineData(UnbindableRequest.NonBooleanUnacknowledgedQuery, false)]
        [InlineData(UnbindableRequest.NonBooleanUnacknowledgedQuery, true)]
        [InlineData(UnbindableRequest.BlankUnacknowledgedQuery, false)]
        [InlineData(UnbindableRequest.BlankUnacknowledgedQuery, true)]
        [InlineData(UnbindableRequest.WhitespaceUnacknowledgedQuery, false)]
        [InlineData(UnbindableRequest.WhitespaceUnacknowledgedQuery, true)]
        [InlineData(UnbindableRequest.RepeatedNonBooleanUnacknowledgedQuery, false)]
        [InlineData(UnbindableRequest.RepeatedNonBooleanUnacknowledgedQuery, true)]
        [InlineData(UnbindableRequest.RepeatedBlankUnacknowledgedQuery, false)]
        [InlineData(UnbindableRequest.RepeatedBlankUnacknowledgedQuery, true)]
        [InlineData(UnbindableRequest.RepeatedWhitespaceUnacknowledgedQuery, false)]
        [InlineData(UnbindableRequest.RepeatedWhitespaceUnacknowledgedQuery, true)]
        [InlineData(UnbindableRequest.TwoNonBooleanUnacknowledgedQuery, false)]
        [InlineData(UnbindableRequest.TwoNonBooleanUnacknowledgedQuery, true)]
        public async Task AlertEndpoints_UnbindableRequest_ShouldMatchFlagState(
            UnbindableRequest request,
            bool featureEnabled
        )
        {
            // Arrange: a known account and a held instrument, so only binding can reject.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(featureEnabled);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            AlertRequest unbindable = request switch
            {
                UnbindableRequest.MalformedJsonBody => new(
                    HttpMethod.Post,
                    AlertsPath,
                    """{"accountId":"""
                ),
                UnbindableRequest.QuotedThreshold => new(
                    HttpMethod.Post,
                    AlertsPath,
                    CreateBody(fixture.AccountId, fixture.InstrumentId, thresholdToken: "\"100\"")
                ),
                // A plain decimal conversion would round this token to the valid 0.00000001.
                UnbindableRequest.OverPrecisionThreshold => new(
                    HttpMethod.Post,
                    AlertsPath,
                    CreateBody(
                        fixture.AccountId,
                        fixture.InstrumentId,
                        thresholdToken: "0.000000010000000000000000000001"
                    )
                ),
                UnbindableRequest.MissingAccountIdQuery => new(HttpMethod.Get, AlertsPath, null),
                UnbindableRequest.NonGuidAccountIdQuery => new(
                    HttpMethod.Get,
                    $"{AlertsPath}?accountId=not-a-guid",
                    null
                ),
                UnbindableRequest.NotificationsMissingAccountIdQuery => new(
                    HttpMethod.Get,
                    $"{AlertsPath}/notifications",
                    null
                ),
                UnbindableRequest.NotificationsNonGuidAccountIdQuery => new(
                    HttpMethod.Get,
                    $"{AlertsPath}/notifications?accountId=not-a-guid",
                    null
                ),
                UnbindableRequest.NonBooleanUnacknowledgedQuery => new(
                    HttpMethod.Get,
                    NotificationsPath(fixture.AccountId, "maybe"),
                    null
                ),
                // A supplied blank filter must not read as an omitted one.
                UnbindableRequest.BlankUnacknowledgedQuery => new(
                    HttpMethod.Get,
                    NotificationsPath(fixture.AccountId, ""),
                    null
                ),
                UnbindableRequest.WhitespaceUnacknowledgedQuery => new(
                    HttpMethod.Get,
                    NotificationsPath(fixture.AccountId, "%20"),
                    null
                ),
                // A valid first value must not hide a later one that is no boolean.
                UnbindableRequest.RepeatedNonBooleanUnacknowledgedQuery => new(
                    HttpMethod.Get,
                    NotificationsPath(fixture.AccountId, "false", "maybe"),
                    null
                ),
                UnbindableRequest.RepeatedBlankUnacknowledgedQuery => new(
                    HttpMethod.Get,
                    NotificationsPath(fixture.AccountId, "false", ""),
                    null
                ),
                UnbindableRequest.RepeatedWhitespaceUnacknowledgedQuery => new(
                    HttpMethod.Get,
                    NotificationsPath(fixture.AccountId, "false", "%20"),
                    null
                ),
                // Only the first value that is no boolean gets a message, not every such value.
                UnbindableRequest.TwoNonBooleanUnacknowledgedQuery => new(
                    HttpMethod.Get,
                    NotificationsPath(fixture.AccountId, "maybe", "nope"),
                    null
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(request), request, null),
            };
            // The one query parameter binding rejects, with its exact messages; null for the body
            // requests. A filter's one message names its first value that is no boolean, whether
            // or not a valid value precedes it.
            BindingError? rejected = request switch
            {
                UnbindableRequest.MissingAccountIdQuery
                or UnbindableRequest.NotificationsMissingAccountIdQuery => new(
                    "accountId",
                    [AccountIdNotBound]
                ),
                // The value that does not convert, then the required value that did not bind.
                UnbindableRequest.NonGuidAccountIdQuery
                or UnbindableRequest.NotificationsNonGuidAccountIdQuery => new(
                    "accountId",
                    ["The value 'not-a-guid' is not valid.", AccountIdNotBound]
                ),
                UnbindableRequest.NonBooleanUnacknowledgedQuery
                or UnbindableRequest.RepeatedNonBooleanUnacknowledgedQuery
                or UnbindableRequest.TwoNonBooleanUnacknowledgedQuery => new(
                    "unacknowledged",
                    ["The value 'maybe' is not valid."]
                ),
                UnbindableRequest.BlankUnacknowledgedQuery
                or UnbindableRequest.RepeatedBlankUnacknowledgedQuery => new(
                    "unacknowledged",
                    ["The value '' is not valid."]
                ),
                UnbindableRequest.WhitespaceUnacknowledgedQuery
                or UnbindableRequest.RepeatedWhitespaceUnacknowledgedQuery => new(
                    "unacknowledged",
                    ["The value ' ' is not valid."]
                ),
                _ => null,
            };

            // Act
            using HttpResponseMessage response = await SendAsync(host, unbindable);

            // Assert: off, the gate answers before binding; on, binding answers, not a rule.
            if (featureEnabled)
            {
                await AssertBindingProblemAsync(response, rejected);
            }
            else
            {
                await BrokerTestHost.AssertFeatureDisabledAsync(response);
            }
            Assert.Equal(0, TotalAlertCalls(host.Alerts));
            Assert.Empty(host.Alerts.All());
        }

        [Theory]
        [InlineData("PATCH", "v1/alerts/not-a-guid", false)]
        [InlineData("PATCH", "v1/alerts/not-a-guid", true)]
        [InlineData("DELETE", "v1/alerts/not-a-guid", false)]
        [InlineData("DELETE", "v1/alerts/not-a-guid", true)]
        [InlineData("POST", "v1/alerts/not-a-guid/acknowledge", false)]
        [InlineData("POST", "v1/alerts/not-a-guid/acknowledge", true)]
        // The notifications literal is no GUID either, so PATCH and DELETE on it match no route.
        [InlineData("PATCH", "v1/alerts/notifications", false)]
        [InlineData("PATCH", "v1/alerts/notifications", true)]
        [InlineData("DELETE", "v1/alerts/notifications", false)]
        [InlineData("DELETE", "v1/alerts/notifications", true)]
        public async Task AlertEndpoints_NonGuidPath_ShouldReturn404(
            string method,
            string path,
            bool featureEnabled
        )
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(featureEnabled);
            HttpMethod httpMethod = new(method);
            string? body = httpMethod == HttpMethod.Patch ? EnableBody : null;

            // Act
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(httpMethod, path, body)
            );

            // Assert: no route matches, so neither the gate nor data access runs.
            await AssertStatusAsync(response, HttpStatusCode.NotFound);
            Assert.Empty(response.Content.Headers.Allow);
            Assert.Equal(0, host.Flag.CallCount);
            Assert.Equal(0, TotalAlertCalls(host.Alerts));
        }

        [Theory]
        [InlineData(AlertEndpoint.Create, false)]
        [InlineData(AlertEndpoint.Create, true)]
        [InlineData(AlertEndpoint.List, false)]
        [InlineData(AlertEndpoint.List, true)]
        [InlineData(AlertEndpoint.Notifications, false)]
        [InlineData(AlertEndpoint.Notifications, true)]
        [InlineData(AlertEndpoint.UpdateEnabled, false)]
        [InlineData(AlertEndpoint.UpdateEnabled, true)]
        [InlineData(AlertEndpoint.Delete, false)]
        [InlineData(AlertEndpoint.Delete, true)]
        [InlineData(AlertEndpoint.Acknowledge, false)]
        [InlineData(AlertEndpoint.Acknowledge, true)]
        public async Task AlertEndpoints_MalformedMultipartBody_ShouldAnswerWithoutReadingForm(
            AlertEndpoint endpoint,
            bool featureEnabled
        )
        {
            // Arrange: a known account holding a known instrument and an unacknowledged
            // triggered alert of that account, so each request past the gate finds what it names.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(featureEnabled);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            Alert alert = TriggeredFixtureAlert(
                fixture,
                Guid.NewGuid(),
                CreatedTime,
                CreatedTime.AddMinutes(1),
                110m
            );
            host.Alerts.Seed(alert);
            (HttpMethod method, string path) = endpoint switch
            {
                AlertEndpoint.Create => (HttpMethod.Post, AlertsPath),
                AlertEndpoint.List => (
                    HttpMethod.Get,
                    $"{AlertsPath}?accountId={fixture.AccountId}"
                ),
                AlertEndpoint.Notifications => (
                    HttpMethod.Get,
                    NotificationsPath(fixture.AccountId, "true")
                ),
                AlertEndpoint.UpdateEnabled => (HttpMethod.Patch, $"{AlertsPath}/{alert.Id}"),
                AlertEndpoint.Delete => (HttpMethod.Delete, $"{AlertsPath}/{alert.Id}"),
                AlertEndpoint.Acknowledge => (
                    HttpMethod.Post,
                    $"{AlertsPath}/{alert.Id}/acknowledge"
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint, null),
            };

            // Act
            using HttpResponseMessage response = await BrokerTestHost.SendMalformedMultipartAsync(
                host.Client,
                method,
                path
            );

            // Assert: off, the gate answers before binding. On, each endpoint binds its JSON body,
            // route and query without reading the form, a read that would have answered the 400
            // problem of an unreadable form.
            if (!featureEnabled)
            {
                await BrokerTestHost.AssertFeatureDisabledAsync(response);
                Assert.Equal(0, TotalAlertCalls(host.Alerts));
                Assert.Equal(alert, Assert.Single(host.Alerts.All()));
            }
            else if (endpoint is AlertEndpoint.Create or AlertEndpoint.UpdateEnabled)
            {
                // No input formatter reads a multipart body, so the JSON body is unsupported.
                await AssertStatusAsync(response, HttpStatusCode.UnsupportedMediaType);
                Assert.Equal(
                    "application/problem+json",
                    response.Content.Headers.ContentType?.MediaType
                );
                Assert.Equal(0, TotalAlertCalls(host.Alerts));
                Assert.Equal(alert, Assert.Single(host.Alerts.All()));
            }
            else if (endpoint is AlertEndpoint.List or AlertEndpoint.Notifications)
            {
                AssertAlertJson(alert, Assert.Single(await ReadResultsAsync(response)));
            }
            else
            {
                await AssertStatusAsync(response, HttpStatusCode.NoContent);
                Alert[] expected =
                    endpoint == AlertEndpoint.Acknowledge
                        ? [alert with { Acknowledged = true }]
                        : [];
                Assert.Equal(expected, host.Alerts.All());
            }
        }

        [Theory]
        [InlineData("PUT", "v1/alerts/5d1e1ab0-0000-4000-8000-000000000001", "DELETE,PATCH")]
        [InlineData("DELETE", AlertsPath, "GET,POST")]
        // Only PATCH and DELETE, the id routes' methods, match no route on the literal.
        [InlineData("POST", "v1/alerts/notifications", "GET")]
        [InlineData("PUT", "v1/alerts/notifications", "GET")]
        [InlineData("HEAD", "v1/alerts/notifications", "GET")]
        [InlineData("OPTIONS", "v1/alerts/notifications", "GET")]
        public async Task AlertEndpoints_UnacceptedMethodOnRoutedPath_ShouldReturn405(
            string method,
            string path,
            string allowedMethods
        )
        {
            // Arrange: the notifications literal's 404 covers PATCH and DELETE only.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);

            // Act
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(new HttpMethod(method), path, null)
            );

            // Assert: routing answers with the methods the path accepts, before the gate.
            await AssertStatusAsync(response, HttpStatusCode.MethodNotAllowed);
            Assert.Equal(
                allowedMethods.Split(','),
                response.Content.Headers.Allow.Order(StringComparer.Ordinal)
            );
            Assert.Equal(0, host.Flag.CallCount);
            Assert.Equal(0, TotalAlertCalls(host.Alerts));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true, nameof(AlertController.GetNotifications))]
        [InlineData(
            false,
            nameof(AlertController.GetNotifications),
            nameof(AlertController.GetAlerts)
        )]
        public async Task AppliesToEndpoints_RoutingNode_ShouldClaimOnlyGetNotificationsNode(
            bool expected,
            params string[] actionNames
        )
        {
            // Arrange: a node holding the endpoints MVC built for these actions. The routes form
            // neither an empty node nor one shared with another action, so the policy gets them
            // directly.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            Endpoint[] endpoints =
            [
                .. host
                    .Services.GetRequiredService<EndpointDataSource>()
                    .Endpoints.Where(endpoint =>
                        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action
                        && (action.ControllerTypeInfo.AsType() == typeof(AlertController))
                        && actionNames.Contains(action.MethodInfo.Name)
                    ),
            ];
            Assert.Equal(actionNames.Length, endpoints.Length);
            AlertController.NotificationsMatcherPolicy policy = new();

            // Act
            bool applies = policy.AppliesToEndpoints(endpoints);

            // Assert
            Assert.Equal(expected, applies);
        }

        [Theory]
        [InlineData(ForeignEndpointNode.NonMvcEndpoint)]
        [InlineData(ForeignEndpointNode.OtherTypeGetNotifications)]
        [InlineData(ForeignEndpointNode.GetNotificationsThenNonMvcEndpoint)]
        public async Task AppliesToEndpoints_EndpointOutsideAlertController_ShouldNotClaimNode(
            ForeignEndpointNode node
        )
        {
            // Arrange: routing hands the policy every node it builds, the nodes of non-MVC
            // endpoints such as the health checks included. In the mixed node MVC's own
            // GetNotifications endpoint comes first, so the policy reads the non-MVC one too.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            Endpoint getNotifications = Assert.Single(
                host.Services.GetRequiredService<EndpointDataSource>().Endpoints,
                endpoint =>
                    endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action
                    && (action.ControllerTypeInfo.AsType() == typeof(AlertController))
                    && (action.MethodInfo.Name == nameof(AlertController.GetNotifications))
            );
            RouteEndpoint nonMvc = BuildRouteEndpoint("livez");
            Endpoint[] endpoints = node switch
            {
                ForeignEndpointNode.NonMvcEndpoint => [nonMvc],
                ForeignEndpointNode.OtherTypeGetNotifications =>
                [
                    BuildRouteEndpoint("v1/other/notifications", OtherGetNotificationsAction()),
                ],
                ForeignEndpointNode.GetNotificationsThenNonMvcEndpoint =>
                [
                    getNotifications,
                    nonMvc,
                ],
                _ => throw new ArgumentOutOfRangeException(nameof(node), node, null),
            };
            AlertController.NotificationsMatcherPolicy policy = new();

            // Act
            bool applies = policy.AppliesToEndpoints(endpoints);

            // Assert: none is the notifications literal's node, whose endpoints are all the
            // action's, and the policy reads the endpoints without failing.
            Assert.False(applies);
        }

        [Theory]
        [InlineData("patch")]
        [InlineData("Delete")]
        public void GetDestination_IdRouteMethodInOtherCase_ShouldReturnExit(string method)
        {
            // Arrange: HttpClient sends a known method in upper case, so other casings are put
            // to the notifications jump table directly; the exit is 0, the one edge 1.
            AlertController.NotificationsMatcherPolicy policy = new();
            PolicyNodeEdge edge = Assert.Single(policy.GetEdges([]));
            PolicyJumpTable table = policy.BuildJumpTable(
                0,
                [new PolicyJumpTableEdge(edge.State, 1)]
            );
            DefaultHttpContext context = new();
            context.Request.Method = method;

            // Act
            int destination = table.GetDestination(context);

            // Assert: compared as HttpMethodMatcherPolicy compares, so no 405 for these either.
            Assert.Equal(0, destination);
        }

        [Theory]
        [InlineData("maybe,nope", null, "The value 'maybe' is not valid.", "maybe", "nope")]
        [InlineData("true,false", true, null, "true", "false")]
        public async Task BindModelAsync_RepeatedUnacknowledged_ShouldRecordWholeAttemptedValue(
            string attemptedValue,
            bool? boundModel,
            string? error,
            params string[] values
        )
        {
            // Arrange: the binder type the filter parameter of GetNotifications names in its
            // ModelBinder attribute, created by reflection since that type is not public; a query
            // repeating the filter, read with the framework's default messages.
            MethodInfo? action = typeof(AlertController).GetMethod(
                nameof(AlertController.GetNotifications)
            );
            Assert.NotNull(action);
            ParameterInfo parameter = Assert.Single(
                action.GetParameters(),
                candidate => candidate.Name == "unacknowledged"
            );
            Type? binderType = Assert
                .Single(parameter.GetCustomAttributes<ModelBinderAttribute>())
                .BinderType;
            Assert.NotNull(binderType);
            IModelBinder binder = Assert.IsAssignableFrom<IModelBinder>(
                Activator.CreateInstance(binderType)
            );
            ModelStateDictionary modelState = new();
            DefaultModelBindingContext context = new()
            {
                ModelMetadata = new EmptyModelMetadataProvider().GetMetadataForType(typeof(bool?)),
                ModelName = "unacknowledged",
                ModelState = modelState,
                ValueProvider = new QueryStringValueProvider(
                    BindingSource.Query,
                    new QueryCollection(
                        new Dictionary<string, StringValues> { ["unacknowledged"] = values }
                    ),
                    CultureInfo.InvariantCulture
                ),
            };

            // Act
            await binder.BindModelAsync(context);

            // Assert: model state records every supplied value, joined as the attempted value.
            // All booleans bind the first; otherwise only the first value that is no boolean gets
            // a message, and nothing binds.
            ModelStateEntry? entry = modelState["unacknowledged"];
            Assert.NotNull(entry);
            Assert.Equal(attemptedValue, entry.AttemptedValue);
            Assert.Equal(values, Assert.IsType<string[]>(entry.RawValue));
            Assert.Equal<string>(
                error is null ? [] : [error],
                entry.Errors.Select(modelError => modelError.ErrorMessage)
            );
            Assert.Equal(
                boundModel is null
                    ? ModelBindingResult.Failed()
                    : ModelBindingResult.Success(boundModel),
                context.Result
            );
        }

        [Theory]
        [InlineData(TargetPrice)]
        [InlineData(ProfitLoss)]
        public async Task AlertLifecycle_BothTypes_ShouldCreateListDisableRearmDelete(string type)
        {
            // Arrange: the holding a PROFIT_LOSS alert needs; a TARGET_PRICE alert ignores it.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            string listPath = $"{AlertsPath}?accountId={fixture.AccountId}";

            // Act & Assert 1: create answers 201 with the armed alert and no Location header.
            using HttpResponseMessage created = await SendAsync(
                host,
                new AlertRequest(
                    HttpMethod.Post,
                    AlertsPath,
                    CreateBody(fixture.AccountId, fixture.InstrumentId, type, Above, "12.5")
                )
            );
            await AssertStatusAsync(created, HttpStatusCode.Created);
            Assert.Null(created.Headers.Location);
            JsonElement createdJson = await BrokerTestHost.ReadJsonAsync(created);
            Alert stored = Assert.Single(host.Alerts.All());
            Alert expected = new(
                Id: stored.Id,
                AccountId: fixture.AccountId,
                InstrumentId: fixture.InstrumentId,
                Type: Enum.Parse<AlertType>(type),
                Direction: AlertDirection.ABOVE,
                Threshold: 12.5m,
                Enabled: true,
                ArmingRevision: 1,
                TriggeredAt: null,
                TriggerValue: null,
                Acknowledged: false,
                CreatedAt: stored.CreatedAt
            );
            Assert.Equal(expected, stored);
            Assert.Equal(type, createdJson.GetProperty("type").GetString());
            AssertAlertJson(expected, createdJson);
            Guid id = createdJson.GetProperty("id").GetGuid();

            // Act & Assert 2: the list holds exactly that alert.
            using HttpResponseMessage listed = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Get, listPath, null)
            );
            JsonElement[] results = await ReadResultsAsync(listed);
            Assert.Equal([id], results.Select(alert => alert.GetProperty("id").GetGuid()));

            // Act & Assert 3: disabling keeps the arming and answers with the stored snapshot.
            using HttpResponseMessage disabled = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Patch, $"{AlertsPath}/{id}", DisableBody)
            );
            await AssertStatusAsync(disabled, HttpStatusCode.OK);
            Alert disabledRow = Assert.IsType<Alert>(host.Alerts.Get(id));
            Assert.Equal(expected with { Enabled = false }, disabledRow);
            AssertAlertJson(disabledRow, await BrokerTestHost.ReadJsonAsync(disabled));

            // Act & Assert 4: enabling re-arms the alert under the next revision.
            using HttpResponseMessage rearmed = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Patch, $"{AlertsPath}/{id}", EnableBody)
            );
            await AssertStatusAsync(rearmed, HttpStatusCode.OK);
            Alert rearmedRow = Assert.IsType<Alert>(host.Alerts.Get(id));
            Assert.Equal(expected with { ArmingRevision = 2 }, rearmedRow);
            AssertAlertJson(rearmedRow, await BrokerTestHost.ReadJsonAsync(rearmed));

            // Act & Assert 5: delete answers 204 with no body.
            using HttpResponseMessage deleted = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Delete, $"{AlertsPath}/{id}", null)
            );
            await AssertStatusAsync(deleted, HttpStatusCode.NoContent);
            Assert.Empty(await deleted.Content.ReadAsStringAsync());
            Assert.Null(host.Alerts.Get(id));

            // Act & Assert 6: the emptied list is the bare envelope.
            using HttpResponseMessage emptied = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Get, listPath, null)
            );
            Assert.Empty(await ReadResultsAsync(emptied));
            Assert.Equal(EmptyResultsBody, await emptied.Content.ReadAsStringAsync());

            // Act & Assert 7: a second delete finds nothing.
            using HttpResponseMessage deletedAgain = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Delete, $"{AlertsPath}/{id}", null)
            );
            await BrokerTestHost.AssertErrorResponseAsync(deletedAgain, HttpStatusCode.NotFound);
        }

        [Theory]
        [InlineData(TargetPrice, "0.00000001")]
        [InlineData(TargetPrice, "9999999999.99999999")]
        [InlineData(ProfitLoss, "-9999999999.99999999")]
        public async Task CreateAlert_BoundaryThreshold_ShouldRoundTripExactly(
            string type,
            string thresholdToken
        )
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            decimal expected = decimal.Parse(thresholdToken, CultureInfo.InvariantCulture);

            // Act
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(
                    HttpMethod.Post,
                    AlertsPath,
                    CreateBody(fixture.AccountId, fixture.InstrumentId, type, Above, thresholdToken)
                )
            );

            // Assert: the token comes back verbatim and is stored without rounding.
            await AssertStatusAsync(response, HttpStatusCode.Created);
            JsonElement threshold = (await BrokerTestHost.ReadJsonAsync(response)).GetProperty(
                "threshold"
            );
            Assert.Equal(thresholdToken, threshold.GetRawText());
            Assert.Equal(expected, threshold.GetDecimal());
            Assert.Equal(expected, Assert.Single(host.Alerts.All()).Threshold);
        }

        [Theory]
        [InlineData(InvalidCreateCase.ThresholdExponent, CreateRejection.Binding)]
        [InlineData(InvalidCreateCase.ThresholdElevenIntegerDigits, CreateRejection.Binding)]
        [InlineData(InvalidCreateCase.ThresholdNineFractionalDigits, CreateRejection.Binding)]
        [InlineData(InvalidCreateCase.MissingAccountId, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.MissingInstrumentId, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.LowercaseType, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.UnknownType, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.MissingType, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.LowercaseDirection, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.MissingDirection, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.MissingThreshold, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.TargetPriceZeroThreshold, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.TargetPriceNegativeThreshold, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.ProfitLossUnheldInstrument, CreateRejection.Rule)]
        [InlineData(InvalidCreateCase.ProfitLossZeroQuantityHolding, CreateRejection.Rule)]
        public async Task CreateAlert_InvalidInput_ShouldReturn400(
            InvalidCreateCase invalidCase,
            CreateRejection rejection
        )
        {
            // Arrange: the account and instrument exist, so only the row's rule can reject.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            decimal? heldQuantity = invalidCase switch
            {
                InvalidCreateCase.ProfitLossUnheldInstrument => null,
                InvalidCreateCase.ProfitLossZeroQuantityHolding => 0m,
                _ => HeldQuantity,
            };
            AccountFixture fixture = SeedAccount(host, heldQuantity);

            // Act
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(
                    HttpMethod.Post,
                    AlertsPath,
                    InvalidCreateBody(invalidCase, fixture)
                )
            );

            // Assert
            if (rejection == CreateRejection.Binding)
            {
                await AssertBindingProblemAsync(response);
            }
            else
            {
                await BrokerTestHost.AssertErrorResponseAsync(response, HttpStatusCode.BadRequest);
            }
            Assert.Equal(0, host.Alerts.CallCount(FakeAlertRepositoryMethod.Create));
            Assert.Empty(host.Alerts.All());
        }

        [Theory]
        [InlineData(UnknownReference.Account)]
        [InlineData(UnknownReference.Instrument)]
        public async Task CreateAlert_UnknownReference_ShouldReturn404(UnknownReference reference)
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            Guid accountId =
                reference == UnknownReference.Account ? Guid.NewGuid() : fixture.AccountId;
            Guid instrumentId =
                reference == UnknownReference.Instrument ? Guid.NewGuid() : fixture.InstrumentId;

            // Act
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Post, AlertsPath, CreateBody(accountId, instrumentId))
            );

            // Assert
            await BrokerTestHost.AssertErrorResponseAsync(response, HttpStatusCode.NotFound);
            Assert.Equal(0, host.Alerts.CallCount(FakeAlertRepositoryMethod.Create));
            Assert.Empty(host.Alerts.All());
        }

        // Both references pass the checks, then the create RPC fails as the real repository
        // reports it. NotFound is a reference removed before the insert: db-adapter does not say
        // which one, so the 404 names both. Any other status is a dependency failure. The
        // message is a format whose {0} is the account id and {1} the instrument id.
        [Theory]
        [InlineData(
            StatusCode.NotFound,
            HttpStatusCode.NotFound,
            "Account {0} or instrument {1} not found"
        )]
        [InlineData(
            StatusCode.Unavailable,
            HttpStatusCode.ServiceUnavailable,
            "Database is unavailable"
        )]
        public async Task CreateAlert_CreateRpcFailsAfterChecks_ShouldMapStatus(
            StatusCode rpcStatus,
            HttpStatusCode expected,
            string messageFormat
        )
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            string diagnostic = $"Db Adapter call error in \"CreateAsync\" method: {rpcStatus}";
            host.Alerts.ThrowOnNext(
                FakeAlertRepositoryMethod.Create,
                new DbException(diagnostic, new RpcException(new Status(rpcStatus, diagnostic)))
            );

            // Act
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(
                    HttpMethod.Post,
                    AlertsPath,
                    CreateBody(fixture.AccountId, fixture.InstrumentId)
                )
            );

            // Assert: the create ran once after the checks, and nothing was stored.
            await BrokerTestHost.AssertErrorResponseAsync(response, expected);
            JsonElement error = await BrokerTestHost.ReadJsonAsync(response);
            Assert.Equal(
                string.Format(
                    CultureInfo.InvariantCulture,
                    messageFormat,
                    fixture.AccountId,
                    fixture.InstrumentId
                ),
                error.GetProperty("message").GetString()
            );
            Assert.Equal(1, host.Alerts.CallCount(FakeAlertRepositoryMethod.Create));
            Assert.Empty(host.Alerts.All());
        }

        [Theory]
        [InlineData(AlertEndpoint.List)]
        [InlineData(AlertEndpoint.Notifications)]
        public async Task ListEndpoints_UnknownAccount_ShouldReturn404(AlertEndpoint endpoint)
        {
            // Arrange: an alert under an id with no balance row, which makes it unknown.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            Guid unknownAccountId = Guid.NewGuid();
            host.Alerts.Seed(ArmedAlert(unknownAccountId, Guid.NewGuid(), CreatedTime));

            // Act
            using HttpResponseMessage response = await SendToEndpointAsync(
                host,
                endpoint,
                unknownAccountId,
                Guid.NewGuid(),
                Guid.NewGuid()
            );

            // Assert: the account check answers before any alert is listed.
            await BrokerTestHost.AssertErrorResponseAsync(response, HttpStatusCode.NotFound);
            Assert.Equal(0, host.Alerts.ListCallCount);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("""{"enabled":null}""")]
        public async Task UpdateAlert_MissingEnabled_ShouldReturn400(string body)
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            Alert seeded = ArmedAlert(fixture.AccountId, fixture.InstrumentId, CreatedTime);
            host.Alerts.Seed(seeded);

            // Act
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Patch, $"{AlertsPath}/{seeded.Id}", body)
            );

            // Assert: a missing value never defaults to false, so the row is untouched.
            await BrokerTestHost.AssertErrorResponseAsync(response, HttpStatusCode.BadRequest);
            Assert.Equal(seeded, host.Alerts.Get(seeded.Id));
            Assert.Equal(0, host.Alerts.CallCount(FakeAlertRepositoryMethod.UpdateEnabled));
        }

        [Theory]
        [InlineData(AlertEndpoint.UpdateEnabled)]
        [InlineData(AlertEndpoint.Delete)]
        [InlineData(AlertEndpoint.Acknowledge)]
        public async Task AlertById_UnknownAlert_ShouldReturn404(AlertEndpoint endpoint)
        {
            // Arrange: a stored alert that the random id does not name.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            Alert seeded = ArmedAlert(fixture.AccountId, fixture.InstrumentId, CreatedTime);
            host.Alerts.Seed(seeded);

            // Act
            using HttpResponseMessage response = await SendToEndpointAsync(
                host,
                endpoint,
                fixture.AccountId,
                fixture.InstrumentId,
                Guid.NewGuid()
            );

            // Assert
            await BrokerTestHost.AssertErrorResponseAsync(response, HttpStatusCode.NotFound);
            Assert.Equal([seeded], host.Alerts.All());
        }

        [Theory]
        [InlineData(AlertEndpoint.Create, FakeAlertRepositoryMethod.Create)]
        [InlineData(AlertEndpoint.List, FakeAlertRepositoryMethod.List)]
        [InlineData(AlertEndpoint.Notifications, FakeAlertRepositoryMethod.List)]
        [InlineData(AlertEndpoint.UpdateEnabled, FakeAlertRepositoryMethod.UpdateEnabled)]
        [InlineData(AlertEndpoint.Delete, FakeAlertRepositoryMethod.Get)]
        [InlineData(AlertEndpoint.Delete, FakeAlertRepositoryMethod.Delete)]
        [InlineData(AlertEndpoint.Acknowledge, FakeAlertRepositoryMethod.Get)]
        [InlineData(AlertEndpoint.Acknowledge, FakeAlertRepositoryMethod.Acknowledge)]
        public async Task AlertEndpoints_DbAdapterFails_ShouldReturn503(
            AlertEndpoint endpoint,
            FakeAlertRepositoryMethod failingMethod
        )
        {
            // Arrange: every reference exists, so the injected failure is the only fault.
            const string diagnostic = "Db Adapter call error: simulated outage";
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            Alert seeded = ArmedAlert(fixture.AccountId, fixture.InstrumentId, CreatedTime);
            host.Alerts.Seed(seeded);
            host.Alerts.ThrowOnNext(failingMethod, new DbException(diagnostic));

            // Act
            using HttpResponseMessage response = await SendToEndpointAsync(
                host,
                endpoint,
                fixture.AccountId,
                fixture.InstrumentId,
                seeded.Id
            );

            // Assert: the failure reached the call it was injected into, and its raw diagnostic
            // text is absent from the HTTP response.
            await BrokerTestHost.AssertErrorResponseAsync(
                response,
                HttpStatusCode.ServiceUnavailable
            );
            Assert.DoesNotContain(diagnostic, await response.Content.ReadAsStringAsync());
            Assert.Equal(1, host.Alerts.CallCount(failingMethod));
        }

        [Theory]
        [InlineData(AlertEndpoint.Create, FakeAlertRepositoryMethod.Create)]
        [InlineData(AlertEndpoint.List, FakeAlertRepositoryMethod.List)]
        [InlineData(AlertEndpoint.Notifications, FakeAlertRepositoryMethod.List)]
        [InlineData(AlertEndpoint.UpdateEnabled, FakeAlertRepositoryMethod.UpdateEnabled)]
        [InlineData(AlertEndpoint.Delete, FakeAlertRepositoryMethod.Delete)]
        [InlineData(AlertEndpoint.Acknowledge, FakeAlertRepositoryMethod.Acknowledge)]
        public async Task AlertEndpoints_UnexpectedFailureInDevelopment_ShouldReturnGeneric500(
            AlertEndpoint endpoint,
            FakeAlertRepositoryMethod failingMethod
        )
        {
            // Arrange: every reference exists, so the injected failure, an exception no status
            // maps, is the only fault, on a host that installs the developer exception page as
            // the broker image does.
            InvalidOperationException failure = new($"internal-detail-{Guid.NewGuid():N}");
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.DevelopmentEnvironment = true
            );
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            Alert seeded = ArmedAlert(fixture.AccountId, fixture.InstrumentId, CreatedTime);
            host.Alerts.Seed(seeded);
            host.Alerts.ThrowOnNext(failingMethod, failure);

            // Act
            using HttpResponseMessage response = await SendToEndpointAsync(
                host,
                endpoint,
                fixture.AccountId,
                fixture.InstrumentId,
                seeded.Id
            );

            // Assert
            await BrokerTestHost.AssertInternalErrorAsync(response, failure);
        }

        [Fact]
        public async Task CreateAlert_BalanceReadFails_ShouldReturn503WithoutLoggingDriverDetail()
        {
            // Arrange: the existing balance read, the create's account check, fails as
            // GrpcHelper reports it, with a driver diagnostic that names a database login.
            string marker = $"driver-diagnostic-{Guid.NewGuid():N}";
            RpcException driverError = new(
                new Status(
                    StatusCode.Unknown,
                    $"login error: Login failed for user '{marker}' at db:1433"
                )
            );
            Mock<IBalanceRepository> balances = new();
            balances
                .Setup(repository => repository.GetBalanceOfAccountAsync(It.IsAny<Guid>()))
                .Returns(
                    () =>
                        GrpcHelper.ExecuteAsync(
                            () => Task.FromException<Balance?>(driverError),
                            nameof(IBalanceRepository.GetBalanceOfAccountAsync)
                        )
                );
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.ConfigureServices = services => services.AddSingleton(balances.Object)
            );
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);

            // Act
            using HttpResponseMessage response = await SendToEndpointAsync(
                host,
                AlertEndpoint.Create,
                fixture.AccountId,
                fixture.InstrumentId,
                Guid.NewGuid()
            );

            // Assert: nothing is stored; the body and the log line name no driver detail, and
            // the line keeps the failing call and its gRPC status.
            await BrokerTestHost.AssertErrorResponseAsync(
                response,
                HttpStatusCode.ServiceUnavailable
            );
            JsonElement body = await BrokerTestHost.ReadJsonAsync(response);
            Assert.Equal("Database is unavailable", body.GetProperty("message").GetString());
            Assert.Empty(host.Alerts.All());
            LogEntry handled = Assert.Single(host.Logs.ByCategory<BrokerExceptionFilter>());
            Assert.Equal(
                "Exception handled with status [503]: (DbException: db-adapter call "
                    + "[GetBalanceOfAccountAsync] failed with status [Unknown])",
                handled.Message
            );
            AssertNoLogEntryContains(host.Logs, marker);

            // Neither the rendered message, nor any structured field, nor the exception of any
            // entry holds the text.
            static void AssertNoLogEntryContains(RecordingLogSink logs, string text)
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
                        AssertLoggedExceptionOmits(entry.Exception, text);
                    }
                );
            }

            // A logging provider renders a logged exception through ToString(), which covers
            // every inner exception and aggregate entry. A custom message can leave a gRPC status
            // detail or debug exception out of that rendering, so each exception of the chain is
            // also searched: its message, and for an RpcException its status detail and debug
            // exception.
            static void AssertLoggedExceptionOmits(Exception? exception, string text)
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
        }

        [Fact]
        public async Task ListAlerts_TwoAlerts_ShouldReturnNewestFirst()
        {
            // Arrange: two alerts created at the same time, plus one older and one newer, separate
            // creation-time order from the id tie-break. The repository answers in neither
            // creation-time nor id order, so the broker's own sort, not repository order or id
            // order alone, yields newest, tiedHigherId, tiedLowerId, oldest. The strict mock
            // answers only the two list calls, the empty account's with nothing.
            Mock<IAlertRepository> repository = new(MockBehavior.Strict);
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.ConfigureServices = services => services.AddSingleton(repository.Object)
            );
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            AccountFixture emptyAccount = SeedAccount(host, null);
            Alert newest = ArmedAlert(
                fixture.AccountId,
                fixture.InstrumentId,
                CreatedTime.AddMinutes(2),
                new Guid("e3000000-0000-4000-8000-000000000001")
            );
            Alert tiedHigherId = ArmedAlert(
                fixture.AccountId,
                fixture.InstrumentId,
                CreatedTime.AddMinutes(1),
                new Guid("e3000000-0000-4000-8000-000000000003")
            );
            Alert tiedLowerId = ArmedAlert(
                fixture.AccountId,
                fixture.InstrumentId,
                CreatedTime.AddMinutes(1),
                new Guid("e3000000-0000-4000-8000-000000000002")
            );
            Alert oldest = ArmedAlert(
                fixture.AccountId,
                fixture.InstrumentId,
                CreatedTime,
                new Guid("e3000000-0000-4000-8000-000000000004")
            );
            Alert[] repositoryOrder = [tiedLowerId, oldest, tiedHigherId, newest];
            repository
                .Setup(alerts =>
                    alerts.ListAsync(
                        fixture.AccountId,
                        false,
                        false,
                        false,
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync(repositoryOrder);
            repository
                .Setup(alerts =>
                    alerts.ListAsync(
                        emptyAccount.AccountId,
                        false,
                        false,
                        false,
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync(Array.Empty<Alert>());
            Alert[] expected = [newest, tiedHigherId, tiedLowerId, oldest];

            // Act
            using HttpResponseMessage listed = await SendAsync(
                host,
                new AlertRequest(
                    HttpMethod.Get,
                    $"{AlertsPath}?accountId={fixture.AccountId}",
                    null
                )
            );
            using HttpResponseMessage emptied = await SendAsync(
                host,
                new AlertRequest(
                    HttpMethod.Get,
                    $"{AlertsPath}?accountId={emptyAccount.AccountId}",
                    null
                )
            );

            // Assert: every alert, creation time descending and then id descending; the empty
            // account's list is the bare envelope; both lists came from the repository above.
            JsonElement[] results = await ReadResultsAsync(listed);
            Assert.Equal(
                expected.Select(alert => alert.Id),
                results.Select(result => result.GetProperty("id").GetGuid())
            );
            for (int index = 0; index < expected.Length; index++)
            {
                AssertAlertJson(expected[index], results[index]);
            }
            Assert.Empty(await ReadResultsAsync(emptied));
            Assert.Equal(EmptyResultsBody, await emptied.Content.ReadAsStringAsync());
            repository.VerifyAll();
        }

        [Theory]
        [InlineData(false, "true")]
        [InlineData(true, "false")]
        [InlineData(true)]
        // Any case and surrounding whitespace still spell a boolean.
        [InlineData(false, "TRUE")]
        [InlineData(true, "%20false%20")]
        // Repeated boolean values bind the first one.
        [InlineData(false, "true", "true")]
        [InlineData(true, "false", "true")]
        public async Task ListNotifications_UnacknowledgedFilter_ShouldApply(
            bool includesAcknowledged,
            params string[] unacknowledged
        )
        {
            // Arrange: four triggered alerts whose trigger order, newest first, is latest,
            // acknowledgedAlert, disabledAlert, earliest. They are stored earliest trigger first,
            // so a list left in storage order comes out reversed. Neither creation time nor id,
            // ascending or descending, puts all four or the three unacknowledged ones in trigger
            // order, so sorting by either fails. armedAlert, the newest created, has never
            // triggered, so a list that ignores the trigger filter shows it.
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            DateTimeOffset firstTrigger = CreatedTime.AddHours(1);
            Alert earliest = TriggeredFixtureAlert(
                fixture,
                new Guid("e4000000-0000-4000-8000-000000000001"),
                CreatedTime.AddMinutes(2),
                firstTrigger,
                101m
            );
            Alert disabledAlert = TriggeredFixtureAlert(
                fixture,
                new Guid("e4000000-0000-4000-8000-000000000004"),
                CreatedTime,
                firstTrigger.AddMinutes(1),
                102.5m
            ) with
            {
                ArmingRevision = 2,
            };
            Alert acknowledgedAlert = TriggeredFixtureAlert(
                fixture,
                new Guid("e4000000-0000-4000-8000-000000000002"),
                CreatedTime.AddMinutes(3),
                firstTrigger.AddMinutes(2),
                105.5m
            ) with
            {
                Acknowledged = true,
            };
            Alert latest = TriggeredFixtureAlert(
                fixture,
                new Guid("e4000000-0000-4000-8000-000000000003"),
                CreatedTime.AddMinutes(1),
                firstTrigger.AddMinutes(3),
                110m
            );
            Alert armedAlert = ArmedAlert(
                fixture.AccountId,
                fixture.InstrumentId,
                CreatedTime.AddMinutes(4)
            );
            host.Alerts.Seed(earliest)
                .Seed(disabledAlert)
                .Seed(acknowledgedAlert)
                .Seed(latest)
                .Seed(armedAlert);
            Alert disabled = disabledAlert with { Enabled = false };
            string path = NotificationsPath(fixture.AccountId, unacknowledged);
            Alert[] expected = includesAcknowledged
                ? [latest, acknowledgedAlert, disabled, earliest]
                : [latest, disabled, earliest];

            // Act & Assert 1: disabling a triggered, unacknowledged alert over HTTP answers with
            // its trigger time, trigger value, acknowledgement and arming revision unchanged.
            using HttpResponseMessage patched = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Patch, $"{AlertsPath}/{disabledAlert.Id}", DisableBody)
            );
            await AssertStatusAsync(patched, HttpStatusCode.OK);
            AssertAlertJson(disabled, await BrokerTestHost.ReadJsonAsync(patched));

            // Act 2
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Get, path, null)
            );

            // Assert 2: exactly the expected notifications, in trigger order. The disabled alert
            // stays listed, so a list that drops disabled alerts fails; each item carries its
            // trigger data, its arming revision and its enabled state.
            JsonElement[] results = await ReadResultsAsync(response);
            Assert.Equal(
                expected.Select(alert => alert.Id),
                results.Select(result => result.GetProperty("id").GetGuid())
            );
            for (int index = 0; index < expected.Length; index++)
            {
                AssertAlertJson(expected[index], results[index]);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AcknowledgeAlert_State_ShouldReturn204(bool triggered)
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            Alert armed = ArmedAlert(fixture.AccountId, fixture.InstrumentId, CreatedTime);
            Alert seeded = triggered
                ? armed with
                {
                    TriggeredAt = CreatedTime.AddHours(1),
                    TriggerValue = 101.25m,
                }
                : armed;
            host.Alerts.Seed(seeded);

            // Act
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Post, $"{AlertsPath}/{seeded.Id}/acknowledge", null)
            );

            // Assert: the write is sent whatever the read showed, since db-adapter decides from
            // the row at the write. An arming that has not triggered is left as it was, so a
            // future trigger is never acknowledged in advance.
            await AssertStatusAsync(response, HttpStatusCode.NoContent);
            Assert.Empty(await response.Content.ReadAsStringAsync());
            Assert.Equal(1, host.Alerts.CallCount(FakeAlertRepositoryMethod.Acknowledge));
            Alert expected = triggered ? seeded with { Acknowledged = true } : seeded;
            Assert.Equal(expected, host.Alerts.Get(seeded.Id));
        }

        [Fact]
        public async Task AcknowledgeAlert_TriggeredAfterRead_ShouldAcknowledgeCurrentArming()
        {
            // Arrange: the broker's read sees the armed row, then a trigger of that arming
            // commits through the fake's conditional write before the broker's acknowledge write.
            const decimal triggerValue = 100.5m;
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync(options =>
                options.ConfigureServices = services =>
                    services
                        .AddSingleton(provider => new TriggerAfterReadAlertRepository(
                            provider.GetRequiredService<FakeAlertRepository>(),
                            triggerValue
                        ))
                        .AddSingleton<IAlertRepository>(provider =>
                            provider.GetRequiredService<TriggerAfterReadAlertRepository>()
                        )
            );
            host.Flag.SetEnabled(true);
            AccountFixture fixture = SeedAccount(host, HeldQuantity);
            Alert seeded = ArmedAlert(fixture.AccountId, fixture.InstrumentId, CreatedTime);
            host.Alerts.Seed(seeded);

            // Act
            using HttpResponseMessage response = await SendAsync(
                host,
                new AlertRequest(HttpMethod.Post, $"{AlertsPath}/{seeded.Id}/acknowledge", null)
            );

            // Assert: the read returned the untriggered row and the trigger committed after it,
            // yet the one write acknowledged that trigger at the same arming, because the
            // decision follows the row at the write, not the broker's read.
            await AssertStatusAsync(response, HttpStatusCode.NoContent);
            Assert.Empty(await response.Content.ReadAsStringAsync());
            TriggerAfterReadAlertRepository racing =
                host.Services.GetRequiredService<TriggerAfterReadAlertRepository>();
            Assert.Equal(seeded, racing.Read);
            Assert.Equal(
                [new AlertTriggerCall(seeded.Id, seeded.ArmingRevision, triggerValue, true)],
                host.Alerts.TriggerCalls
            );
            Alert? triggeredRow = racing.Committed;
            Assert.NotNull(triggeredRow);
            Assert.NotNull(triggeredRow.TriggeredAt);
            Assert.Equal(1, host.Alerts.CallCount(FakeAlertRepositoryMethod.Acknowledge));
            Assert.Equal(
                seeded with
                {
                    TriggeredAt = triggeredRow.TriggeredAt,
                    TriggerValue = triggerValue,
                    Acknowledged = true,
                },
                host.Alerts.Get(seeded.Id)
            );
        }

        // The host's fake behind a read that, once it has its snapshot and before it returns,
        // triggers the arming it read through the fake's conditional write, as an evaluator
        // committing between an acknowledge's read and its write would. Every other call goes to
        // the fake unchanged.
        private sealed class TriggerAfterReadAlertRepository(
            FakeAlertRepository store,
            decimal racingTriggerValue
        ) : IAlertRepository
        {
            private Alert? _read;
            private Alert? _committed;

            // The row the read returned, taken before the trigger.
            public Alert? Read => Volatile.Read(ref _read);

            // The row as the trigger committed it; null until a trigger succeeds.
            public Alert? Committed => Volatile.Read(ref _committed);

            public Task<Alert> CreateAsync(
                Guid accountId,
                AlertType type,
                Guid instrumentId,
                AlertDirection direction,
                decimal threshold,
                CancellationToken cancellationToken = default
            )
            {
                return store.CreateAsync(
                    accountId,
                    type,
                    instrumentId,
                    direction,
                    threshold,
                    cancellationToken
                );
            }

            public Task<IReadOnlyList<Alert>> ListAsync(
                Guid? accountId,
                bool armedOnly,
                bool triggeredOnly,
                bool unacknowledgedOnly,
                CancellationToken cancellationToken = default
            )
            {
                return store.ListAsync(
                    accountId,
                    armedOnly,
                    triggeredOnly,
                    unacknowledgedOnly,
                    cancellationToken
                );
            }

            public async Task<Alert?> GetAlertAsync(
                Guid id,
                CancellationToken cancellationToken = default
            )
            {
                Alert? read = await store.GetAlertAsync(id, cancellationToken);
                Volatile.Write(ref _read, read);
                if (
                    read is not null
                    && await store.TriggerAsync(
                        id,
                        read.ArmingRevision,
                        racingTriggerValue,
                        cancellationToken
                    )
                )
                {
                    Volatile.Write(ref _committed, store.Get(id));
                }
                return read;
            }

            public Task<Alert?> UpdateEnabledAsync(
                Guid id,
                bool enabled,
                CancellationToken cancellationToken = default
            )
            {
                return store.UpdateEnabledAsync(id, enabled, cancellationToken);
            }

            public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
            {
                return store.DeleteAsync(id, cancellationToken);
            }

            public Task<bool> AcknowledgeAsync(
                Guid id,
                CancellationToken cancellationToken = default
            )
            {
                return store.AcknowledgeAsync(id, cancellationToken);
            }

            public Task<bool> TriggerAsync(
                Guid id,
                int armingRevision,
                decimal triggerValue,
                CancellationToken cancellationToken = default
            )
            {
                return store.TriggerAsync(id, armingRevision, triggerValue, cancellationToken);
            }
        }

        // Calls the controller directly, not over HTTP: MVC binds an action's CancellationToken
        // parameter to the request's abort token, and this proves each action forwards that exact
        // token. The strict mock answers only a call that carries it, so an action that drops or
        // replaces the token fails.
        [Theory]
        [InlineData(AlertEndpoint.Create)]
        [InlineData(AlertEndpoint.List)]
        [InlineData(AlertEndpoint.Notifications)]
        [InlineData(AlertEndpoint.UpdateEnabled)]
        [InlineData(AlertEndpoint.Delete)]
        [InlineData(AlertEndpoint.Acknowledge)]
        public async Task AlertEndpoints_RequestToken_ShouldReachServiceCall(AlertEndpoint endpoint)
        {
            // Arrange
            using CancellationTokenSource request = new();
            CancellationToken token = request.Token;
            Mock<IAlertService> service = new(MockBehavior.Strict);
            AlertController controller = new(service.Object);
            Alert alert = ArmedAlert(Guid.NewGuid(), Guid.NewGuid(), CreatedTime);
            Guid accountId = alert.AccountId;
            Guid alertId = alert.Id;
            AlertDTO result = AlertMapper.ToDto(alert);
            CreateAlertDTO createRequest = new();
            UpdateAlertDTO updateRequest = new() { Enabled = true };
            Func<Task> act;
            switch (endpoint)
            {
                case AlertEndpoint.Create:
                    service
                        .Setup(alerts => alerts.CreateAlertAsync(createRequest, token))
                        .ReturnsAsync(result);
                    act = () => controller.CreateAlert(createRequest, token);
                    break;
                case AlertEndpoint.List:
                    service
                        .Setup(alerts => alerts.GetAlertsAsync(accountId, token))
                        .ReturnsAsync(Array.Empty<AlertDTO>());
                    act = () => controller.GetAlerts(accountId, token);
                    break;
                case AlertEndpoint.Notifications:
                    service
                        .Setup(alerts => alerts.GetNotificationsAsync(accountId, true, token))
                        .ReturnsAsync(Array.Empty<AlertDTO>());
                    act = () => controller.GetNotifications(accountId, true, token);
                    break;
                case AlertEndpoint.UpdateEnabled:
                    service
                        .Setup(alerts => alerts.UpdateEnabledAsync(alertId, updateRequest, token))
                        .ReturnsAsync(result);
                    act = () => controller.UpdateAlert(alertId, updateRequest, token);
                    break;
                case AlertEndpoint.Delete:
                    service
                        .Setup(alerts => alerts.DeleteAlertAsync(alertId, token))
                        .Returns(Task.CompletedTask);
                    act = () => controller.DeleteAlert(alertId, token);
                    break;
                case AlertEndpoint.Acknowledge:
                    service
                        .Setup(alerts => alerts.AcknowledgeAlertAsync(alertId, token))
                        .Returns(Task.CompletedTask);
                    act = () => controller.AcknowledgeAlert(alertId, token);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint, null);
            }

            // Act: bounded, so an action that never completes fails the row instead of hanging.
            await act().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert: the action's one service call carried the request's token.
            service.VerifyAll();
            service.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(nameof(AlertController.CreateAlert))]
        [InlineData(nameof(AlertController.UpdateAlert))]
        public async Task AlertWriteAction_BadRequestMetadata_ShouldNameRuleAndBindingBodies(
            string actionName
        )
        {
            // Arrange
            await using BrokerTestHost host = await BrokerTestHost.StartComposedAsync();
            IApiDescriptionGroupCollectionProvider explorer =
                host.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>();

            // Act
            ApiDescription action = Assert.Single(
                explorer.ApiDescriptionGroups.Items.SelectMany(group => group.Items),
                description =>
                    description.ActionDescriptor is ControllerActionDescriptor controllerAction
                    && (controllerAction.ControllerTypeInfo.AsType() == typeof(AlertController))
                    && (controllerAction.ActionName == actionName)
            );

            // Assert: ApiExplorer keeps one response type per status code, so the 400 entry
            // carries the rule body as its type and names the binding problem body as well.
            ApiResponseType badRequest = Assert.Single(
                action.SupportedResponseTypes,
                response => response.StatusCode == (int)HttpStatusCode.BadRequest
            );
            Assert.Equal(typeof(ErrorResponse), badRequest.Type);
            Assert.Contains(
                nameof(ErrorResponse),
                badRequest.Description,
                StringComparison.Ordinal
            );
            Assert.Contains(
                nameof(ValidationProblemDetails),
                badRequest.Description,
                StringComparison.Ordinal
            );
            Assert.Contains(
                "application/problem+json",
                badRequest.Description,
                StringComparison.Ordinal
            );
        }

        private static AccountFixture SeedAccount(BrokerTestHost host, decimal? heldQuantity)
        {
            Guid accountId = Guid.NewGuid();
            Guid instrumentId = Guid.NewGuid();
            host.Balances.AddBalance(new Balance(accountId, 1000));
            host.Instruments.AddInstrument(
                new Instrument(instrumentId, ProductId, "C1", "Alpha", "d")
            );
            if (heldQuantity is decimal quantity)
            {
                host.Instruments.AddOwned(new OwnedInstrument(accountId, instrumentId, quantity));
            }
            return new AccountFixture(accountId, instrumentId);
        }

        private static Alert ArmedAlert(
            Guid accountId,
            Guid instrumentId,
            DateTimeOffset createdAt,
            Guid? id = null
        )
        {
            return new Alert(
                Id: id ?? Guid.NewGuid(),
                AccountId: accountId,
                InstrumentId: instrumentId,
                Type: AlertType.TARGET_PRICE,
                Direction: AlertDirection.ABOVE,
                Threshold: 100m,
                Enabled: true,
                ArmingRevision: 1,
                TriggeredAt: null,
                TriggerValue: null,
                Acknowledged: false,
                CreatedAt: createdAt
            );
        }

        // An enabled, unacknowledged alert of the fixture account whose first arming triggered.
        private static Alert TriggeredFixtureAlert(
            AccountFixture fixture,
            Guid id,
            DateTimeOffset createdAt,
            DateTimeOffset triggeredAt,
            decimal triggerValue
        )
        {
            return ArmedAlert(fixture.AccountId, fixture.InstrumentId, createdAt, id) with
            {
                TriggeredAt = triggeredAt,
                TriggerValue = triggerValue,
            };
        }

        /// <summary>
        /// A create body in which every <c>null</c> argument omits its member. The threshold is
        /// written verbatim as the JSON token, so a row controls the exact bytes bound.
        /// </summary>
        private static string CreateBody(
            Guid? accountId,
            Guid? instrumentId,
            string? type = TargetPrice,
            string? direction = Above,
            string? thresholdToken = "100"
        )
        {
            List<string> members = [];
            if (accountId is Guid account)
            {
                members.Add($"\"accountId\":\"{account}\"");
            }
            if (instrumentId is Guid instrument)
            {
                members.Add($"\"instrumentId\":\"{instrument}\"");
            }
            if (type is not null)
            {
                members.Add($"\"type\":{JsonSerializer.Serialize(type)}");
            }
            if (direction is not null)
            {
                members.Add($"\"direction\":{JsonSerializer.Serialize(direction)}");
            }
            if (thresholdToken is not null)
            {
                members.Add($"\"threshold\":{thresholdToken}");
            }
            return "{" + string.Join(",", members) + "}";
        }

        private static string InvalidCreateBody(
            InvalidCreateCase invalidCase,
            AccountFixture fixture
        )
        {
            Guid account = fixture.AccountId;
            Guid instrument = fixture.InstrumentId;
            return invalidCase switch
            {
                InvalidCreateCase.ThresholdExponent => CreateBody(
                    account,
                    instrument,
                    thresholdToken: "1e5"
                ),
                InvalidCreateCase.ThresholdElevenIntegerDigits => CreateBody(
                    account,
                    instrument,
                    thresholdToken: "10000000000"
                ),
                InvalidCreateCase.ThresholdNineFractionalDigits => CreateBody(
                    account,
                    instrument,
                    thresholdToken: "0.000000001"
                ),
                InvalidCreateCase.MissingAccountId => CreateBody(null, instrument),
                InvalidCreateCase.MissingInstrumentId => CreateBody(account, null),
                InvalidCreateCase.LowercaseType => CreateBody(account, instrument, "target_price"),
                InvalidCreateCase.UnknownType => CreateBody(account, instrument, "FOO"),
                InvalidCreateCase.MissingType => CreateBody(account, instrument, type: null),
                InvalidCreateCase.LowercaseDirection => CreateBody(
                    account,
                    instrument,
                    direction: "above"
                ),
                InvalidCreateCase.MissingDirection => CreateBody(
                    account,
                    instrument,
                    direction: null
                ),
                InvalidCreateCase.MissingThreshold => CreateBody(
                    account,
                    instrument,
                    thresholdToken: null
                ),
                InvalidCreateCase.TargetPriceZeroThreshold => CreateBody(
                    account,
                    instrument,
                    thresholdToken: "0"
                ),
                InvalidCreateCase.TargetPriceNegativeThreshold => CreateBody(
                    account,
                    instrument,
                    thresholdToken: "-1"
                ),
                InvalidCreateCase.ProfitLossUnheldInstrument
                or InvalidCreateCase.ProfitLossZeroQuantityHolding => CreateBody(
                    account,
                    instrument,
                    ProfitLoss
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(invalidCase), invalidCase, null),
            };
        }

        // The notifications path with one filter parameter per value, in order, each written
        // verbatim, already URL-encoded; no value leaves the filter out.
        private static string NotificationsPath(Guid accountId, params string[] unacknowledged)
        {
            return $"{AlertsPath}/notifications?accountId={accountId}"
                + string.Concat(unacknowledged.Select(value => $"&unacknowledged={value}"));
        }

        private static Task<HttpResponseMessage> SendToEndpointAsync(
            BrokerTestHost host,
            AlertEndpoint endpoint,
            Guid accountId,
            Guid instrumentId,
            Guid alertId
        )
        {
            AlertRequest request = endpoint switch
            {
                AlertEndpoint.Create => new(
                    HttpMethod.Post,
                    AlertsPath,
                    CreateBody(accountId, instrumentId)
                ),
                AlertEndpoint.List => new(
                    HttpMethod.Get,
                    $"{AlertsPath}?accountId={accountId}",
                    null
                ),
                AlertEndpoint.Notifications => new(
                    HttpMethod.Get,
                    $"{AlertsPath}/notifications?accountId={accountId}&unacknowledged=true",
                    null
                ),
                AlertEndpoint.UpdateEnabled => new(
                    HttpMethod.Patch,
                    $"{AlertsPath}/{alertId}",
                    EnableBody
                ),
                AlertEndpoint.Delete => new(HttpMethod.Delete, $"{AlertsPath}/{alertId}", null),
                AlertEndpoint.Acknowledge => new(
                    HttpMethod.Post,
                    $"{AlertsPath}/{alertId}/acknowledge",
                    null
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint, null),
            };
            return SendAsync(host, request);
        }

        private static Task<HttpResponseMessage> SendAsync(
            BrokerTestHost host,
            AlertRequest request
        )
        {
            return BrokerTestHost.SendJsonAsync(
                host.Client,
                request.Method,
                request.Path,
                request.Body
            );
        }

        private static int TotalAlertCalls(FakeAlertRepository alerts)
        {
            return Enum.GetValues<FakeAlertRepositoryMethod>().Sum(alerts.CallCount);
        }

        // A route endpoint answering as the liveness check does, carrying only the given
        // metadata, which is all the notifications routing policy reads.
        private static RouteEndpoint BuildRouteEndpoint(string pattern, params object[] metadata)
        {
            return new RouteEndpoint(
                context => context.Response.WriteAsync("OK"),
                RoutePatternFactory.Parse(pattern),
                0,
                new EndpointMetadataCollection(metadata),
                pattern
            );
        }

        // The descriptor MVC builds for an action, here OtherNotificationsController's.
        private static ControllerActionDescriptor OtherGetNotificationsAction()
        {
            TypeInfo controllerType = typeof(OtherNotificationsController).GetTypeInfo();
            return new ControllerActionDescriptor
            {
                ControllerName = "OtherNotifications",
                ActionName = nameof(OtherNotificationsController.GetNotifications),
                ControllerTypeInfo = controllerType,
                MethodInfo = Assert.Single(
                    controllerType.DeclaredMethods,
                    method => method.Name == nameof(OtherNotificationsController.GetNotifications)
                ),
            };
        }

        private static async Task AssertStatusAsync(
            HttpResponseMessage response,
            HttpStatusCode expected
        )
        {
            if (response.StatusCode != expected)
            {
                string body = await response.Content.ReadAsStringAsync();
                Assert.Fail(
                    $"Expected {(int)expected} {expected}, got {(int)response.StatusCode} "
                        + $"{response.StatusCode} with body [{body}]."
                );
            }
        }

        // The automatic [ApiController] answer to a binding failure, never an ErrorResponse.
        // Given the rejected parameter, it is the only key of the errors, and its messages are
        // exactly the expected ones, in order.
        private static async Task AssertBindingProblemAsync(
            HttpResponseMessage response,
            BindingError? rejected = null
        )
        {
            await AssertStatusAsync(response, HttpStatusCode.BadRequest);
            Assert.Equal(
                "application/problem+json",
                response.Content.Headers.ContentType?.MediaType
            );
            JsonElement problem = await BrokerTestHost.ReadJsonAsync(response);
            Assert.Equal((int)HttpStatusCode.BadRequest, problem.GetProperty("status").GetInt32());
            JsonElement errors = problem.GetProperty("errors");
            Assert.Equal(JsonValueKind.Object, errors.ValueKind);
            Assert.False(problem.TryGetProperty("statusCode", out _));
            if (rejected is not null)
            {
                Assert.Equal(
                    [rejected.Parameter],
                    errors.EnumerateObject().Select(error => error.Name)
                );
                Assert.Equal(
                    rejected.Messages,
                    errors
                        .GetProperty(rejected.Parameter)
                        .EnumerateArray()
                        .Select(message => message.GetString())
                );
            }
        }

        // A 200 list body: an object whose only member is the results array.
        private static async Task<JsonElement[]> ReadResultsAsync(HttpResponseMessage response)
        {
            await AssertStatusAsync(response, HttpStatusCode.OK);
            JsonElement body = await BrokerTestHost.ReadJsonAsync(response);
            Assert.Equal(["results"], body.EnumerateObject().Select(member => member.Name));
            JsonElement results = body.GetProperty("results");
            Assert.Equal(JsonValueKind.Array, results.ValueKind);
            return [.. results.EnumerateArray()];
        }

        // The response alert carries exactly the twelve camelCase members, each equal to the row.
        private static void AssertAlertJson(Alert expected, JsonElement actual)
        {
            Assert.Equal(
                AlertFieldNames.Order(StringComparer.Ordinal),
                actual.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal)
            );
            Assert.Equal(expected.Id, actual.GetProperty("id").GetGuid());
            Assert.Equal(expected.AccountId, actual.GetProperty("accountId").GetGuid());
            Assert.Equal(expected.InstrumentId, actual.GetProperty("instrumentId").GetGuid());
            Assert.Equal(expected.Type.ToString(), actual.GetProperty("type").GetString());
            Assert.Equal(
                expected.Direction.ToString(),
                actual.GetProperty("direction").GetString()
            );
            Assert.Equal(expected.Threshold, actual.GetProperty("threshold").GetDecimal());
            Assert.Equal(expected.Enabled, actual.GetProperty("enabled").GetBoolean());
            Assert.Equal(expected.ArmingRevision, actual.GetProperty("armingRevision").GetInt32());
            JsonElement triggeredAt = actual.GetProperty("triggeredAt");
            if (expected.TriggeredAt is DateTimeOffset expectedTriggeredAt)
            {
                Assert.Equal(expectedTriggeredAt, triggeredAt.GetDateTimeOffset());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, triggeredAt.ValueKind);
            }
            JsonElement triggerValue = actual.GetProperty("triggerValue");
            if (expected.TriggerValue is decimal expectedTriggerValue)
            {
                Assert.Equal(expectedTriggerValue, triggerValue.GetDecimal());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, triggerValue.ValueKind);
            }
            Assert.Equal(expected.Acknowledged, actual.GetProperty("acknowledged").GetBoolean());
            Assert.Equal(expected.CreatedAt, actual.GetProperty("createdAt").GetDateTimeOffset());
        }

        private sealed record AccountFixture(Guid AccountId, Guid InstrumentId);

        private sealed record AlertRequest(HttpMethod Method, string Path, string? Body);

        // Declares a GetNotifications action as AlertController does; private and abstract, so
        // MVC never discovers it as a controller.
        private abstract class OtherNotificationsController : ControllerBase
        {
            public abstract Task<AlertsResultDTO> GetNotifications(Guid accountId);
        }

        // A query parameter binding rejected, with the messages its model-state entry holds.
        private sealed record BindingError(string Parameter, string[] Messages);
    }
}
