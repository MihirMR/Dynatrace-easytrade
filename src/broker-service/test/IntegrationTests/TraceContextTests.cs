using System.Diagnostics;
using System.Net;
using System.Text.Json;
using EasyTrade.BrokerService.Entities.Alerts.Service;
using EasyTrade.BrokerService.Entities.Balances;
using EasyTrade.BrokerService.Entities.Balances.Repository;
using EasyTrade.BrokerService.Entities.Instruments;
using EasyTrade.BrokerService.Entities.Instruments.Repository;
using EasyTrade.BrokerService.Entities.Prices;
using EasyTrade.BrokerService.Test.Fakes;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.DependencyInjection;
// Aliased so db-adapter's wire types read as <Service>Grpc.<Type>; the generated namespaces
// also declare service types, such as AlertService, named like the broker's own.
using AlertGrpc = EasyTrade.DbAdapter.Alert.Grpc;
using BalanceGrpc = EasyTrade.DbAdapter.Balance.Grpc;
using CommonGrpc = EasyTrade.DbAdapter.Common.Grpc;
using InstrumentGrpc = EasyTrade.DbAdapter.Instrument.Grpc;
using TradeGrpc = EasyTrade.DbAdapter.Trade.Grpc;

namespace EasyTrade.BrokerService.Test.IntegrationTests
{
    /// <summary>
    /// Proves, at the receiving side, which W3C trace context the broker's existing clients send:
    /// the flag connector, the pricing connector and the shared db-adapter gRPC channel all point
    /// at a <see cref="StubHttpServer"/> that records every request's headers. The broker runs
    /// its shipped registrations with the real repositories, so db-adapter calls reach the
    /// stub's HTTP/2 listener, which answers each with <c>grpc-status</c> 12 unless the test
    /// gives that method a reply. Request rows come in two kinds. A fail-fast row leaves every
    /// method at status 12, so the request answers 503 after its first db-adapter call. A
    /// replied row has the stub answer every method of the endpoint's call chain with a valid
    /// message, so the request runs to its success status and makes each of its db-adapter
    /// calls. Every request row asserts the response status, the exact set of db-adapter
    /// methods called and the trace id of each recorded request. The armed evaluation cycle's
    /// <c>ListAlerts</c> alone is answered, with two armed alerts, so that the cycle goes on to
    /// fetch prices and evaluate them.
    /// </summary>
    /// <remarks>
    /// No <c>ActivityListener</c> and no tracing package is involved: ASP.NET Core hosting starts
    /// the request <c>Activity</c> parented to the inbound <c>traceparent</c>, and the HTTP and
    /// gRPC clients inject the current <c>Activity</c>'s context, and only when there is one.
    /// </remarks>
    [Collection(BrokerHostCollection.Name)]
    public class TraceContextTests
    {
        /// <summary>
        /// The outbound calls a broker request or an evaluation cycle is expected to cause.
        /// </summary>
        [Flags]
        public enum OutboundLeg
        {
            /// <summary>
            /// <c>GET /v1/flags/portfolio-insights-enabled</c> on the flag listener.
            /// </summary>
            Flag = 1,

            /// <summary>Any gRPC call on the stub's HTTP/2 listener.</summary>
            DbAdapter = 2,

            /// <summary><c>GET /v1/prices/latest</c> on the pricing listener.</summary>
            Price = 4,
        }

        // Every new endpoint reads the flag and then calls db-adapter.
        private const OutboundLeg FlagAndDbAdapter = OutboundLeg.Flag | OutboundLeg.DbAdapter;
        private const OutboundLeg AllLegs = FlagAndDbAdapter | OutboundLeg.Price;

        private const string TraceId = "0af7651916cd43dd8448eb211c80319c";
        private const string InboundTraceparent = "00-" + TraceId + "-b7ad6b7169203331-01";
        private const string TraceparentHeader = "traceparent";

        private const string AccountIdText = "3f2b8c1e-5a47-4d9b-8e21-6c0d4f7a9b13";
        private const string AlertIdText = "8d4e2f6a-1b3c-4e5f-9a7b-0c2d4e6f8a1b";
        private const string ProfitLossAlertIdText = "5c1e7a3b-9d2f-4b6e-8a0c-3f5d7b9e1a2c";
        private const string InstrumentIdText = "c0000000-0000-4000-8000-000000000001";

        private const string InsightsPath = "v1/portfolio/insights/" + AccountIdText;
        private const string AlertsPath = "v1/alerts";
        private const string AlertPath = AlertsPath + "/" + AlertIdText;
        private const string ListPath = AlertsPath + "?accountId=" + AccountIdText;
        private const string NotificationsPath =
            AlertsPath + "/notifications?accountId=" + AccountIdText + "&unacknowledged=true";
        private const string AcknowledgePath = AlertPath + "/acknowledge";

        // Passes every field rule, so the request reaches the account check on db-adapter.
        private const string CreateBody =
            "{\"accountId\":\""
            + AccountIdText
            + "\",\"type\":\"TARGET_PRICE\",\"instrumentId\":\""
            + InstrumentIdText
            + "\",\"direction\":\"ABOVE\",\"threshold\":100.5}";

        // The same create as a P/L alert. Its holding check adds a db-adapter GetOwnedInstruments
        // read: the account's owned-instrument rows need the instrument at a positive quantity.
        private const string CreateProfitLossBody =
            "{\"accountId\":\""
            + AccountIdText
            + "\",\"type\":\"PROFIT_LOSS\",\"instrumentId\":\""
            + InstrumentIdText
            + "\",\"direction\":\"ABOVE\",\"threshold\":5}";

        private const string EnableBody = "{\"enabled\":true}";

        // Ids the replied rows' instrument and position replies carry; the mappers parse both.
        private const string ProductIdText = "6a7b8c9d-0e1f-4a2b-9c3d-4e5f6a7b8c9d";
        private const string OwnedInstrumentIdText = "2e4f6a8c-0b1d-4e3f-8a5c-7e9b1d3f5a7c";

        // db-adapter methods as the wire names them, /package.Service/Method, so a renamed or
        // re-routed call fails the row that requires it.
        private const string ListAlertsRpc = "/easytrade.dbadapter.alert.AlertService/ListAlerts";
        private const string TriggerAlertRpc =
            "/easytrade.dbadapter.alert.AlertService/TriggerAlert";
        private const string OwnedInstrumentsRpc =
            "/easytrade.dbadapter.instrument.InstrumentService/GetOwnedInstruments";
        private const string AccountTradesRpc =
            "/easytrade.dbadapter.trade.TradeService/GetAccountTrades";
        private const string BalanceRpc =
            "/easytrade.dbadapter.balance.BalanceService/GetBalanceByAccountId";
        private const string InstrumentByIdRpc =
            "/easytrade.dbadapter.instrument.InstrumentService/GetInstrumentById";
        private const string AllInstrumentsRpc =
            "/easytrade.dbadapter.instrument.InstrumentService/GetAllInstruments";
        private const string CreateAlertRpc = "/easytrade.dbadapter.alert.AlertService/CreateAlert";
        private const string GetAlertRpc = "/easytrade.dbadapter.alert.AlertService/GetAlert";
        private const string UpdateAlertEnabledRpc =
            "/easytrade.dbadapter.alert.AlertService/UpdateAlertEnabled";
        private const string DeleteAlertRpc = "/easytrade.dbadapter.alert.AlertService/DeleteAlert";
        private const string AcknowledgeAlertRpc =
            "/easytrade.dbadapter.alert.AlertService/AcknowledgeAlert";

        private static readonly Guid AccountId = Guid.Parse(AccountIdText);
        private static readonly Guid InstrumentId = Guid.Parse(InstrumentIdText);
        private static readonly DateTimeOffset CreatedOn = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Bounds the wait for both schedulers' startup runs; no test sleeps.
        private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Every outbound flag, price and db-adapter request a broker request causes carries the
        /// inbound trace id. Each row names the status the request must answer and, in
        /// <paramref name="requiredRpcPaths"/>, the db-adapter methods it must call, which must
        /// also be the only ones it calls. Fail-fast rows leave every method at status 12, so
        /// each request answers 503 after its first db-adapter call. The
        /// <c>insights-price-leg</c> row replaces only the balance and instrument repositories
        /// with seeded fakes (<paramref name="seedHolding"/>): with every repository real the
        /// balance check fails before pricing, whereas with a known account holding 10 units the
        /// insights service starts the trades load (real gRPC), the names load and the
        /// latest-prices fetch together, so one request crosses all three legs. Replied rows
        /// (<paramref name="replied"/>) keep every repository real and have the stub answer each
        /// required method with a valid reply, so the request runs its whole call chain to its
        /// success status, and the calls past the first, such as the instrument reads and the
        /// alert create, list, delete and acknowledge calls, are checked as well.
        /// </summary>
        [Theory]
        [InlineData(
            "insights",
            "GET",
            InsightsPath,
            null,
            false,
            false,
            HttpStatusCode.ServiceUnavailable,
            FlagAndDbAdapter,
            BalanceRpc
        )]
        [InlineData(
            "create",
            "POST",
            AlertsPath,
            CreateBody,
            false,
            false,
            HttpStatusCode.ServiceUnavailable,
            FlagAndDbAdapter,
            BalanceRpc
        )]
        [InlineData(
            "list",
            "GET",
            ListPath,
            null,
            false,
            false,
            HttpStatusCode.ServiceUnavailable,
            FlagAndDbAdapter,
            BalanceRpc
        )]
        [InlineData(
            "notifications",
            "GET",
            NotificationsPath,
            null,
            false,
            false,
            HttpStatusCode.ServiceUnavailable,
            FlagAndDbAdapter,
            BalanceRpc
        )]
        [InlineData(
            "patch",
            "PATCH",
            AlertPath,
            EnableBody,
            false,
            false,
            HttpStatusCode.ServiceUnavailable,
            FlagAndDbAdapter,
            UpdateAlertEnabledRpc
        )]
        [InlineData(
            "delete",
            "DELETE",
            AlertPath,
            null,
            false,
            false,
            HttpStatusCode.ServiceUnavailable,
            FlagAndDbAdapter,
            GetAlertRpc
        )]
        [InlineData(
            "acknowledge",
            "POST",
            AcknowledgePath,
            null,
            false,
            false,
            HttpStatusCode.ServiceUnavailable,
            FlagAndDbAdapter,
            GetAlertRpc
        )]
        [InlineData(
            "insights-price-leg",
            "GET",
            InsightsPath,
            null,
            true,
            false,
            HttpStatusCode.ServiceUnavailable,
            AllLegs,
            AccountTradesRpc
        )]
        [InlineData(
            "insights-replied",
            "GET",
            InsightsPath,
            null,
            false,
            true,
            HttpStatusCode.OK,
            AllLegs,
            BalanceRpc,
            OwnedInstrumentsRpc,
            AllInstrumentsRpc,
            AccountTradesRpc
        )]
        [InlineData(
            "create-replied",
            "POST",
            AlertsPath,
            CreateBody,
            false,
            true,
            HttpStatusCode.Created,
            FlagAndDbAdapter,
            BalanceRpc,
            InstrumentByIdRpc,
            CreateAlertRpc
        )]
        [InlineData(
            "create-profit-loss-replied",
            "POST",
            AlertsPath,
            CreateProfitLossBody,
            false,
            true,
            HttpStatusCode.Created,
            FlagAndDbAdapter,
            BalanceRpc,
            InstrumentByIdRpc,
            OwnedInstrumentsRpc,
            CreateAlertRpc
        )]
        [InlineData(
            "list-replied",
            "GET",
            ListPath,
            null,
            false,
            true,
            HttpStatusCode.OK,
            FlagAndDbAdapter,
            BalanceRpc,
            ListAlertsRpc
        )]
        [InlineData(
            "notifications-replied",
            "GET",
            NotificationsPath,
            null,
            false,
            true,
            HttpStatusCode.OK,
            FlagAndDbAdapter,
            BalanceRpc,
            ListAlertsRpc
        )]
        [InlineData(
            "patch-replied",
            "PATCH",
            AlertPath,
            EnableBody,
            false,
            true,
            HttpStatusCode.OK,
            FlagAndDbAdapter,
            UpdateAlertEnabledRpc
        )]
        [InlineData(
            "delete-replied",
            "DELETE",
            AlertPath,
            null,
            false,
            true,
            HttpStatusCode.NoContent,
            FlagAndDbAdapter,
            GetAlertRpc,
            DeleteAlertRpc
        )]
        [InlineData(
            "acknowledge-replied",
            "POST",
            AcknowledgePath,
            null,
            false,
            true,
            HttpStatusCode.NoContent,
            FlagAndDbAdapter,
            GetAlertRpc,
            AcknowledgeAlertRpc
        )]
        public async Task Request_FixedTraceparent_ShouldReachEveryOutboundCall(
            string name,
            string method,
            string path,
            string? rawBody,
            bool seedHolding,
            bool replied,
            HttpStatusCode expectedStatus,
            OutboundLeg expectedLegs,
            params string[] requiredRpcPaths
        )
        {
            await using StubHttpServer stub = await StubHttpServer.StartAsync(
                enableGrpcListener: true
            );
            await using BrokerTestHost host = await StartHostAsync(
                stub,
                seedHolding,
                grpcReplies: replied ? RepliesFor(requiredRpcPaths, rawBody) : []
            );

            HttpStatusCode status;
            using (
                HttpResponseMessage response = await BrokerTestHost.SendJsonAsync(
                    host.Client,
                    new HttpMethod(method),
                    path,
                    rawBody,
                    [new KeyValuePair<string, string>(TraceparentHeader, InboundTraceparent)]
                )
            )
            {
                status = response.StatusCode;
            }

            IReadOnlyList<StubRecordedRequest> recorded = stub.Requests;
            string context =
                $"[{name}] {method} {path} answered {(int)status}. Recorded: {Describe(recorded)}";
            Assert.True(status == expectedStatus, $"Expected {(int)expectedStatus}. {context}");
            AssertLeg(recorded, expectedLegs, OutboundLeg.Flag, IsFlagRequest, context);
            AssertLeg(recorded, expectedLegs, OutboundLeg.DbAdapter, IsDbAdapterRequest, context);
            AssertLeg(recorded, expectedLegs, OutboundLeg.Price, IsPriceRequest, context);
            AssertExactRpcPaths(recorded, requiredRpcPaths, context);
            foreach (StubRecordedRequest request in recorded)
            {
                Assert.True(
                    string.Equals(TraceId, ReadTraceId(request), StringComparison.Ordinal),
                    $"{request.Listener} {request.Method} {request.Path} did not carry trace id "
                        + $"[{TraceId}]. {context}"
                );
            }
        }

        /// <summary>
        /// An evaluation cycle outside any request has no ambient <c>Activity</c>, so none of its
        /// flag, price and db-adapter requests carries a <c>traceparent</c>. Both rows run every
        /// repository real, over the stub's gRPC listener. In the <c>list-fails</c> row the flag
        /// read succeeds and <c>ListAlerts</c> reaches the gRPC stub, whose status 12 fails the
        /// cycle before pricing, so <see cref="AlertEvaluationOutcome.Failed"/> proves the
        /// db-adapter leg ran. In the <c>armed</c> row (<paramref name="listArmedAlerts"/>) the
        /// stub answers <c>ListAlerts</c>, and only it, with an armed target-price alert that its
        /// close of 101 crosses and an armed P/L alert on the same instrument, so the real price
        /// connector fetches the latest prices from the stub. Every other call still answers
        /// status 12: the target-price alert's <c>TriggerAlert</c> and the P/L alert's positions
        /// load, <c>GetOwnedInstruments</c> with <c>GetAccountTrades</c>, each fail their alert
        /// alone, so the cycle ends <see cref="AlertEvaluationOutcome.Completed"/> with both
        /// alerts failed and none triggered, which proves the price fetch returned prices.
        /// <paramref name="requiredRpcPaths"/> names the db-adapter methods a row must reach.
        /// </summary>
        [Theory]
        [InlineData("list-fails", false, AlertEvaluationOutcome.Failed, FlagAndDbAdapter)]
        [InlineData(
            "armed",
            true,
            AlertEvaluationOutcome.Completed,
            AllLegs,
            ListAlertsRpc,
            TriggerAlertRpc,
            OwnedInstrumentsRpc,
            AccountTradesRpc
        )]
        public async Task RunCycle_OutsideRequest_ShouldSendNoTraceparent(
            string name,
            bool listArmedAlerts,
            AlertEvaluationOutcome expectedOutcome,
            OutboundLeg expectedLegs,
            params string[] requiredRpcPaths
        )
        {
            await using StubHttpServer stub = await StubHttpServer.StartAsync(
                enableGrpcListener: true
            );
            AlertGrpc.AlertsResponse? listReply = listArmedAlerts ? ArmedAlertsReply() : null;
            await using BrokerTestHost host = await StartHostAsync(
                stub,
                seedHolding: false,
                grpcReplies: listReply is null ? [] : [(ListAlertsRpc, listReply)]
            );

            Assert.Null(Activity.Current);
            AlertEvaluationResult result = await host.RunCycleAsync();

            IReadOnlyList<StubRecordedRequest> recorded = stub.Requests;
            string context = $"[{name}] {result}. Recorded: {Describe(recorded)}";
            Assert.True(result.Outcome == expectedOutcome, context);
            // Each listed alert fails alone, as its trigger write or positions load answers
            // status 12; a failed list lists none.
            int listed = listReply?.Alerts.Count ?? 0;
            Assert.True(
                (result.AlertCount, result.Triggered, result.Failed, result.Skipped)
                    == (listed, 0, listed, 0),
                context
            );
            AssertLeg(recorded, expectedLegs, OutboundLeg.Flag, IsFlagRequest, context);
            AssertLeg(recorded, expectedLegs, OutboundLeg.DbAdapter, IsDbAdapterRequest, context);
            AssertLeg(recorded, expectedLegs, OutboundLeg.Price, IsPriceRequest, context);
            foreach (string rpcPath in requiredRpcPaths)
            {
                Assert.True(
                    recorded.Any(request => IsRpcRequest(request, rpcPath)),
                    $"No {rpcPath} call was recorded. {context}"
                );
            }
            foreach (StubRecordedRequest request in recorded)
            {
                Assert.False(
                    request.Headers.ContainsKey(TraceparentHeader),
                    $"{request.Listener} {request.Method} {request.Path} carried a traceparent. "
                        + context
                );
            }
        }

        // Production registrations with the real repositories on the stub's gRPC listener. The
        // flag answers false until both schedulers have finished their startup runs, so the
        // alert cycle takes its skip path; it is then switched on so requests pass the gate, and
        // the recordings are cleared so a test sees only the requests it caused. seedHolding
        // replaces the balance and instrument repositories with seeded fakes. Each entry of
        // grpcReplies becomes the stub's answer to its method once the startup runs are over;
        // the repositories stay real, and every other gRPC call keeps status 12.
        private static async Task<BrokerTestHost> StartHostAsync(
            StubHttpServer stub,
            bool seedHolding,
            IReadOnlyList<(string RpcPath, IMessage Reply)> grpcReplies
        )
        {
            stub.SetFlagEnabled(false);
            stub.SetLatestPrices(
                [new Price(InstrumentId, DateTimeOffset.UtcNow, 100m, 102m, 99m, 101m)]
            );

            BrokerTestHost host = await BrokerTestHost.StartProductionAsync(
                stub,
                options =>
                {
                    options.KeepRealRepositories = true;
                    if (seedHolding)
                    {
                        options.ConfigureServices = services =>
                        {
                            services.AddSingleton<IBalanceRepository>(provider =>
                                provider.GetRequiredService<FakeBalanceRepository>()
                            );
                            services.AddSingleton<IInstrumentRepository>(provider =>
                                provider.GetRequiredService<FakeInstrumentRepository>()
                            );
                        };
                    }
                }
            );

            try
            {
                await host.WaitForStartupLinesAsync(StartupTimeout);
                // Seeded once the schedulers are idle, as the fakes' lists are not synchronised.
                if (seedHolding)
                {
                    host.Balances.AddBalance(new Balance(AccountId, 1000m));
                    host.Instruments.AddInstrument(
                        new Instrument(InstrumentId, Guid.Empty, "STUB", "Stub instrument", "")
                    );
                    host.Instruments.AddOwned(new OwnedInstrument(AccountId, InstrumentId, 10m));
                }
                // The startup runs are over: the alert cycle read the flag as false and listed
                // nothing. Set only now, the replies leave those runs the same in every test and
                // can serve no call but the test's own.
                foreach ((string rpcPath, IMessage reply) in grpcReplies)
                {
                    stub.SetGrpcReply(rpcPath, reply);
                }
                stub.SetFlagEnabled(true);
                stub.ClearRecordings();
                return host;
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        // The evaluator's armed list as db-adapter would answer it: a target-price alert ABOVE
        // 100, which the stub's close of 101 crosses, and a P/L alert of the same account on the
        // same instrument.
        private static AlertGrpc.AlertsResponse ArmedAlertsReply()
        {
            return new AlertGrpc.AlertsResponse
            {
                Alerts =
                {
                    ArmedAlertMessage(AlertIdText, "TARGET_PRICE", "100"),
                    ArmedAlertMessage(ProfitLossAlertIdText, "PROFIT_LOSS", "5"),
                },
            };
        }

        // The wire form of an enabled alert at its first arming that has not triggered: exact
        // enum names, a normalised threshold, triggered_at unset with an empty trigger_value,
        // and created_at set, as the real mapper requires.
        private static AlertGrpc.AlertMessage ArmedAlertMessage(
            string id,
            string type,
            string threshold
        )
        {
            return new AlertGrpc.AlertMessage
            {
                Id = id,
                AccountId = AccountIdText,
                Type = type,
                InstrumentId = InstrumentIdText,
                Direction = "ABOVE",
                Threshold = threshold,
                Enabled = true,
                ArmingRevision = 1,
                TriggerValue = "",
                Acknowledged = false,
                CreatedAt = Timestamp.FromDateTimeOffset(CreatedOn),
            };
        }

        // A replied row's stub answers, one per db-adapter method the row requires.
        private static IReadOnlyList<(string RpcPath, IMessage Reply)> RepliesFor(
            string[] rpcPaths,
            string? rawBody
        )
        {
            return [.. rpcPaths.Select(rpcPath => (rpcPath, ReplyFor(rpcPath, rawBody)))];
        }

        // What db-adapter answers each method with for the account, instrument and alert of these
        // tests, in the form the real mappers accept: an account with a balance of 1000 holding 10
        // units of the instrument, no trades, and the alert of AlertPath.
        private static IMessage ReplyFor(string rpcPath, string? rawBody)
        {
            return rpcPath switch
            {
                BalanceRpc => new BalanceGrpc.BalanceMessage
                {
                    AccountId = AccountIdText,
                    Value = 1000,
                },
                InstrumentByIdRpc => StubInstrumentMessage(),
                AllInstrumentsRpc => new InstrumentGrpc.InstrumentsResponse
                {
                    Instruments = { StubInstrumentMessage() },
                },
                OwnedInstrumentsRpc => new InstrumentGrpc.OwnedInstrumentsResponse
                {
                    OwnedInstruments =
                    {
                        new InstrumentGrpc.OwnedInstrumentMessage
                        {
                            Id = OwnedInstrumentIdText,
                            AccountId = AccountIdText,
                            InstrumentId = InstrumentIdText,
                            Quantity = 10,
                            LastModificationDate = Timestamp.FromDateTimeOffset(CreatedOn),
                        },
                    },
                },
                AccountTradesRpc => new TradeGrpc.TradesResponse(),
                CreateAlertRpc => CreatedAlertMessage(
                    rawBody
                        ?? throw new ArgumentException(
                            "A CreateAlert reply echoes the create body, and the row sends none.",
                            nameof(rawBody)
                        )
                ),
                ListAlertsRpc => new AlertGrpc.AlertsResponse
                {
                    Alerts = { TriggeredAlertMessage() },
                },
                GetAlertRpc => ArmedAlertMessage(AlertIdText, "TARGET_PRICE", "100"),
                UpdateAlertEnabledRpc => RearmedAlertMessage(),
                DeleteAlertRpc or AcknowledgeAlertRpc => new CommonGrpc.BatchResponse
                {
                    Affected = 1,
                },
                _ => throw new ArgumentOutOfRangeException(
                    nameof(rpcPath),
                    rpcPath,
                    "No reply is defined for this db-adapter method."
                ),
            };
        }

        // The instrument the stub prices, as InstrumentService returns it.
        private static InstrumentGrpc.InstrumentMessage StubInstrumentMessage()
        {
            return new InstrumentGrpc.InstrumentMessage
            {
                Id = InstrumentIdText,
                ProductId = ProductIdText,
                Code = "STUB",
                Name = "Stub instrument",
                Description = "",
            };
        }

        // The row a create inserts: the request's type and threshold, armed at its first
        // revision. Both create bodies send the account, instrument and direction that
        // ArmedAlertMessage writes.
        private static AlertGrpc.AlertMessage CreatedAlertMessage(string createBody)
        {
            using JsonDocument body = JsonDocument.Parse(createBody);
            JsonElement root = body.RootElement;
            return ArmedAlertMessage(
                AlertIdText,
                root.GetProperty("type").GetString() ?? "",
                root.GetProperty("threshold").GetRawText()
            );
        }

        // A target-price alert whose current arming has triggered and is not acknowledged, so it
        // belongs both to the account's alert list and to its unacknowledged notifications.
        private static AlertGrpc.AlertMessage TriggeredAlertMessage()
        {
            AlertGrpc.AlertMessage message = ArmedAlertMessage(AlertIdText, "TARGET_PRICE", "100");
            message.TriggeredAt = Timestamp.FromDateTimeOffset(CreatedOn.AddMinutes(1));
            message.TriggerValue = "101";
            return message;
        }

        // The row as a PATCH of enabled true writes it: re-armed at the next revision, with the
        // trigger fields cleared.
        private static AlertGrpc.AlertMessage RearmedAlertMessage()
        {
            AlertGrpc.AlertMessage message = ArmedAlertMessage(AlertIdText, "TARGET_PRICE", "100");
            message.ArmingRevision = 2;
            return message;
        }

        // Each required db-adapter method was called, and no other: a call re-routed to another
        // method, or one more method called, changes the recorded set.
        private static void AssertExactRpcPaths(
            IReadOnlyList<StubRecordedRequest> recorded,
            string[] requiredRpcPaths,
            string context
        )
        {
            foreach (string rpcPath in requiredRpcPaths)
            {
                Assert.True(
                    recorded.Any(request => IsRpcRequest(request, rpcPath)),
                    $"No {rpcPath} call was recorded. {context}"
                );
            }
            string[] expected =
            [
                .. requiredRpcPaths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            ];
            string[] called =
            [
                .. recorded
                    .Where(IsDbAdapterRequest)
                    .Select(request => request.Path)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal),
            ];
            Assert.True(
                expected.SequenceEqual(called, StringComparer.Ordinal),
                $"db-adapter methods called [{string.Join(", ", called)}], expected exactly "
                    + $"[{string.Join(", ", expected)}]. {context}"
            );
        }

        private static void AssertLeg(
            IReadOnlyList<StubRecordedRequest> recorded,
            OutboundLeg expectedLegs,
            OutboundLeg leg,
            Func<StubRecordedRequest, bool> isLeg,
            string context
        )
        {
            if (expectedLegs.HasFlag(leg))
            {
                Assert.True(recorded.Any(isLeg), $"No {leg} request was recorded. {context}");
            }
        }

        private static bool IsFlagRequest(StubRecordedRequest request)
        {
            return IsHttpPath(request, StubHttpServer.FlagPath);
        }

        private static bool IsPriceRequest(StubRecordedRequest request)
        {
            return IsHttpPath(request, StubHttpServer.LatestPricesPath);
        }

        private static bool IsDbAdapterRequest(StubRecordedRequest request)
        {
            return string.Equals(
                request.Listener,
                StubHttpServer.GrpcListenerName,
                StringComparison.Ordinal
            );
        }

        private static bool IsRpcRequest(StubRecordedRequest request, string rpcPath)
        {
            return IsDbAdapterRequest(request)
                && string.Equals(request.Path, rpcPath, StringComparison.Ordinal);
        }

        private static bool IsHttpPath(StubRecordedRequest request, string path)
        {
            return string.Equals(
                    request.Listener,
                    StubHttpServer.HttpListenerName,
                    StringComparison.Ordinal
                ) && string.Equals(request.Path, path, StringComparison.Ordinal);
        }

        // A traceparent is version-traceid-spanid-flags. Each hop sends its own span id, so only
        // the trace id identifies the trace; anything else, a repeated header included, is null.
        private static string? ReadTraceId(StubRecordedRequest request)
        {
            if (!request.Headers.TryGetValue(TraceparentHeader, out string? traceparent))
            {
                return null;
            }
            string[] segments = traceparent.Split('-');
            return segments.Length == 4 ? segments[1] : null;
        }

        private static string Describe(IReadOnlyList<StubRecordedRequest> requests)
        {
            if (requests.Count == 0)
            {
                return "(none)";
            }
            return string.Join(
                "; ",
                requests.Select(request =>
                {
                    string traceparent = request.Headers.GetValueOrDefault(
                        TraceparentHeader,
                        "none"
                    );
                    return $"{request.Listener} {request.Method} {request.Path}"
                        + $"{request.QueryString} traceparent [{traceparent}]";
                })
            );
        }
    }
}
