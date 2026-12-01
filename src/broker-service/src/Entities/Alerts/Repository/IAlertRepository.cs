namespace EasyTrade.BrokerService.Entities.Alerts.Repository
{
    /// <summary>
    /// Persistence port for alerts, served by db-adapter.
    /// </summary>
    /// <remarks>
    /// Every member's <c>cancellationToken</c> reaches its gRPC call, which is also bounded by
    /// the per-call deadline <see cref="AlertRepository.CallTimeout"/>. A failed call throws
    /// <see cref="EasyTrade.BrokerService.ExceptionHandling.Exceptions.DbException"/>, whatever
    /// the cause: cancellation, deadline expiry, a malformed reply or a db-adapter error status.
    /// Only four members report db-adapter's NotFound for a missing alert as a value instead:
    /// <see cref="GetAlertAsync"/> and <see cref="UpdateEnabledAsync"/> return <c>null</c>,
    /// <see cref="DeleteAsync"/> and <see cref="AcknowledgeAsync"/> return <c>false</c>. A
    /// NotFound from <see cref="CreateAsync"/>, <see cref="ListAsync"/> or
    /// <see cref="TriggerAsync"/> is a <c>DbException</c> like any other failure. Deadline expiry
    /// throws while the token is not cancelled, so a caller can tell it apart from cancellation,
    /// and it is never reported as a missing alert. A write db-adapter committed stays committed
    /// even when its call then fails on the deadline or on cancellation.
    /// </remarks>
    public interface IAlertRepository
    {
        /// <summary>
        /// Creates an armed alert: <c>Enabled = true</c>, <c>ArmingRevision = 1</c>, no trigger
        /// and not acknowledged. db-adapter generates <see cref="Alert.Id"/> and
        /// <see cref="Alert.CreatedAt"/>. db-adapter answers NotFound when the account or the
        /// instrument names no row, and ResourceExhausted when the account or the store already
        /// holds its maximum of alerts, which it checks and inserts against in one transaction;
        /// each too is a <c>DbException</c>, whose inner exception is that
        /// <see cref="Grpc.Core.RpcException"/>. An undefined
        /// <paramref name="type"/> or <paramref name="direction"/> throws
        /// <see cref="ArgumentOutOfRangeException"/> before any call is made.
        /// </summary>
        Task<Alert> CreateAsync(
            Guid accountId,
            AlertType type,
            Guid instrumentId,
            AlertDirection direction,
            decimal threshold,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Lists alerts. A <c>null</c> <paramref name="accountId"/> lists every account.
        /// <paramref name="armedOnly"/> keeps <c>Enabled</c> alerts whose current arming has not
        /// triggered; <paramref name="triggeredOnly"/> keeps triggered alerts, ordered by
        /// <see cref="Alert.TriggeredAt"/> descending; otherwise the order is
        /// <see cref="Alert.CreatedAt"/> descending, then <see cref="Alert.Id"/> descending.
        /// <paramref name="unacknowledgedOnly"/> keeps alerts that are not acknowledged.
        /// </summary>
        Task<IReadOnlyList<Alert>> ListAsync(
            Guid? accountId,
            bool armedOnly,
            bool triggeredOnly,
            bool unacknowledgedOnly,
            CancellationToken cancellationToken = default
        );

        /// <summary>Reads one alert; <c>null</c> when it does not exist.</summary>
        Task<Alert?> GetAlertAsync(Guid id, CancellationToken cancellationToken = default);

        /// <summary>
        /// <c>true</c> re-arms the alert: it clears the trigger fields and the acknowledgement and
        /// increments <see cref="Alert.ArmingRevision"/>. <c>false</c> sets only
        /// <c>Enabled = false</c> and keeps any trigger data. Returns the snapshot this update
        /// wrote, or <c>null</c> when the alert does not exist.
        /// </summary>
        Task<Alert?> UpdateEnabledAsync(
            Guid id,
            bool enabled,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Deletes the alert and its notification; <c>false</c> when it does not exist.
        /// </summary>
        Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

        /// <summary>
        /// Acknowledges the notification of the current arming when that arming has triggered.
        /// Returns <c>true</c> whenever the alert exists, including the no-op on an arming that
        /// has not triggered, and <c>false</c> when it does not exist.
        /// </summary>
        Task<bool> AcknowledgeAsync(Guid id, CancellationToken cancellationToken = default);

        /// <summary>
        /// The single conditional write that records a trigger: it succeeds only for the alert
        /// <paramref name="id"/> at <paramref name="armingRevision"/> while it is enabled and its
        /// arming has not triggered. Returns db-adapter's <c>triggered</c> flag. <c>false</c> is a
        /// normal outcome, not an error: another evaluator won, or the alert was disabled,
        /// deleted or re-armed meanwhile. <paramref name="triggerValue"/> is already rounded and
        /// validated by the caller.
        /// </summary>
        Task<bool> TriggerAsync(
            Guid id,
            int armingRevision,
            decimal triggerValue,
            CancellationToken cancellationToken = default
        );
    }
}
