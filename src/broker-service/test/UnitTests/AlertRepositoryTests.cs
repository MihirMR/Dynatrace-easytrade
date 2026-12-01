using System.Globalization;
using System.Runtime.CompilerServices;
using EasyTrade.BrokerService.Entities.Alerts;
using EasyTrade.BrokerService.Entities.Alerts.Repository;
using EasyTrade.BrokerService.ExceptionHandling.Exceptions;
using EasyTrade.BrokerService.Test.Fakes;
using EasyTrade.DbAdapter.Common.Grpc;
using Google.Protobuf;
using Grpc.Core;
// Aliased because the generated namespace declares an AlertService type, which would clash
// with the broker's own alert service.
using AlertGrpc = EasyTrade.DbAdapter.Alert.Grpc;
// Imported alone because Google.Protobuf.WellKnownTypes also declares a Type, which would make
// System.Type ambiguous in this file.
using Timestamp = Google.Protobuf.WellKnownTypes.Timestamp;

namespace EasyTrade.BrokerService.Test.UnitTests
{
    public class AlertRepositoryTests
    {
        private static readonly Guid FixedAlertId = new("e0000000-0000-4000-8000-000000000001");
        private static readonly Guid FixedAccountId = new("a0000000-0000-4000-8000-000000000000");
        private static readonly Guid FixedInstrumentId = new(
            "c0000000-0000-4000-8000-000000000001"
        );

        // Bounds every await, so a call that never ends fails the test instead of hanging it.
        private static readonly TimeSpan TestBound = TimeSpan.FromSeconds(5);

        // The wire text of the ids, written out so the expected requests check the contract
        // independently of how the repository formats a Guid.
        private const string AlertIdText = "e0000000-0000-4000-8000-000000000001";
        private const string AccountIdText = "a0000000-0000-4000-8000-000000000000";
        private const string InstrumentIdText = "c0000000-0000-4000-8000-000000000001";
        private const string ListedAlertIdText = "e0000000-0000-4000-8000-000000000002";

        // Written out for the same reason: the method path is db-adapter's contract, not a value
        // to take from the generated client.
        private const string AlertServicePath = "/easytrade.dbadapter.alert.AlertService/";

        // The operation the call-timeout bound cases name; any identifier serves.
        private const string BoundedOperation = "GetBalanceOfAccountAsync";

        private static readonly DateTimeOffset CreatedTime = DateTimeOffset.Parse(
            "2025-03-14T09:26:53.5891234+00:00",
            CultureInfo.InvariantCulture
        );
        private static readonly DateTimeOffset TriggerTime = DateTimeOffset.Parse(
            "2025-03-14T10:00:07.1250001+00:00",
            CultureInfo.InvariantCulture
        );
        private static readonly DateTimeOffset ListedCreatedTime = DateTimeOffset.Parse(
            "2025-03-13T08:15:00.2500000+00:00",
            CultureInfo.InvariantCulture
        );

        // Disabled after its third arming triggered and was acknowledged, so every field differs
        // from a newly created alert and a result not read from the reply shows.
        private static readonly Alert SnapshotAlert = new(
            Id: FixedAlertId,
            AccountId: FixedAccountId,
            InstrumentId: FixedInstrumentId,
            Type: AlertType.PROFIT_LOSS,
            Direction: AlertDirection.BELOW,
            Threshold: -2.5m,
            Enabled: false,
            ArmingRevision: 3,
            TriggeredAt: TriggerTime,
            TriggerValue: -3.12345678m,
            Acknowledged: true,
            CreatedAt: CreatedTime
        );

        // The second alert of the list reply: armed and untriggered.
        private static readonly Alert ListedAlert = new(
            Id: Guid.Parse(ListedAlertIdText),
            AccountId: FixedAccountId,
            InstrumentId: FixedInstrumentId,
            Type: AlertType.TARGET_PRICE,
            Direction: AlertDirection.ABOVE,
            Threshold: 105.25m,
            Enabled: true,
            ArmingRevision: 1,
            TriggeredAt: null,
            TriggerValue: null,
            Acknowledged: false,
            CreatedAt: ListedCreatedTime
        );

        // Public, not private: xUnit passes it to the public theory, and a public method cannot
        // take a parameter of a less accessible type.
        public enum RepositoryCall
        {
            Create,
            List,
            Get,
            UpdateEnabled,
            Delete,
            Acknowledge,
            Trigger,
        }

        // Public for the same reason. One argument set per row of the request theory; the list
        // rows set each filter alone and the update rows send both values.
        public enum RequestCase
        {
            Create,
            ListAccountArmed,
            ListAllTriggered,
            ListAllUnacknowledged,
            Get,
            UpdateEnabledTrue,
            UpdateEnabledFalse,
            Delete,
            Acknowledge,
            Trigger,
        }

        // Public for the same reason: the two call-timeout bounds the repository offers to reads
        // through the existing repositories and to the insights price fetch.
        public enum BoundedMethod
        {
            BoundExistingRead,
            WithinCallTimeout,
        }

        public enum OwnTimeout
        {
            AlreadyFaulted,
            FaultsWhileWaiting,
        }

        // A failure the call throws itself that only the bound's classification tells apart
        // from the bound giving up the wait.
        public enum OwnFailure
        {
            CancelledOnOtherToken,
            CancelledWithoutToken,
            DbFailure,
        }

        public enum InvalidArgument
        {
            BoundExistingReadNullStart,
            BoundExistingReadBlankOperation,
            BoundExistingReadNullSlots,
            BoundExistingReadNullTimeProvider,
            WithinCallTimeoutNullStart,
            WithinCallTimeoutNullSlots,
            WithinCallTimeoutNullTimeProvider,
        }

        // How a bound gives up the wait of a call that is still held.
        public enum GiveUp
        {
            Timeout,
            Cancellation,
        }

        // How a held call ends.
        public enum CallEnd
        {
            Answered,
            Faulted,
            Cancelled,
        }

        // How a call's start fails before it hands the bound a task.
        public enum StartFailure
        {
            Throws,
            ReturnsNull,
        }

        public enum Pool
        {
            DbAdapterReads,
            PriceFetches,
        }

        // A Type as the expected outcome means the call must throw that exception, wrapping the
        // RpcException of the status; any other value is the result the call must return. The
        // create NotFound row is the contract the alert service translates to a reference 404.
        // The list and trigger NotFound rows hold that, as for create, a NotFound is a failed
        // call: a null list or a false trigger in its place would pass the failure off as a result.
        // The create ResourceExhausted row is the alert budget's refusal, which the alert service
        // translates to a 400 by its detail.
        [Theory]
        [InlineData(RepositoryCall.Get, StatusCode.NotFound, null)]
        [InlineData(RepositoryCall.UpdateEnabled, StatusCode.NotFound, null)]
        [InlineData(RepositoryCall.Delete, StatusCode.NotFound, false)]
        [InlineData(RepositoryCall.Acknowledge, StatusCode.NotFound, false)]
        [InlineData(RepositoryCall.Create, StatusCode.NotFound, typeof(DbException))]
        [InlineData(RepositoryCall.List, StatusCode.NotFound, typeof(DbException))]
        [InlineData(RepositoryCall.Trigger, StatusCode.NotFound, typeof(DbException))]
        [InlineData(RepositoryCall.Create, StatusCode.ResourceExhausted, typeof(DbException))]
        [InlineData(RepositoryCall.Create, StatusCode.Unavailable, typeof(DbException))]
        [InlineData(RepositoryCall.List, StatusCode.Unavailable, typeof(DbException))]
        [InlineData(RepositoryCall.Get, StatusCode.Unavailable, typeof(DbException))]
        [InlineData(RepositoryCall.UpdateEnabled, StatusCode.Unavailable, typeof(DbException))]
        [InlineData(RepositoryCall.Delete, StatusCode.Unavailable, typeof(DbException))]
        [InlineData(RepositoryCall.Acknowledge, StatusCode.Unavailable, typeof(DbException))]
        [InlineData(RepositoryCall.Trigger, StatusCode.Unavailable, typeof(DbException))]
        public async Task Call_GrpcStatus_ShouldMapThroughRealWrapper(
            RepositoryCall call,
            StatusCode status,
            object? expected
        )
        {
            // Arrange
            GrpcStatusHandler handler = new(status);
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);

            // Act
            object? result = null;
            Exception? error = await Record.ExceptionAsync(
                async () =>
                    result = await InvokeAsync(repository, call, CancellationToken.None)
                        .WaitAsync(TestBound)
            );

            // Assert
            if (expected is Type exceptionType)
            {
                Assert.IsType(exceptionType, error);
                RpcException transport = Assert.IsType<RpcException>(error?.InnerException);
                Assert.Equal(status, transport.StatusCode);
            }
            else
            {
                Assert.Null(error);
                Assert.Equal(expected, result);
            }
        }

        [Theory]
        [InlineData(RepositoryCall.Create, "CreateAlert")]
        [InlineData(RepositoryCall.List, "ListAlerts")]
        [InlineData(RepositoryCall.Get, "GetAlert")]
        [InlineData(RepositoryCall.UpdateEnabled, "UpdateAlertEnabled")]
        [InlineData(RepositoryCall.Delete, "DeleteAlert")]
        [InlineData(RepositoryCall.Acknowledge, "AcknowledgeAlert")]
        [InlineData(RepositoryCall.Trigger, "TriggerAlert")]
        public async Task Call_Sent_ShouldUseAlertServiceMethodPath(
            RepositoryCall call,
            string expectedMethod
        )
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.ReplyWithMessage(SuccessReply(call));
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);

            // Act
            await InvokeAsync(repository, call, CancellationToken.None).WaitAsync(TestBound);

            // Assert
            Assert.Equal(AlertServicePath + expectedMethod, Assert.Single(handler.RequestPaths));
        }

        [Theory]
        [InlineData(RequestCase.Create)]
        [InlineData(RequestCase.ListAccountArmed)]
        [InlineData(RequestCase.ListAllTriggered)]
        [InlineData(RequestCase.ListAllUnacknowledged)]
        [InlineData(RequestCase.Get)]
        [InlineData(RequestCase.UpdateEnabledTrue)]
        [InlineData(RequestCase.UpdateEnabledFalse)]
        [InlineData(RequestCase.Delete)]
        [InlineData(RequestCase.Acknowledge)]
        [InlineData(RequestCase.Trigger)]
        public async Task Call_Arguments_ShouldSendExactRequest(RequestCase requestCase)
        {
            // Arrange
            (RepositoryCall call, Func<AlertRepository, Task> send, IMessage expected) =
                BuildRequestCase(requestCase);
            GrpcStatusHandler handler = new();
            handler.ReplyWithMessage(SuccessReply(call));
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);

            // Act
            await send(repository).WaitAsync(TestBound);

            // Assert: decoded as the expected message type, so every field is compared.
            IMessage sent = expected.Descriptor.Parser.ParseFrom(
                Assert.Single(handler.RequestMessages)
            );
            Assert.Equal(expected, sent);
        }

        [Theory]
        [InlineData(RepositoryCall.Create)]
        [InlineData(RepositoryCall.List)]
        [InlineData(RepositoryCall.Get)]
        [InlineData(RepositoryCall.UpdateEnabled)]
        [InlineData(RepositoryCall.Delete)]
        [InlineData(RepositoryCall.Acknowledge)]
        [InlineData(RepositoryCall.Trigger)]
        public async Task Call_SuccessReply_ShouldReturnMappedResult(RepositoryCall call)
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.ReplyWithMessage(SuccessReply(call));
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);

            // Act
            object? result = await InvokeAsync(repository, call, CancellationToken.None)
                .WaitAsync(TestBound);

            // Assert
            Assert.Equal(ExpectedResult(call), result);
        }

        [Fact]
        public async Task Acknowledge_ReplyAffectedZero_ShouldReturnTrue()
        {
            // Arrange: db-adapter's answer for an existing alert whose arming has not triggered.
            GrpcStatusHandler handler = new();
            handler.ReplyWithMessage(new BatchResponse { Affected = 0 });
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);

            // Act
            bool found = await repository.AcknowledgeAsync(FixedAlertId).WaitAsync(TestBound);

            // Assert: only a NotFound status is a miss.
            Assert.True(found);
        }

        [Theory]
        [InlineData(RepositoryCall.Create)]
        [InlineData(RepositoryCall.List)]
        [InlineData(RepositoryCall.Get)]
        [InlineData(RepositoryCall.UpdateEnabled)]
        public async Task Call_MalformedAlertReply_ShouldWrapFormatException(RepositoryCall call)
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.ReplyWithMessage(MalformedReply(call));
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);

            // Act
            DbException exception = await Assert.ThrowsAsync<DbException>(
                () => InvokeAsync(repository, call, CancellationToken.None).WaitAsync(TestBound)
            );

            // Assert: a reply the mapper rejects is a failed call, never a miss or a partial list.
            Assert.IsType<FormatException>(exception.InnerException);
        }

        // The request is built before the call is wrapped, so an undefined enum value is the
        // caller's error rather than a db-adapter failure, and nothing is sent.
        [Theory]
        [InlineData((AlertType)99, AlertDirection.ABOVE)]
        [InlineData(AlertType.TARGET_PRICE, (AlertDirection)99)]
        public async Task Create_UndefinedEnum_ShouldThrowBeforeTransport(
            AlertType type,
            AlertDirection direction
        )
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.ReplyWithMessage(SuccessReply(RepositoryCall.Create));
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);

            // Act
            Exception? error = await Record.ExceptionAsync(
                () =>
                    repository
                        .CreateAsync(FixedAccountId, type, FixedInstrumentId, direction, 10m)
                        .WaitAsync(TestBound)
            );

            // Assert
            Assert.IsType<ArgumentOutOfRangeException>(error);
            Assert.Equal(0, handler.CallCount);
        }

        [Fact]
        public async Task List_Token_ShouldReachCallOptions()
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.Hold();
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);
            using CancellationTokenSource cts = new();
            Task<IReadOnlyList<Alert>> listing = repository.ListAsync(
                accountId: null,
                armedOnly: true,
                triggeredOnly: false,
                unacknowledgedOnly: false,
                cts.Token
            );
            await handler.CallReceived.WaitAsync(TestBound);

            // Act
            cts.Cancel();
            DbException exception = await Assert.ThrowsAsync<DbException>(
                () => listing.WaitAsync(TestBound)
            );

            // Assert: only the caller's token can end a held call before its deadline; the
            // client reports it as Cancelled, and the handler shows it once it has unwound.
            RpcException rpcException = Assert.IsType<RpcException>(exception.InnerException);
            Assert.Equal(StatusCode.Cancelled, rpcException.StatusCode);
            await handler.CallEnded.WaitAsync(TestBound);
            Assert.True(handler.ObservedCancellation);
        }

        [Fact]
        public async Task Trigger_Token_ShouldReachCallOptions()
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.Hold();
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);
            using CancellationTokenSource cts = new();
            Task<bool> triggering = repository.TriggerAsync(
                FixedAlertId,
                armingRevision: 1,
                triggerValue: 10.5m,
                cts.Token
            );
            await handler.CallReceived.WaitAsync(TestBound);

            // Act
            cts.Cancel();
            DbException exception = await Assert.ThrowsAsync<DbException>(
                () => triggering.WaitAsync(TestBound)
            );

            // Assert: only the caller's token can end a held call before its deadline; the
            // client reports it as Cancelled, and the handler shows it once it has unwound.
            RpcException rpcException = Assert.IsType<RpcException>(exception.InnerException);
            Assert.Equal(StatusCode.Cancelled, rpcException.StatusCode);
            await handler.CallEnded.WaitAsync(TestBound);
            Assert.True(handler.ObservedCancellation);
        }

        // The calls behind the REST create and by-id endpoints, held as by a db-adapter that
        // accepts a call but never answers.
        [Theory]
        [InlineData(RepositoryCall.Create)]
        [InlineData(RepositoryCall.Get)]
        [InlineData(RepositoryCall.UpdateEnabled)]
        [InlineData(RepositoryCall.Delete)]
        [InlineData(RepositoryCall.Acknowledge)]
        public async Task Call_Token_ShouldReachCallOptions(RepositoryCall call)
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.Hold();
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);
            using CancellationTokenSource request = new();
            Task<object?> calling = InvokeAsync(repository, call, request.Token);
            await handler.CallReceived.WaitAsync(TestBound);

            // Act
            request.Cancel();
            DbException exception = await Assert.ThrowsAsync<DbException>(
                () => calling.WaitAsync(TestBound)
            );

            // Assert: the caller's token ends the held call as a failed call wrapping the
            // client's Cancelled status, never as a miss; the handler shows the cancellation once
            // it has unwound, and the call was bounded by its deadline while it was held.
            RpcException rpcException = Assert.IsType<RpcException>(exception.InnerException);
            Assert.Equal(StatusCode.Cancelled, rpcException.StatusCode);
            await handler.CallEnded.WaitAsync(TestBound);
            Assert.True(handler.ObservedCancellation);
            TimeSpan? timeout = Assert.Single(handler.RequestTimeouts);
            Assert.NotNull(timeout);
            Assert.InRange(timeout.Value, TimeSpan.FromTicks(1), AlertRepository.CallTimeout);
        }

        // The token cases above read ObservedCancellation only once the fake's CallEnded signal
        // has completed; these two pin its generation rule: a call completes its own
        // generation's signal, Clear() resets a completed one, and a call forgotten by Clear()
        // leaves the kept signal to the fresh call.
        [Fact]
        public async Task CallEnded_CallAnsweredThenClear_ShouldCompleteThenReset()
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.ReplyWithMessage(SuccessReply(RepositoryCall.Get));
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);

            // Act: the client needs the reply of the handler's task, which completes only after
            // the handler's own finally has run.
            await repository.GetAlertAsync(FixedAlertId).WaitAsync(TestBound);
            bool endedByAnswer = handler.CallEnded.IsCompletedSuccessfully;
            handler.Clear();

            // Assert: the answered call completed its generation's signal, and Clear() started
            // a fresh one that no call has completed.
            Assert.True(endedByAnswer);
            Assert.False(handler.CallEnded.IsCompleted);
        }

        [Fact]
        public async Task CallEnded_CallForgottenByClear_ShouldCompleteOnlyForFreshCall()
        {
            // Arrange: calls sent straight to the handler, so a send ends only once the handler
            // itself has unwound.
            const string GetAlertUri = "http://localhost" + AlertServicePath + "GetAlert";
            using GrpcStatusHandler handler = new();
            handler.Hold();
            using HttpMessageInvoker invoker = new(handler, disposeHandler: false);
            using HttpRequestMessage forgotten = new(HttpMethod.Post, GetAlertUri);
            using CancellationTokenSource cts = new();
            Task<HttpResponseMessage> sending = invoker.SendAsync(forgotten, cts.Token);
            await handler.CallReceived.WaitAsync(TestBound);
            // Taken before Clear(), which keeps this pending signal for the next generation.
            Task ended = handler.CallEnded;
            handler.Clear();

            // Act
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => sending.WaitAsync(TestBound)
            );
            bool endedByForgotten = ended.IsCompleted;
            handler.ReplyWithStatus(StatusCode.NotFound);
            using HttpRequestMessage fresh = new(HttpMethod.Post, GetAlertUri);
            using HttpResponseMessage response = await invoker
                .SendAsync(fresh, CancellationToken.None)
                .WaitAsync(TestBound);

            // Assert: the forgotten call left the kept signal pending; the fresh call ended it.
            Assert.False(endedByForgotten);
            Assert.True(ended.IsCompletedSuccessfully);
        }

        [Fact]
        public async Task Trigger_ResponseFalse_ShouldReturnFalse()
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.ReplyWithMessage(new AlertGrpc.TriggerAlertResponse { Triggered = false });
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);

            // Act
            bool triggered = await repository
                .TriggerAsync(FixedAlertId, armingRevision: 1, triggerValue: 10.5m)
                .WaitAsync(TestBound);

            // Assert
            Assert.False(triggered);
        }

        [Theory]
        [InlineData(RepositoryCall.Create)]
        [InlineData(RepositoryCall.List)]
        [InlineData(RepositoryCall.Get)]
        [InlineData(RepositoryCall.UpdateEnabled)]
        [InlineData(RepositoryCall.Delete)]
        [InlineData(RepositoryCall.Acknowledge)]
        [InlineData(RepositoryCall.Trigger)]
        public async Task Call_Sent_ShouldCarryBoundedDeadline(RepositoryCall call)
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.ReplyWithMessage(SuccessReply(call));
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);
            using CancellationTokenSource caller = new();

            // Act
            await InvokeAsync(repository, call, caller.Token).WaitAsync(TestBound);

            // Assert
            TimeSpan? timeout = Assert.Single(handler.RequestTimeouts);
            Assert.NotNull(timeout);
            Assert.InRange(timeout.Value, TimeSpan.FromTicks(1), AlertRepository.CallTimeout);
        }

        [Theory]
        [InlineData(RepositoryCall.Create)]
        [InlineData(RepositoryCall.List)]
        [InlineData(RepositoryCall.Get)]
        [InlineData(RepositoryCall.UpdateEnabled)]
        [InlineData(RepositoryCall.Delete)]
        [InlineData(RepositoryCall.Acknowledge)]
        [InlineData(RepositoryCall.Trigger)]
        public async Task Call_DeadlineExceeded_ShouldThrowDbExceptionWithoutCancellation(
            RepositoryCall call
        )
        {
            // Arrange
            GrpcStatusHandler handler = new();
            handler.ReplyWithStatus(StatusCode.DeadlineExceeded);
            using FixedChannelDbAdapterConnector connector = new(handler);
            AlertRepository repository = new(connector);
            using CancellationTokenSource caller = new();

            // Act
            DbException exception = await Assert.ThrowsAsync<DbException>(
                () => InvokeAsync(repository, call, caller.Token).WaitAsync(TestBound)
            );

            // Assert: a failed call, which the evaluator tells apart from cancellation by the
            // caller's token alone, and which the by-id calls never report as a missing alert.
            RpcException rpcException = Assert.IsType<RpcException>(exception.InnerException);
            Assert.Equal(StatusCode.DeadlineExceeded, rpcException.StatusCode);
            Assert.False(caller.IsCancellationRequested);
        }

        // The call-timeout bound cases cover what the insights and alert service suites cannot
        // reach: a call's own timeout passing through the bound unchanged, the abandoned call's
        // later fault, and the argument guards.

        // A TimeoutException the call throws itself is the call's failure, not the bound's
        // expiry, so it reaches the caller as the very instance thrown, whether the call failed
        // before the wait began or during it.
        [Theory]
        [InlineData(BoundedMethod.BoundExistingRead, OwnTimeout.AlreadyFaulted)]
        [InlineData(BoundedMethod.BoundExistingRead, OwnTimeout.FaultsWhileWaiting)]
        [InlineData(BoundedMethod.WithinCallTimeout, OwnTimeout.AlreadyFaulted)]
        [InlineData(BoundedMethod.WithinCallTimeout, OwnTimeout.FaultsWhileWaiting)]
        public async Task CallTimeoutBound_CallThrowsOwnTimeout_ShouldPropagateItUnchanged(
            BoundedMethod method,
            OwnTimeout ownTimeout
        )
        {
            // Arrange
            ManualTimeProvider time = new();
            TimeoutException own = new("The call's own timeout.");
            TaskCompletionSource<int> call = new();
            if (ownTimeout == OwnTimeout.AlreadyFaulted)
            {
                call.SetException(own);
            }
            Task<int> bounded = Bound(method, call.Task, time);

            // Act
            if (ownTimeout == OwnTimeout.FaultsWhileWaiting)
            {
                call.SetException(own);
            }
            Exception? error = await Record.ExceptionAsync(() => bounded.WaitAsync(TestBound));

            // Assert
            Assert.Same(own, error);
        }

        // Only a cancellation of the caller's own token is the caller giving up: a cancellation
        // the call throws on another token, even while the caller's token is cancelled too, one
        // it throws on no token while the caller has none, and a DbException it throws are the
        // call's own failures, so each reaches the caller as the very instance thrown, and the
        // ended call frees its slot.
        [Theory]
        [InlineData(BoundedMethod.BoundExistingRead, OwnFailure.CancelledOnOtherToken)]
        [InlineData(BoundedMethod.BoundExistingRead, OwnFailure.CancelledWithoutToken)]
        [InlineData(BoundedMethod.BoundExistingRead, OwnFailure.DbFailure)]
        [InlineData(BoundedMethod.WithinCallTimeout, OwnFailure.CancelledOnOtherToken)]
        [InlineData(BoundedMethod.WithinCallTimeout, OwnFailure.CancelledWithoutToken)]
        [InlineData(BoundedMethod.WithinCallTimeout, OwnFailure.DbFailure)]
        public async Task CallTimeoutBound_CallThrowsOwnFailure_ShouldPropagateItUnchanged(
            BoundedMethod method,
            OwnFailure ownFailure
        )
        {
            // Arrange
            ManualTimeProvider time = new();
            ExistingCallSlots slots = new ExistingCallLimits().DbAdapterReads;
            using CancellationTokenSource caller = new();
            using CancellationTokenSource other = new();
            await other.CancelAsync();
            Exception own = ownFailure switch
            {
                OwnFailure.CancelledOnOtherToken => new OperationCanceledException(other.Token),
                OwnFailure.CancelledWithoutToken => new OperationCanceledException(),
                OwnFailure.DbFailure => new DbException("The call's own db-adapter failure."),
                _ => throw new ArgumentOutOfRangeException(nameof(ownFailure), ownFailure, null),
            };
            // The caller's token: cancelled while the call fails on another token, so only the
            // token tells the two apart; none at all for a cancellation without a token, so the
            // tokens compare equal and only the caller's cancellation tells them apart.
            CancellationToken callerToken =
                ownFailure == OwnFailure.CancelledWithoutToken ? default : caller.Token;
            int started = 0;
            Func<Task<int>> start = () =>
            {
                started++;
                if (ownFailure == OwnFailure.CancelledOnOtherToken)
                {
                    caller.Cancel();
                }
                return Task.FromException<int>(own);
            };

            // Act
            Exception? error = await Record.ExceptionAsync(
                () => Bound(method, start, slots, time, callerToken).WaitAsync(TestBound)
            );

            // Assert
            Assert.Same(own, error);
            Assert.Equal(
                (1, 0, ownFailure == OwnFailure.CancelledOnOtherToken),
                (started, slots.Outstanding, caller.IsCancellationRequested)
            );
        }

        // The bound gives up the wait, not the call: it ends with its own expiry, and when the
        // call fails after the budget has passed, that failure is observed, so it never reaches
        // TaskScheduler.UnobservedTaskException. A control proves the silence means something:
        // an orphan task faulted with its own marker, the shape of an abandoned call nobody
        // observes. Both faulted tasks are unreachable before the first collection, so the pass
        // that reports the control would report an unobserved abandoned call too.
        [Theory]
        [InlineData(BoundedMethod.BoundExistingRead)]
        [InlineData(BoundedMethod.WithinCallTimeout)]
        public async Task CallTimeoutBound_AbandonedCallFaults_ShouldLeaveNoUnobservedException(
            BoundedMethod method
        )
        {
            // Arrange
            // One pass, a full blocking collection and a wait for the finalizers it queued, is
            // expected to report the control; the spare passes only bound the wait for it.
            const int MaxCollectionPasses = 3;
            const string ExpiryMessage =
                $"Db Adapter call error in \"{BoundedOperation}\" method: no reply within 10 s";
            InvalidOperationException marker = new($"abandoned-{Guid.NewGuid():N}");
            InvalidOperationException control = new($"control-{Guid.NewGuid():N}");
            bool markerReported = false;
            bool controlReported = false;
            // Raised on the finalizer thread, so the flags are written and read as volatile.
            EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
            {
                if (args.Exception.InnerExceptions.Contains(marker))
                {
                    Volatile.Write(ref markerReported, true);
                }
                if (args.Exception.InnerExceptions.Contains(control))
                {
                    Volatile.Write(ref controlReported, true);
                }
            };
            TaskScheduler.UnobservedTaskException += handler;

            // Act: on the thread pool no context holds the bound's continuation. Once each helper
            // returns, nothing references the task it faulted, so a collection finalizes both.
            Exception expiry;
            try
            {
                expiry = await Task.Run(() => AbandonThenFault(method, marker));
                FaultUnobserved(control);
                for (
                    int pass = 0;
                    (pass < MaxCollectionPasses) && !Volatile.Read(ref controlReported);
                    pass++
                )
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= handler;
            }

            // Assert: the bound's own expiry, exactly, which the marker's type never matches.
            if (method == BoundedMethod.BoundExistingRead)
            {
                DbException wrapped = Assert.IsType<DbException>(expiry);
                Assert.Equal(ExpiryMessage, wrapped.Message);
                Assert.IsType<TimeoutException>(wrapped.InnerException);
            }
            else
            {
                Assert.IsType<TimeoutException>(expiry);
            }
            Assert.True(
                Volatile.Read(ref controlReported),
                "The control's unobserved fault was never reported, so collection or event "
                    + "delivery failed and the abandoned call's silence proves nothing."
            );
            Assert.False(
                Volatile.Read(ref markerReported),
                "The abandoned call's fault reached TaskScheduler.UnobservedTaskException."
            );
        }

        // Every argument is checked before anything starts: the call is never started and no
        // slot is taken. WaitAsync names its clock timeProvider too, so only the start count
        // tells a guard in the bound from WaitAsync's own check after the call was started.
        [Theory]
        [InlineData(
            InvalidArgument.BoundExistingReadNullStart,
            typeof(ArgumentNullException),
            "start"
        )]
        [InlineData(
            InvalidArgument.BoundExistingReadBlankOperation,
            typeof(ArgumentException),
            "operation"
        )]
        [InlineData(
            InvalidArgument.BoundExistingReadNullSlots,
            typeof(ArgumentNullException),
            "slots"
        )]
        [InlineData(
            InvalidArgument.BoundExistingReadNullTimeProvider,
            typeof(ArgumentNullException),
            "timeProvider"
        )]
        [InlineData(
            InvalidArgument.WithinCallTimeoutNullStart,
            typeof(ArgumentNullException),
            "start"
        )]
        [InlineData(
            InvalidArgument.WithinCallTimeoutNullSlots,
            typeof(ArgumentNullException),
            "slots"
        )]
        [InlineData(
            InvalidArgument.WithinCallTimeoutNullTimeProvider,
            typeof(ArgumentNullException),
            "timeProvider"
        )]
        public async Task CallTimeoutBound_InvalidArgument_ShouldThrowNamingItBeforeStart(
            InvalidArgument invalidArgument,
            Type exceptionType,
            string parameterName
        )
        {
            // Arrange
            int started = 0;
            Func<Task<int>> start = () =>
            {
                started++;
                return Task.FromResult(1);
            };
            ExistingCallSlots slots = new ExistingCallLimits().DbAdapterReads;
            ManualTimeProvider time = new();
            Func<Task> act = invalidArgument switch
            {
                InvalidArgument.BoundExistingReadNullStart => () =>
                    AlertRepository.BoundExistingReadAsync<int>(
                        null!,
                        BoundedOperation,
                        slots,
                        time
                    ),
                InvalidArgument.BoundExistingReadBlankOperation => () =>
                    AlertRepository.BoundExistingReadAsync(start, " ", slots, time),
                InvalidArgument.BoundExistingReadNullSlots => () =>
                    AlertRepository.BoundExistingReadAsync(start, BoundedOperation, null!, time),
                InvalidArgument.BoundExistingReadNullTimeProvider => () =>
                    AlertRepository.BoundExistingReadAsync(start, BoundedOperation, slots, null!),
                InvalidArgument.WithinCallTimeoutNullStart => () =>
                    AlertRepository.WithinCallTimeoutAsync<int>(null!, slots, time),
                InvalidArgument.WithinCallTimeoutNullSlots => () =>
                    AlertRepository.WithinCallTimeoutAsync(start, null!, time),
                InvalidArgument.WithinCallTimeoutNullTimeProvider => () =>
                    AlertRepository.WithinCallTimeoutAsync(start, slots, null!),
                _ => throw new ArgumentOutOfRangeException(
                    nameof(invalidArgument),
                    invalidArgument,
                    null
                ),
            };

            // Act
            ArgumentException thrown = await Assert.ThrowsAnyAsync<ArgumentException>(act);

            // Assert
            Assert.Equal(
                (exceptionType, parameterName, 0, 0),
                (thrown.GetType(), thrown.ParamName, started, slots.Outstanding)
            );
        }

        // The bound gives up the wait, not the call, so a call whose wait was given up keeps its
        // slot until it ends. Round after round of attempts, each given up by the budget or by
        // the caller, starts no call beyond the pool's cap however long the held calls stall:
        // the first round takes every slot, and every later attempt fails at once, unstarted.
        [Theory]
        [InlineData(BoundedMethod.BoundExistingRead, GiveUp.Timeout)]
        [InlineData(BoundedMethod.BoundExistingRead, GiveUp.Cancellation)]
        [InlineData(BoundedMethod.WithinCallTimeout, GiveUp.Timeout)]
        [InlineData(BoundedMethod.WithinCallTimeout, GiveUp.Cancellation)]
        public async Task CallTimeoutBound_HeldCallsGivenUpRepeatedly_ShouldStartNoCallBeyondCap(
            BoundedMethod method,
            GiveUp giveUp
        )
        {
            // Arrange
            const int Rounds = 3;
            ManualTimeProvider time = new();
            ExistingCallSlots slots = new ExistingCallLimits().DbAdapterReads;
            HeldCalls held = new();
            List<(CancellationToken Token, Exception? Error)> givenUp = [];
            List<(bool FailedAtOnce, Exception? Error)> refused = [];

            // Act
            for (int round = 0; round < Rounds; round++)
            {
                using CancellationTokenSource caller = new();
                List<Task<int>> attempts = [];
                for (int attempt = 0; attempt < ExistingCallSlots.MaxOutstandingCalls; attempt++)
                {
                    attempts.Add(Bound(method, held.Start, slots, time, caller.Token));
                }
                List<bool> failedAtOnce = [.. attempts.Select(attempt => attempt.IsCompleted)];
                if (giveUp == GiveUp.Timeout)
                {
                    time.Advance(AlertRepository.CallTimeout);
                }
                else
                {
                    await caller.CancelAsync();
                }
                for (int attempt = 0; attempt < attempts.Count; attempt++)
                {
                    Exception? error = await Record.ExceptionAsync(
                        () => attempts[attempt].WaitAsync(TestBound)
                    );
                    if (round == 0)
                    {
                        givenUp.Add((caller.Token, error));
                    }
                    else
                    {
                        refused.Add((failedAtOnce[attempt], error));
                    }
                }
            }
            int startedWhileHeld = held.Started;
            int outstandingWhileHeld = slots.Outstanding;
            held.AnswerAll();
            int outstandingOnceAnswered = slots.Outstanding;
            int afterwards = await Bound(method, () => Task.FromResult(7), slots, time, default)
                .WaitAsync(TestBound);

            // Assert: every given-up call still held its slot, and none was started beyond the
            // cap; once they ended, every slot was free and the next call started and answered.
            Assert.Equal(
                (64, 64, 64, 0, 7, 0),
                (
                    ExistingCallSlots.MaxOutstandingCalls,
                    startedWhileHeld,
                    outstandingWhileHeld,
                    outstandingOnceAnswered,
                    afterwards,
                    slots.Outstanding
                )
            );
            Assert.Equal(ExistingCallSlots.MaxOutstandingCalls, givenUp.Count);
            Assert.All(givenUp, wait => AssertGaveUp(method, giveUp, wait.Token, wait.Error));
            Assert.Equal((Rounds - 1) * ExistingCallSlots.MaxOutstandingCalls, refused.Count);
            Assert.All(
                refused,
                attempt =>
                {
                    Assert.True(attempt.FailedAtOnce, "A refused call waited before it failed.");
                    AssertRefused(method, attempt.Error);
                }
            );
        }

        // A slot frees when its call ends, in whichever state, and only that slot: it admits
        // exactly one further call, the attempt after that is refused, and the ended call's
        // outcome reaches its own caller unchanged. Once every call has ended no slot is held.
        [Theory]
        [InlineData(BoundedMethod.BoundExistingRead, CallEnd.Answered)]
        [InlineData(BoundedMethod.BoundExistingRead, CallEnd.Faulted)]
        [InlineData(BoundedMethod.BoundExistingRead, CallEnd.Cancelled)]
        [InlineData(BoundedMethod.WithinCallTimeout, CallEnd.Answered)]
        [InlineData(BoundedMethod.WithinCallTimeout, CallEnd.Faulted)]
        [InlineData(BoundedMethod.WithinCallTimeout, CallEnd.Cancelled)]
        public async Task CallTimeoutBound_HeldCallEnds_ShouldFreeExactlyOneSlot(
            BoundedMethod method,
            CallEnd end
        )
        {
            // Arrange
            ManualTimeProvider time = new();
            ExistingCallSlots slots = new ExistingCallLimits().DbAdapterReads;
            HeldCalls held = new();
            List<Task<int>> waits = [];
            for (int call = 0; call < ExistingCallSlots.MaxOutstandingCalls; call++)
            {
                waits.Add(Bound(method, held.Start, slots, time, default));
            }
            InvalidOperationException fault = new("The held call's own failure.");

            // Act
            switch (end)
            {
                case CallEnd.Answered:
                    held.Call(0).SetResult(1);
                    break;
                case CallEnd.Faulted:
                    held.Call(0).SetException(fault);
                    break;
                case CallEnd.Cancelled:
                    held.Call(0).SetCanceled();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(end), end, null);
            }
            int outstandingAfterEnd = slots.Outstanding;
            waits.Add(Bound(method, held.Start, slots, time, default));
            Exception? refusal = await Record.ExceptionAsync(
                () => Bound(method, held.Start, slots, time, default).WaitAsync(TestBound)
            );
            int startedWhileHeld = held.Started;
            int outstandingWhileHeld = slots.Outstanding;
            Exception? ended = await Record.ExceptionAsync(() => waits[0].WaitAsync(TestBound));
            held.AnswerAll();
            int[] answers = await Task.WhenAll(waits.Skip(1)).WaitAsync(TestBound);

            // Assert
            Assert.Equal(
                (63, 65, 64, 0),
                (outstandingAfterEnd, startedWhileHeld, outstandingWhileHeld, slots.Outstanding)
            );
            AssertRefused(method, refusal);
            Assert.All(answers, answer => Assert.Equal(0, answer));
            switch (end)
            {
                case CallEnd.Answered:
                    Assert.Null(ended);
                    Assert.Equal(1, await waits[0]);
                    break;
                case CallEnd.Faulted:
                    Assert.Same(fault, ended);
                    break;
                default:
                    Assert.IsType<TaskCanceledException>(ended);
                    break;
            }
        }

        // Callers that race for the slots from many threads at once are admitted one slot each,
        // so exactly the cap of calls starts and every other attempt is refused at once; once
        // the started calls answer, no slot is held.
        [Theory]
        [InlineData(BoundedMethod.BoundExistingRead)]
        [InlineData(BoundedMethod.WithinCallTimeout)]
        public async Task CallTimeoutBound_ConcurrentCallers_ShouldStartExactlyCap(
            BoundedMethod method
        )
        {
            // Arrange
            const int Attempts = 8 * ExistingCallSlots.MaxOutstandingCalls;
            ManualTimeProvider time = new();
            ExistingCallSlots slots = new ExistingCallLimits().DbAdapterReads;
            HeldCalls held = new();
            Task<int>[] attempts = new Task<int>[Attempts];

            // Act
            Parallel.For(
                0,
                Attempts,
                attempt => attempts[attempt] = Bound(method, held.Start, slots, time, default)
            );
            List<Task<int>> refused = [.. attempts.Where(attempt => attempt.IsCompleted)];
            List<Task<int>> admitted = [.. attempts.Where(attempt => !attempt.IsCompleted)];
            (int, int) whileHeld = (held.Started, slots.Outstanding);
            Exception?[] refusals = await Task.WhenAll(
                    refused.Select(attempt => Record.ExceptionAsync(() => attempt))
                )
                .WaitAsync(TestBound);
            held.AnswerAll();
            int[] answers = await Task.WhenAll(admitted).WaitAsync(TestBound);

            // Assert
            Assert.Equal(
                ((64, 64), 64, Attempts - 64, 0),
                (whileHeld, admitted.Count, refused.Count, slots.Outstanding)
            );
            Assert.All(refusals, refusal => AssertRefused(method, refusal));
            Assert.All(answers, answer => Assert.Equal(0, answer));
        }

        // A token cancelled before the bound is called fails it at once, as a cancellation
        // while waiting does, and the call is never started, so it takes no slot.
        [Theory]
        [InlineData(BoundedMethod.BoundExistingRead)]
        [InlineData(BoundedMethod.WithinCallTimeout)]
        public async Task CallTimeoutBound_CancelledBeforeCall_ShouldFailWithoutStarting(
            BoundedMethod method
        )
        {
            // Arrange
            ManualTimeProvider time = new();
            ExistingCallSlots slots = new ExistingCallLimits().DbAdapterReads;
            HeldCalls held = new();
            using CancellationTokenSource caller = new();
            await caller.CancelAsync();

            // Act
            Task<int> bounded = Bound(method, held.Start, slots, time, caller.Token);
            bool failedAtOnce = bounded.IsCompleted;
            Exception? error = await Record.ExceptionAsync(() => bounded.WaitAsync(TestBound));

            // Assert
            Assert.Equal((true, 0, 0), (failedAtOnce, held.Started, slots.Outstanding));
            AssertGaveUp(method, GiveUp.Cancellation, caller.Token, error);
        }

        // The two pools are separate: a stalled db-adapter, whose held reads fill one pool,
        // never refuses a price fetch, and a stalled pricing service never refuses a read. Each
        // pool's calls go through the bound that production uses for it.
        [Theory]
        [InlineData(Pool.DbAdapterReads)]
        [InlineData(Pool.PriceFetches)]
        public async Task ExistingCallLimits_OnePoolFull_ShouldStillStartCallsOfTheOther(Pool full)
        {
            // Arrange
            ManualTimeProvider time = new();
            ExistingCallLimits limits = new();
            (ExistingCallSlots fullPool, BoundedMethod fullMethod) =
                full == Pool.DbAdapterReads
                    ? (limits.DbAdapterReads, BoundedMethod.BoundExistingRead)
                    : (limits.PriceFetches, BoundedMethod.WithinCallTimeout);
            (ExistingCallSlots otherPool, BoundedMethod otherMethod) =
                full == Pool.DbAdapterReads
                    ? (limits.PriceFetches, BoundedMethod.WithinCallTimeout)
                    : (limits.DbAdapterReads, BoundedMethod.BoundExistingRead);
            HeldCalls held = new();
            for (int call = 0; call < ExistingCallSlots.MaxOutstandingCalls; call++)
            {
                _ = Bound(fullMethod, held.Start, fullPool, time, default);
            }

            // Act
            Exception? refusal = await Record.ExceptionAsync(
                () => Bound(fullMethod, held.Start, fullPool, time, default).WaitAsync(TestBound)
            );
            int other = await Bound(otherMethod, () => Task.FromResult(7), otherPool, time, default)
                .WaitAsync(TestBound);
            int fullOutstanding = fullPool.Outstanding;
            held.AnswerAll();

            // Assert: the limits hold two pools, and only the full one refused a call.
            Assert.NotSame(limits.DbAdapterReads, limits.PriceFetches);
            AssertRefused(fullMethod, refusal);
            Assert.Equal(
                (7, 64, 64, 0, 0),
                (other, held.Started, fullOutstanding, otherPool.Outstanding, fullPool.Outstanding)
            );
        }

        // A start that fails before it hands over a task frees the slot it was admitted to at
        // once: its own exception propagates as thrown, and a start that returns no task fails
        // as a broken start.
        [Theory]
        [InlineData(BoundedMethod.BoundExistingRead, StartFailure.Throws)]
        [InlineData(BoundedMethod.BoundExistingRead, StartFailure.ReturnsNull)]
        [InlineData(BoundedMethod.WithinCallTimeout, StartFailure.Throws)]
        [InlineData(BoundedMethod.WithinCallTimeout, StartFailure.ReturnsNull)]
        public async Task CallTimeoutBound_StartFails_ShouldReleaseSlotAndPropagate(
            BoundedMethod method,
            StartFailure failure
        )
        {
            // Arrange
            ManualTimeProvider time = new();
            ExistingCallSlots slots = new ExistingCallLimits().DbAdapterReads;
            DbException own = new("The start's own failure.");
            int started = 0;
            Func<Task<int>> start = () =>
            {
                started++;
                if (failure == StartFailure.Throws)
                {
                    throw own;
                }
                return null!;
            };

            // Act
            Exception? error = await Record.ExceptionAsync(
                () => Bound(method, start, slots, time, default).WaitAsync(TestBound)
            );

            // Assert
            Assert.Equal((1, 0), (started, slots.Outstanding));
            if (failure == StartFailure.Throws)
            {
                Assert.Same(own, error);
            }
            else
            {
                InvalidOperationException broken = Assert.IsType<InvalidOperationException>(error);
                Assert.Equal("The call's start returned no task.", broken.Message);
            }
        }

        // A successful reply of each call's response type, as db-adapter sends it. The alert
        // replies carry the snapshot, and the list reply two alerts, so ExpectedResult can tell a
        // mapped reply from a fabricated or reordered one.
        private static IMessage SuccessReply(RepositoryCall call)
        {
            return call switch
            {
                RepositoryCall.Create or RepositoryCall.Get or RepositoryCall.UpdateEnabled =>
                    SnapshotMessage(),
                RepositoryCall.List => new AlertGrpc.AlertsResponse
                {
                    Alerts = { SnapshotMessage(), ListedMessage() },
                },
                RepositoryCall.Delete or RepositoryCall.Acknowledge => new BatchResponse
                {
                    Affected = 1,
                },
                RepositoryCall.Trigger => new AlertGrpc.TriggerAlertResponse { Triggered = true },
                _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
            };
        }

        // What each call must return for its SuccessReply: the mapped alerts in reply order, or
        // true for a write db-adapter reports as done.
        private static object ExpectedResult(RepositoryCall call)
        {
            return call switch
            {
                RepositoryCall.Create or RepositoryCall.Get or RepositoryCall.UpdateEnabled =>
                    SnapshotAlert,
                RepositoryCall.List => new[] { SnapshotAlert, ListedAlert },
                RepositoryCall.Delete or RepositoryCall.Acknowledge or RepositoryCall.Trigger =>
                    true,
                _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
            };
        }

        // An otherwise valid alert with an inexact type name, which the mapper rejects. The list
        // reply puts it after a valid alert, so skipping it would show as a partial result.
        private static IMessage MalformedReply(RepositoryCall call)
        {
            AlertGrpc.AlertMessage malformed = SnapshotMessage();
            malformed.Type = "target_price";
            return call switch
            {
                RepositoryCall.Create or RepositoryCall.Get or RepositoryCall.UpdateEnabled =>
                    malformed,
                RepositoryCall.List => new AlertGrpc.AlertsResponse
                {
                    Alerts = { SnapshotMessage(), malformed },
                },
                _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
            };
        }

        // The call a row makes, and the request db-adapter must decode from it. The arguments
        // make a dropped, swapped or defaulted field visible: non-default enum names, decimals
        // with trailing zeros, a revision other than 1, each list filter set alone, and both
        // enabled values, false included, which the BoolValue wrapper must carry.
        private static (
            RepositoryCall Call,
            Func<AlertRepository, Task> Send,
            IMessage Expected
        ) BuildRequestCase(RequestCase requestCase)
        {
            return requestCase switch
            {
                RequestCase.Create => (
                    RepositoryCall.Create,
                    repository =>
                        repository.CreateAsync(
                            FixedAccountId,
                            AlertType.PROFIT_LOSS,
                            FixedInstrumentId,
                            AlertDirection.BELOW,
                            threshold: 1.500m
                        ),
                    new AlertGrpc.CreateAlertRequest
                    {
                        AccountId = AccountIdText,
                        Type = "PROFIT_LOSS",
                        InstrumentId = InstrumentIdText,
                        Direction = "BELOW",
                        Threshold = "1.5",
                    }
                ),
                RequestCase.ListAccountArmed => (
                    RepositoryCall.List,
                    repository =>
                        repository.ListAsync(
                            FixedAccountId,
                            armedOnly: true,
                            triggeredOnly: false,
                            unacknowledgedOnly: false
                        ),
                    new AlertGrpc.ListAlertsRequest { AccountId = AccountIdText, ArmedOnly = true }
                ),
                RequestCase.ListAllTriggered => (
                    RepositoryCall.List,
                    repository =>
                        repository.ListAsync(
                            accountId: null,
                            armedOnly: false,
                            triggeredOnly: true,
                            unacknowledgedOnly: false
                        ),
                    new AlertGrpc.ListAlertsRequest { AccountId = "", TriggeredOnly = true }
                ),
                RequestCase.ListAllUnacknowledged => (
                    RepositoryCall.List,
                    repository =>
                        repository.ListAsync(
                            accountId: null,
                            armedOnly: false,
                            triggeredOnly: false,
                            unacknowledgedOnly: true
                        ),
                    new AlertGrpc.ListAlertsRequest { AccountId = "", UnacknowledgedOnly = true }
                ),
                RequestCase.Get => (
                    RepositoryCall.Get,
                    repository => repository.GetAlertAsync(FixedAlertId),
                    new AlertGrpc.AlertIdRequest { Id = AlertIdText }
                ),
                RequestCase.UpdateEnabledTrue => (
                    RepositoryCall.UpdateEnabled,
                    repository => repository.UpdateEnabledAsync(FixedAlertId, enabled: true),
                    new AlertGrpc.UpdateAlertEnabledRequest { Id = AlertIdText, Enabled = true }
                ),
                RequestCase.UpdateEnabledFalse => (
                    RepositoryCall.UpdateEnabled,
                    repository => repository.UpdateEnabledAsync(FixedAlertId, enabled: false),
                    new AlertGrpc.UpdateAlertEnabledRequest { Id = AlertIdText, Enabled = false }
                ),
                RequestCase.Delete => (
                    RepositoryCall.Delete,
                    repository => repository.DeleteAsync(FixedAlertId),
                    new AlertGrpc.AlertIdRequest { Id = AlertIdText }
                ),
                RequestCase.Acknowledge => (
                    RepositoryCall.Acknowledge,
                    repository => repository.AcknowledgeAsync(FixedAlertId),
                    new AlertGrpc.AlertIdRequest { Id = AlertIdText }
                ),
                RequestCase.Trigger => (
                    RepositoryCall.Trigger,
                    repository =>
                        repository.TriggerAsync(
                            FixedAlertId,
                            armingRevision: 4,
                            triggerValue: 10.50000000m
                        ),
                    new AlertGrpc.TriggerAlertRequest
                    {
                        Id = AlertIdText,
                        ArmingRevision = 4,
                        TriggerValue = "10.5",
                    }
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(requestCase), requestCase, null),
            };
        }

        // The wire form of SnapshotAlert.
        private static AlertGrpc.AlertMessage SnapshotMessage()
        {
            return new AlertGrpc.AlertMessage
            {
                Id = AlertIdText,
                AccountId = AccountIdText,
                Type = "PROFIT_LOSS",
                InstrumentId = InstrumentIdText,
                Direction = "BELOW",
                Threshold = "-2.5",
                Enabled = false,
                ArmingRevision = 3,
                TriggeredAt = Timestamp.FromDateTimeOffset(TriggerTime),
                TriggerValue = "-3.12345678",
                Acknowledged = true,
                CreatedAt = Timestamp.FromDateTimeOffset(CreatedTime),
            };
        }

        // The wire form of ListedAlert: triggered_at unset and an empty trigger_value.
        private static AlertGrpc.AlertMessage ListedMessage()
        {
            return new AlertGrpc.AlertMessage
            {
                Id = ListedAlertIdText,
                AccountId = AccountIdText,
                Type = "TARGET_PRICE",
                InstrumentId = InstrumentIdText,
                Direction = "ABOVE",
                Threshold = "105.25",
                Enabled = true,
                ArmingRevision = 1,
                TriggerValue = "",
                Acknowledged = false,
                CreatedAt = Timestamp.FromDateTimeOffset(ListedCreatedTime),
            };
        }

        // Fixed valid arguments, so only the reply decides the outcome. Every call takes the
        // token.
        private static async Task<object?> InvokeAsync(
            AlertRepository repository,
            RepositoryCall call,
            CancellationToken cancellationToken
        )
        {
            return call switch
            {
                RepositoryCall.Create => await repository.CreateAsync(
                    FixedAccountId,
                    AlertType.TARGET_PRICE,
                    FixedInstrumentId,
                    AlertDirection.ABOVE,
                    threshold: 10m,
                    cancellationToken
                ),
                RepositoryCall.List => await repository.ListAsync(
                    accountId: null,
                    armedOnly: true,
                    triggeredOnly: false,
                    unacknowledgedOnly: false,
                    cancellationToken
                ),
                RepositoryCall.Get => await repository.GetAlertAsync(
                    FixedAlertId,
                    cancellationToken
                ),
                RepositoryCall.UpdateEnabled => await repository.UpdateEnabledAsync(
                    FixedAlertId,
                    enabled: true,
                    cancellationToken
                ),
                RepositoryCall.Delete => await repository.DeleteAsync(
                    FixedAlertId,
                    cancellationToken
                ),
                RepositoryCall.Acknowledge => await repository.AcknowledgeAsync(
                    FixedAlertId,
                    cancellationToken
                ),
                RepositoryCall.Trigger => await repository.TriggerAsync(
                    FixedAlertId,
                    armingRevision: 1,
                    triggerValue: 10.5m,
                    cancellationToken
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
            };
        }

        // Not inlined, so none of its locals outlives it: the faulted call is then unreachable.
        // Returns the exception the bound ended with, which references neither the call nor the
        // bound, so returning it keeps nothing alive.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Exception AbandonThenFault(BoundedMethod method, Exception marker)
        {
            ManualTimeProvider time = new();
            TaskCompletionSource<int> call = new();
            Task<int> bounded = Bound(method, call.Task, time);
            time.Advance(AlertRepository.CallTimeout);
            try
            {
                bool ended = bounded.Wait(TestBound);
                throw new InvalidOperationException(
                    ended
                        ? "The bound returned a result while the call was still pending."
                        : "The bound did not end at the budget."
                );
            }
            catch (AggregateException failure)
            {
                // The bound's own failure; the call is still pending until the marker faults it.
                call.SetException(marker);
                return Assert.Single(failure.InnerExceptions);
            }
        }

        // Not inlined, for the same reason: the orphan it faults, like an abandoned call nobody
        // observes, is unreachable once it returns.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void FaultUnobserved(Exception control)
        {
            TaskCompletionSource<int> orphan = new();
            orphan.SetException(control);
        }

        // Bounds a call that is already under way, through a pool of its own and with no
        // caller token.
        private static Task<int> Bound(BoundedMethod method, Task<int> call, TimeProvider time)
        {
            return Bound(
                method,
                () => call,
                new ExistingCallLimits().DbAdapterReads,
                time,
                CancellationToken.None
            );
        }

        private static Task<int> Bound(
            BoundedMethod method,
            Func<Task<int>> start,
            ExistingCallSlots slots,
            TimeProvider time,
            CancellationToken cancellationToken
        )
        {
            return method switch
            {
                BoundedMethod.BoundExistingRead => AlertRepository.BoundExistingReadAsync(
                    start,
                    BoundedOperation,
                    slots,
                    time,
                    cancellationToken
                ),
                BoundedMethod.WithinCallTimeout => AlertRepository.WithinCallTimeoutAsync(
                    start,
                    slots,
                    time,
                    cancellationToken
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
            };
        }

        // The failure a bound ends with when it gives up the wait, or refuses a call whose
        // token was already cancelled: the budget's expiry, or a cancellation carrying the
        // caller's token; BoundExistingReadAsync wraps either in a DbException naming the
        // reason.
        private static void AssertGaveUp(
            BoundedMethod method,
            GiveUp giveUp,
            CancellationToken token,
            Exception? error
        )
        {
            Exception? cause = error;
            if (method == BoundedMethod.BoundExistingRead)
            {
                DbException wrapped = Assert.IsType<DbException>(error);
                string reason =
                    giveUp == GiveUp.Timeout
                        ? "no reply within 10 s"
                        : "the caller cancelled before a reply";
                Assert.Equal(
                    $"Db Adapter call error in \"{BoundedOperation}\" method: {reason}",
                    wrapped.Message
                );
                cause = wrapped.InnerException;
            }
            if (giveUp == GiveUp.Timeout)
            {
                Assert.IsType<TimeoutException>(cause);
            }
            else
            {
                OperationCanceledException cancelled =
                    Assert.IsAssignableFrom<OperationCanceledException>(cause);
                Assert.Equal(token, cancelled.CancellationToken);
            }
        }

        // The failure of a call refused because every slot of its pool is held: a DbException
        // that answers 503 like an expired read, or the TimeoutException an expired call ends
        // with, each naming the cap.
        private static void AssertRefused(BoundedMethod method, Exception? error)
        {
            (Type, string, Type?) expected =
                method == BoundedMethod.BoundExistingRead
                    ? (
                        typeof(DbException),
                        $"Db Adapter call error in \"{BoundedOperation}\" method: "
                            + "64 calls already outstanding",
                        null
                    )
                    : (
                        typeof(TimeoutException),
                        "The call was not started: 64 calls already outstanding",
                        null
                    );
            Assert.NotNull(error);
            Assert.Equal(
                expected,
                (error.GetType(), error.Message, error.InnerException?.GetType())
            );
        }

        // Starts calls that answer only when the test ends them, counting every start, from any
        // thread; each completes its continuations inline, so a slot is free once its call has
        // been ended.
        private sealed class HeldCalls
        {
            private readonly Lock _gate = new();
            private readonly List<TaskCompletionSource<int>> _calls = [];

            public int Started
            {
                get
                {
                    lock (_gate)
                    {
                        return _calls.Count;
                    }
                }
            }

            public Task<int> Start()
            {
                TaskCompletionSource<int> call = new();
                lock (_gate)
                {
                    _calls.Add(call);
                }
                return call.Task;
            }

            public TaskCompletionSource<int> Call(int index)
            {
                lock (_gate)
                {
                    return _calls[index];
                }
            }

            // Answers every call still held with 0.
            public void AnswerAll()
            {
                List<TaskCompletionSource<int>> calls;
                lock (_gate)
                {
                    calls = [.. _calls];
                }
                foreach (TaskCompletionSource<int> call in calls)
                {
                    _ = call.TrySetResult(0);
                }
            }
        }
    }
}
