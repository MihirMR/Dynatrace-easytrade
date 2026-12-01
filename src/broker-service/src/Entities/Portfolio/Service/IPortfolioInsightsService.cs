using EasyTrade.BrokerService.Entities.Portfolio.DTO;
using EasyTrade.BrokerService.Entities.Prices;

namespace EasyTrade.BrokerService.Entities.Portfolio.Service
{
    /// <summary>
    /// Values an account's holdings from the existing holdings, trade and pricing data access.
    /// It serves both the portfolio insights endpoint and the alert evaluator, so both apply
    /// the same holding selection, cost basis and valuation rules.
    /// </summary>
    public interface IPortfolioInsightsService
    {
        /// <summary>
        /// Computes the portfolio insights of one account from its positive-quantity holdings,
        /// its executed trades and a single latest-price fetch.
        /// </summary>
        /// <param name="accountId">The account whose holdings are valued.</param>
        /// <param name="cancellationToken">
        /// The request's abort token. Its cancellation ends the wait on the calls in flight and
        /// starts no further call.
        /// </param>
        /// <returns>
        /// The insights. An account without a positive holding gets zero totals, no
        /// allocations and a null largest position and risk level, and no price is fetched.
        /// </returns>
        /// <remarks>
        /// Throws <c>BalanceNotFoundException</c> for an unknown account (404),
        /// <c>PricingUnavailableException</c> when the price fetch fails, returns no candle
        /// while the account holds instruments, does not answer within
        /// <c>AlertRepository.CallTimeout</c>, is given up on by the token, or finds every
        /// price fetch slot held (503), and <c>DbException</c> when a db-adapter call fails,
        /// does not answer within <c>AlertRepository.CallTimeout</c>, is given up on by the
        /// token, or finds every db-adapter read slot held (503). The existing data access
        /// takes no token, so a call given up on is no longer awaited and its result is
        /// discarded, but it keeps its <c>ExistingCallLimits</c> slot until it completes, and a
        /// call that finds every slot of its pool held is not started.
        /// </remarks>
        Task<PortfolioInsightsDTO> GetInsightsAsync(
            Guid accountId,
            CancellationToken cancellationToken = default
        );

        /// <summary>
        /// Values the positive-quantity holdings of one account at prices the caller has
        /// already selected, so an evaluation cycle shares one latest-price fetch across all
        /// of its accounts.
        /// </summary>
        /// <param name="accountId">The account whose holdings are valued.</param>
        /// <param name="selectedPrices">
        /// One candle per instrument id, as <c>LatestPriceSelector.Select</c> returns. A holding
        /// whose instrument has no entry is valued at 0 with
        /// <see cref="HoldingPosition.HasPrice"/> false.
        /// </param>
        /// <returns>One position per positive-quantity holding; empty without holdings.</returns>
        /// <remarks>
        /// Neither checks the account's balance nor fetches prices. Repository failures
        /// propagate to the caller.
        /// </remarks>
        Task<IReadOnlyList<HoldingPosition>> GetHoldingPositionsAsync(
            Guid accountId,
            IReadOnlyDictionary<Guid, Price> selectedPrices
        );
    }
}
