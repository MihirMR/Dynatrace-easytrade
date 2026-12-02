using System.Globalization;
using EasyTrade.BrokerService.Connectors;
using EasyTrade.BrokerService.ExceptionHandling.Exceptions;
using EasyTrade.BrokerService.Helpers;
using EasyTrade.DbAdapter.Common.Grpc;
// Aliased because the generated namespace declares an AlertService type, which would clash
// with the broker's own alert service.
using AlertGrpc = EasyTrade.DbAdapter.Alert.Grpc;

namespace EasyTrade.BrokerService.Entities.Alerts.Repository
{
    /// <summary>
    /// <see cref="IAlertRepository"/> over db-adapter's <c>AlertService</c> on the shared
    /// db-adapter channel. The four calls that may miss an alert use
    /// <see cref="GrpcHelper.ExecuteOrNullAsync{T}"/> and report the miss as a value, because
    /// <see cref="GrpcHelper.ExecuteAsync{T}"/> wraps a NotFound status in a <c>DbException</c>
    /// like any other failure.
    /// </summary>
    public class AlertRepository(IDbAdapterConnector connector)
        : DbAdapterRepository<AlertGrpc.AlertService.AlertServiceClient>(
            connector,
            channel => new(channel)
        ),
            IAlertRepository
    {
        /// <summary>
        /// Budget of every db-adapter <c>AlertService</c> call this repository makes, sent as the
        /// gRPC deadline of that call when it starts. <see cref="BoundExistingReadAsync{T}"/> and
        /// <see cref="WithinCallTimeoutAsync{T}"/> apply the same budget to the reads the insights
        /// endpoint and the alert endpoints' checks make through the existing repositories, and
        /// to the insights latest-price fetch, which set no deadline of their own.
        /// </summary>
        /// <remarks>
        /// Each call also carries its caller's token. The evaluator's calls,
        /// <see cref="ListAsync"/> and <see cref="TriggerAsync"/>, carry the host token, which
        /// cancels only at shutdown. The calls of the six REST endpoints, made through the alert
        /// service and including <see cref="ListAsync"/> for <c>GET /v1/alerts</c> and
        /// <c>GET /v1/alerts/notifications</c>, carry the request's abort token, which cancels
        /// when the caller disconnects. Without the bound, a db-adapter that accepts a call but
        /// never answers would hold an evaluation cycle, and every later tick, for as long as the
        /// host runs, and hold a request for as long as its caller waits. 10 s is far above a
        /// healthy call and below the default evaluation interval. Expiry fails the call with
        /// <c>DeadlineExceeded</c>, which <see cref="GrpcHelper.ExecuteAsync{T}"/> and
        /// <see cref="GrpcHelper.ExecuteOrNullAsync{T}"/> wrap in a <c>DbException</c> while the
        /// caller's token is still live: a 503 on the REST endpoints and a failure in the
        /// evaluator, never a cancellation and never a missing alert. A write that db-adapter
        /// committed but answered too late stays committed and is not retried; for a trigger, its
        /// arming no longer matches the conditional write, so no second notification follows.
        /// For the calls bounded by <see cref="BoundExistingReadAsync{T}"/> and
        /// <see cref="WithinCallTimeoutAsync{T}"/>, which take no deadline or token, the budget
        /// ends the wait, not the call. Each of those calls holds a slot of an
        /// <see cref="ExistingCallSlots"/> pool until it actually completes, so a stalled
        /// dependency leaves at most <see cref="ExistingCallSlots.MaxOutstandingCalls"/> of them
        /// running per pool, however many requests give up on it.
        /// </remarks>
        public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

        // The reason a bounded read names when its caller's token was cancelled.
        private const string CallerCancelledReason = "the caller cancelled before a reply";

        /// <summary>
        /// Admits a db-adapter read through an existing repository to a slot of
        /// <paramref name="slots"/>, starts it, and awaits it for at most
        /// <see cref="CallTimeout"/> on <paramref name="timeProvider"/>'s clock, stopping as soon
        /// as <paramref name="cancellationToken"/> is cancelled.
        /// </summary>
        /// <remarks>
        /// The bound gives up the wait, not the call: the existing call sets no deadline and
        /// takes no token, so it runs on until db-adapter answers or its connection fails. It
        /// keeps its slot until then, so at most
        /// <see cref="ExistingCallSlots.MaxOutstandingCalls"/> reads of one pool are outstanding
        /// however many waits were given up, and a read beyond them fails at once without being
        /// started. Its result is discarded and its eventual fault is observed, so it never
        /// surfaces as an unobserved task exception.
        /// </remarks>
        /// <param name="start">
        /// Starts the read, for example <c>() =&gt; repository.GetBalanceOfAccountAsync(id)</c>.
        /// It is invoked at most once, and only once the arguments are valid, the token is not
        /// cancelled and a slot is free.
        /// </param>
        /// <param name="operation">
        /// The repository method's name, for example
        /// <c>nameof(IBalanceRepository.GetBalanceOfAccountAsync)</c>. It must be an
        /// identifier, so the exception filter logs it as the failed db-adapter call.
        /// </param>
        /// <param name="slots">
        /// The pool the read is admitted to, <see cref="ExistingCallLimits.DbAdapterReads"/>.
        /// </param>
        /// <param name="timeProvider">The clock that times the bound.</param>
        /// <param name="cancellationToken">
        /// The caller's token, such as a request's abort token.
        /// </param>
        /// <returns>The read's own result.</returns>
        /// <exception cref="DbException">
        /// The read did not answer within <see cref="CallTimeout"/>, with the
        /// <see cref="TimeoutException"/> as its inner exception; or
        /// <paramref name="cancellationToken"/> was cancelled before the read was started or
        /// answered, with an <see cref="OperationCanceledException"/> as its inner exception; or
        /// every slot of <paramref name="slots"/> was held, so the read was not started, with no
        /// inner exception. Its message starts with
        /// <c>Db Adapter call error in "operation" method: </c>, as <c>GrpcHelper</c>'s does, so
        /// it answers 503 like any failed db-adapter call. Any exception the read throws itself,
        /// a <c>DbException</c> from <c>GrpcHelper</c> included, propagates unchanged.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="start"/> returned no task.
        /// </exception>
        public static async Task<T> BoundExistingReadAsync<T>(
            Func<Task<T>> start,
            string operation,
            ExistingCallSlots slots,
            TimeProvider timeProvider,
            CancellationToken cancellationToken = default
        )
        {
            ArgumentNullException.ThrowIfNull(start);
            ArgumentException.ThrowIfNullOrWhiteSpace(operation);
            ArgumentNullException.ThrowIfNull(slots);
            ArgumentNullException.ThrowIfNull(timeProvider);

            string prefix = $"Db Adapter call error in \"{operation}\" method: ";
            if (cancellationToken.IsCancellationRequested)
            {
                throw new DbException(
                    prefix + CallerCancelledReason,
                    new OperationCanceledException(cancellationToken)
                );
            }
            if (!slots.TryEnter())
            {
                throw new DbException(
                    $"{prefix}{ExistingCallSlots.MaxOutstandingCalls} calls already outstanding"
                );
            }

            Task<T> call = StartAdmitted(start, slots);
            try
            {
                return await call.WaitAsync(CallTimeout, timeProvider, cancellationToken);
            }
            catch (Exception exception) when (WaitGaveUp(call, exception, cancellationToken))
            {
                string seconds = CallTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture);
                string reason =
                    exception is TimeoutException
                        ? $"no reply within {seconds} s"
                        : CallerCancelledReason;
                throw new DbException(prefix + reason, exception);
            }
        }

        /// <summary>
        /// Admits a call to a slot of <paramref name="slots"/>, starts it, and awaits it for at
        /// most <see cref="CallTimeout"/> on <paramref name="timeProvider"/>'s clock, stopping as
        /// soon as <paramref name="cancellationToken"/> is cancelled, for a caller that maps the
        /// failure to an error of its own, such as the insights latest-price fetch. Like
        /// <see cref="BoundExistingReadAsync{T}"/>, it gives up the wait, not the call, keeps the
        /// call's slot until the call completes, and observes an abandoned call's eventual fault.
        /// </summary>
        /// <param name="start">
        /// Starts the call. It is invoked at most once, and only once the arguments are valid,
        /// the token is not cancelled and a slot is free.
        /// </param>
        /// <param name="slots">
        /// The pool the call is admitted to, such as
        /// <see cref="ExistingCallLimits.PriceFetches"/>.
        /// </param>
        /// <param name="timeProvider">The clock that times the bound.</param>
        /// <param name="cancellationToken">
        /// The caller's token, such as a request's abort token.
        /// </param>
        /// <returns>The call's own result.</returns>
        /// <exception cref="TimeoutException">
        /// The call did not answer within <see cref="CallTimeout"/>, or every slot of
        /// <paramref name="slots"/> was held, so the call was not started. Any exception the call
        /// throws itself propagates unchanged.
        /// </exception>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="cancellationToken"/> was cancelled before the call was started or
        /// answered.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="start"/> returned no task.
        /// </exception>
        public static async Task<T> WithinCallTimeoutAsync<T>(
            Func<Task<T>> start,
            ExistingCallSlots slots,
            TimeProvider timeProvider,
            CancellationToken cancellationToken = default
        )
        {
            ArgumentNullException.ThrowIfNull(start);
            ArgumentNullException.ThrowIfNull(slots);
            ArgumentNullException.ThrowIfNull(timeProvider);

            cancellationToken.ThrowIfCancellationRequested();
            if (!slots.TryEnter())
            {
                throw new TimeoutException(
                    $"The call was not started: {ExistingCallSlots.MaxOutstandingCalls} calls "
                        + "already outstanding"
                );
            }

            // Every exception, the bound's expiry and the caller's cancellation included,
            // propagates as thrown; the slot's continuation observes an abandoned call's fault.
            return await StartAdmitted(start, slots)
                .WaitAsync(CallTimeout, timeProvider, cancellationToken);
        }

        public async Task<Alert> CreateAsync(
            Guid accountId,
            AlertType type,
            Guid instrumentId,
            AlertDirection direction,
            decimal threshold,
            CancellationToken cancellationToken = default
        )
        {
            AlertGrpc.CreateAlertRequest request = AlertMapper.ToCreateRequest(
                accountId,
                type,
                instrumentId,
                direction,
                threshold
            );
            return await GrpcHelper.ExecuteAsync(
                async () =>
                    AlertMapper.FromProto(
                        await GetClient()
                            .CreateAlertAsync(
                                request,
                                deadline: DateTime.UtcNow.Add(CallTimeout),
                                cancellationToken: cancellationToken
                            )
                    )
            );
        }

        public async Task<IReadOnlyList<Alert>> ListAsync(
            Guid? accountId,
            bool armedOnly,
            bool triggeredOnly,
            bool unacknowledgedOnly,
            CancellationToken cancellationToken = default
        )
        {
            // An empty account id lists the alerts of every account.
            AlertGrpc.ListAlertsRequest request = new()
            {
                AccountId = accountId?.ToString() ?? string.Empty,
                ArmedOnly = armedOnly,
                TriggeredOnly = triggeredOnly,
                UnacknowledgedOnly = unacknowledgedOnly,
            };
            List<Alert> alerts = await GrpcHelper.ExecuteAsync(
                async () =>
                    AlertMapper.FromProto(
                        (
                            await GetClient()
                                .ListAlertsAsync(
                                    request,
                                    deadline: DateTime.UtcNow.Add(CallTimeout),
                                    cancellationToken: cancellationToken
                                )
                        ).Alerts
                    )
            );
            return alerts;
        }

        public async Task<Alert?> GetAlertAsync(
            Guid id,
            CancellationToken cancellationToken = default
        )
        {
            AlertGrpc.AlertIdRequest request = new() { Id = id.ToString() };
            return await GrpcHelper.ExecuteOrNullAsync(
                async () =>
                    AlertMapper.FromProto(
                        await GetClient()
                            .GetAlertAsync(
                                request,
                                deadline: DateTime.UtcNow.Add(CallTimeout),
                                cancellationToken: cancellationToken
                            )
                    )
            );
        }

        public async Task<Alert?> UpdateEnabledAsync(
            Guid id,
            bool enabled,
            CancellationToken cancellationToken = default
        )
        {
            AlertGrpc.UpdateAlertEnabledRequest request = new()
            {
                Id = id.ToString(),
                Enabled = enabled,
            };
            // The reply is the row as this update wrote it, read inside db-adapter's transaction,
            // so it is returned as is and never re-read.
            return await GrpcHelper.ExecuteOrNullAsync(
                async () =>
                    AlertMapper.FromProto(
                        await GetClient()
                            .UpdateAlertEnabledAsync(
                                request,
                                deadline: DateTime.UtcNow.Add(CallTimeout),
                                cancellationToken: cancellationToken
                            )
                    )
            );
        }

        public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            AlertGrpc.AlertIdRequest request = new() { Id = id.ToString() };
            BatchResponse? response = await GrpcHelper.ExecuteOrNullAsync(
                async () =>
                    await GetClient()
                        .DeleteAlertAsync(
                            request,
                            deadline: DateTime.UtcNow.Add(CallTimeout),
                            cancellationToken: cancellationToken
                        )
            );
            return response is not null;
        }

        public async Task<bool> AcknowledgeAsync(
            Guid id,
            CancellationToken cancellationToken = default
        )
        {
            AlertGrpc.AlertIdRequest request = new() { Id = id.ToString() };
            // An existing alert whose arming has not triggered answers with affected = 0; it is
            // still found, so only a NotFound status reports a miss.
            BatchResponse? response = await GrpcHelper.ExecuteOrNullAsync(
                async () =>
                    await GetClient()
                        .AcknowledgeAlertAsync(
                            request,
                            deadline: DateTime.UtcNow.Add(CallTimeout),
                            cancellationToken: cancellationToken
                        )
            );
            return response is not null;
        }

        public async Task<bool> TriggerAsync(
            Guid id,
            int armingRevision,
            decimal triggerValue,
            CancellationToken cancellationToken = default
        )
        {
            AlertGrpc.TriggerAlertRequest request = new()
            {
                Id = id.ToString(),
                ArmingRevision = armingRevision,
                TriggerValue = AlertNumber.ToWire(triggerValue),
            };
            AlertGrpc.TriggerAlertResponse response = await GrpcHelper.ExecuteAsync(
                async () =>
                    await GetClient()
                        .TriggerAlertAsync(
                            request,
                            deadline: DateTime.UtcNow.Add(CallTimeout),
                            cancellationToken: cancellationToken
                        )
            );
            return response.Triggered;
        }

        // The wait, not the call, ended in the exception: a TimeoutException the call did not
        // throw itself, or the cancellation of the caller's token, which the call never sees.
        private static bool WaitGaveUp(
            Task call,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            return exception switch
            {
                TimeoutException => call.Exception?.InnerExceptions.Contains(exception) != true,
                OperationCanceledException cancelled => cancellationToken.IsCancellationRequested
                    && (cancelled.CancellationToken == cancellationToken),
                _ => false,
            };
        }

        // Starts a call that holds a slot of slots and hands the slot back when the call
        // completes, in whatever state, and never when a wait gives up on it. Reading the
        // completed call's fault marks it observed, so a call whose wait was given up never
        // surfaces as an unobserved task exception. A start that throws, or returns no task,
        // started nothing, so its slot is handed back at once.
        private static Task<T> StartAdmitted<T>(Func<Task<T>> start, ExistingCallSlots slots)
        {
            Task<T>? call;
            try
            {
                call = start();
            }
            catch (Exception)
            {
                slots.Exit();
                throw;
            }
            if (call is null)
            {
                slots.Exit();
                throw new InvalidOperationException("The call's start returned no task.");
            }

            _ = call.ContinueWith(
                static (ended, state) =>
                {
                    _ = ended.Exception;
                    ((ExistingCallSlots)state!).Exit();
                },
                slots,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            return call;
        }
    }

    /// <summary>
    /// One pool of slots for the calls the Portfolio Insights REST paths start through
    /// <see cref="AlertRepository.BoundExistingReadAsync{T}"/> and
    /// <see cref="AlertRepository.WithinCallTimeoutAsync{T}"/> that have not completed yet.
    /// </summary>
    /// <remarks>
    /// Those calls go through existing data access that takes no token and sets no deadline,
    /// so a request that gives up on one leaves it running. The pool bounds the outstanding
    /// work the feature's REST paths can leave behind on a stalled dependency: a call takes a
    /// slot before it is started and gives it back only when it completes, in whatever state,
    /// and a call that finds every slot held fails at once without being started.
    /// </remarks>
    public sealed class ExistingCallSlots
    {
        /// <summary>
        /// The most calls of one pool that may be outstanding at a time.
        /// </summary>
        public const int MaxOutstandingCalls = 64;

        private int _outstanding;

        /// <summary>
        /// The calls admitted to this pool that have not completed yet.
        /// </summary>
        public int Outstanding => Volatile.Read(ref _outstanding);

        // Takes a slot unless all are held. A compare-and-swap, so a concurrent caller is never
        // refused while a slot is free.
        internal bool TryEnter()
        {
            int current = Volatile.Read(ref _outstanding);
            while (current < MaxOutstandingCalls)
            {
                int seen = Interlocked.CompareExchange(ref _outstanding, current + 1, current);
                if (seen == current)
                {
                    return true;
                }
                current = seen;
            }
            return false;
        }

        // Gives back the slot a successful TryEnter took, exactly once.
        internal void Exit()
        {
            _ = Interlocked.Decrement(ref _outstanding);
        }
    }

    /// <summary>
    /// The process-wide limits on the outstanding work the Portfolio Insights REST paths can
    /// leave behind through existing data access that takes no token and sets no deadline.
    /// Registered as a singleton.
    /// </summary>
    /// <remarks>
    /// Each dependency has a pool of its own, so a held pricing service cannot refuse
    /// db-adapter reads, and a held db-adapter cannot refuse latest-price fetches. The alert
    /// evaluator takes no slot: its worker limit bounds its own outstanding reads.
    /// </remarks>
    public sealed class ExistingCallLimits
    {
        /// <summary>
        /// The reads through the existing db-adapter repositories that the insights endpoint
        /// and the alert endpoints' checks make.
        /// </summary>
        public ExistingCallSlots DbAdapterReads { get; } = new();

        /// <summary>
        /// The latest-price fetches through the existing pricing connector that the insights
        /// endpoint makes.
        /// </summary>
        public ExistingCallSlots PriceFetches { get; } = new();
    }
}
