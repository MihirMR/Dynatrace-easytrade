using System.Diagnostics;
using EasyTrade.BrokerService.Entities.Alerts.Repository;
using EasyTrade.BrokerService.Entities.Balances.Repository;
using EasyTrade.BrokerService.Entities.Instruments;
using EasyTrade.BrokerService.Entities.Instruments.Repository;
using EasyTrade.BrokerService.Entities.Portfolio.DTO;
using EasyTrade.BrokerService.Entities.Prices;
using EasyTrade.BrokerService.Entities.Prices.ServiceConnector;
using EasyTrade.BrokerService.Entities.Trades;
using EasyTrade.BrokerService.Entities.Trades.Repository;
using EasyTrade.BrokerService.ExceptionHandling.Exceptions;
using EasyTrade.BrokerService.Helpers.Metrics;

namespace EasyTrade.BrokerService.Entities.Portfolio.Service
{
    /// <summary>
    /// Loads an account's holdings, trades and latest prices through the existing data access and
    /// leaves every valuation rule to <see cref="PortfolioInsightsCalculator"/> and
    /// <see cref="LatestPriceSelector"/>. The existing data access sets no deadline and takes no
    /// token, so <see cref="GetInsightsAsync"/> admits each of its calls to a slot of
    /// <see cref="ExistingCallLimits"/> before starting it and awaits it within
    /// <see cref="AlertRepository.CallTimeout"/> on the injected <see cref="TimeProvider"/>'s
    /// clock and only until the request's token is cancelled, while
    /// <see cref="GetHoldingPositionsAsync"/> awaits its reads to the end. The same clock times
    /// each insights result for the calculation duration metric and the insights log line. It
    /// holds no state, so the alert evaluator may call it from parallel tasks.
    /// </summary>
    public class PortfolioInsightsService(
        IBalanceRepository balanceRepository,
        IInstrumentRepository instrumentRepository,
        ITradeRepository tradeRepository,
        IPriceServiceConnector priceServiceConnector,
        PortfolioInsightsMetrics metrics,
        ExistingCallLimits callLimits,
        TimeProvider timeProvider,
        ILogger<PortfolioInsightsService> logger
    ) : IPortfolioInsightsService
    {
        private const string PricesUnavailableMessage = "Latest prices are unavailable";

        private static readonly IReadOnlyDictionary<Guid, string> NoNames =
            new Dictionary<Guid, string>();

        /// <inheritdoc />
        public async Task<PortfolioInsightsDTO> GetInsightsAsync(
            Guid accountId,
            CancellationToken cancellationToken = default
        )
        {
            long startedAt = timeProvider.GetTimestamp();

            _ =
                await BoundedReadAsync(
                    () => balanceRepository.GetBalanceOfAccountAsync(accountId),
                    nameof(IBalanceRepository.GetBalanceOfAccountAsync),
                    cancellationToken
                ) ?? throw new BalanceNotFoundException(accountId);

            IReadOnlyList<OwnedInstrument> holdings = PortfolioInsightsCalculator.SelectHoldings(
                await BoundedReadAsync(
                    () => instrumentRepository.GetOwnedInstrumentsOfAccountAsync(accountId),
                    nameof(IInstrumentRepository.GetOwnedInstrumentsOfAccountAsync),
                    cancellationToken
                )
            );
            if (holdings.Count == 0)
            {
                // Names, trades and prices are not read, so an unreachable pricing service cannot
                // turn the empty result of an account without holdings into a 503.
                return Complete(accountId, PortfolioInsightsCalculator.Empty(), 0, startedAt);
            }

            Task<List<Instrument>> instrumentsTask = BoundedReadAsync(
                () => instrumentRepository.GetAllInstrumentsAsync(),
                nameof(IInstrumentRepository.GetAllInstrumentsAsync),
                cancellationToken
            );
            Task<List<Trade>> tradesTask = BoundedReadAsync(
                () => tradeRepository.GetAccountTradesAsync(accountId, false, false),
                nameof(ITradeRepository.GetAccountTradesAsync),
                cancellationToken
            );
            Task<List<Price>> pricesTask = FetchLatestPricesAsync(cancellationToken);
            await Task.WhenAll(instrumentsTask, tradesTask, pricesTask);

            // The connector answers a non-200 from pricing with an empty list.
            List<Price> prices = await pricesTask;
            if (prices.Count == 0)
            {
                throw new PricingUnavailableException(PricesUnavailableMessage);
            }
            IReadOnlyDictionary<Guid, Price> selected = LatestPriceSelector.Select(prices);

            // TryAdd keeps the first name of a duplicated id where ToDictionary would throw.
            Dictionary<Guid, string> names = new();
            foreach (Instrument instrument in await instrumentsTask)
            {
                names.TryAdd(instrument.Id, instrument.Name);
            }

            IReadOnlyList<HoldingPosition> positions = PortfolioInsightsCalculator.BuildPositions(
                holdings,
                names,
                await tradesTask,
                selected
            );
            foreach (HoldingPosition position in positions)
            {
                if (!position.HasPrice)
                {
                    LogMissingPrice(position.InstrumentId, accountId);
                }
            }

            PortfolioInsightsDTO dto = PortfolioInsightsCalculator.Calculate(positions);
            return Complete(accountId, dto, positions.Count, startedAt);
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<HoldingPosition>> GetHoldingPositionsAsync(
            Guid accountId,
            IReadOnlyDictionary<Guid, Price> selectedPrices
        )
        {
            ArgumentNullException.ThrowIfNull(selectedPrices);

            // Neither bounded by the call budget nor admitted to ExistingCallLimits: these reads
            // take no token, so a wait abandoned at the budget would leave them running while the
            // evaluator's workers start the next accounts, and its concurrency limit would no
            // longer bound db-adapter load. Awaited to the end, they are bounded by that limit
            // instead, and a burst of REST requests that holds every slot never fails a cycle.
            // The cycle checks its token once the reads return.
            Task<List<OwnedInstrument>> holdingsTask =
                instrumentRepository.GetOwnedInstrumentsOfAccountAsync(accountId);
            Task<List<Trade>> tradesTask = tradeRepository.GetAccountTradesAsync(
                accountId,
                false,
                false
            );
            await Task.WhenAll(holdingsTask, tradesTask);

            return PortfolioInsightsCalculator.BuildPositions(
                await holdingsTask,
                NoNames,
                await tradesTask,
                selectedPrices
            );
        }

        // A db-adapter read through the existing repositories, which set no gRPC deadline and take
        // no token, admitted to a db-adapter read slot and bounded, so a db-adapter that never
        // answers, a cancelled request or a full pool fails it with a DbException (503).
        private Task<T> BoundedReadAsync<T>(
            Func<Task<T>> start,
            string operation,
            CancellationToken cancellationToken
        )
        {
            return AlertRepository.BoundExistingReadAsync(
                start,
                operation,
                callLimits.DbAdapterReads,
                timeProvider,
                cancellationToken
            );
        }

        // Materialised inside the try, so a lazily evaluated sequence that fails while being
        // enumerated is reported as unavailable pricing too. The existing connector waits for
        // HttpClient's 100 s default and takes no token, so a fetch with no reply within the call
        // budget, one the request's cancellation gave up, or one refused because every price
        // fetch slot is held is unavailable pricing as well. A malformed response can deserialize
        // to a null candle despite the annotation; it is rejected after the try, so the error is
        // not wrapped twice and never reaches the selector.
        private async Task<List<Price>> FetchLatestPricesAsync(CancellationToken cancellationToken)
        {
            List<Price> prices;
            try
            {
                prices =
                [
                    .. await AlertRepository.WithinCallTimeoutAsync(
                        () => priceServiceConnector.GetLatestPrices(),
                        callLimits.PriceFetches,
                        timeProvider,
                        cancellationToken
                    ),
                ];
            }
            catch (Exception exception)
            {
                throw new PricingUnavailableException(PricesUnavailableMessage, exception);
            }

            if (prices.Exists(price => price is null))
            {
                throw new PricingUnavailableException(PricesUnavailableMessage);
            }
            return prices;
        }

        // Times the request from startedAt, taken before its first data call, on the injected
        // clock that also runs its call budgets; TimeProvider.System's timestamp is Stopwatch's.
        private PortfolioInsightsDTO Complete(
            Guid accountId,
            PortfolioInsightsDTO dto,
            int holdingCount,
            long startedAt
        )
        {
            TimeSpan elapsed = timeProvider.GetElapsedTime(startedAt);
            metrics.RecordCalculationDuration(elapsed);

            // The guard avoids boxing the arguments when Information is off (CA1873). The
            // template is binding: tests read its fields and the stack scripts grep its text,
            // which renders durationMs in whole milliseconds, truncated as
            // Stopwatch.ElapsedMilliseconds truncates.
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Portfolio insights for account [{accountId}] holdings [{holdingCount}] "
                        + "value [{totalValue}] risk [{riskLevel}] duration [{durationMs}] ms "
                        + "trace [{traceId}]",
                    accountId,
                    holdingCount,
                    dto.TotalValue,
                    dto.RiskLevel,
                    elapsed.Ticks / TimeSpan.TicksPerMillisecond,
                    Activity.Current?.TraceId.ToString()
                );
            }
            return dto;
        }

        private void LogMissingPrice(Guid instrumentId, Guid accountId)
        {
            // The guard avoids boxing the ids when Warning is off (CA1873).
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Instrument [{instrumentId}] has no latest price for account [{accountId}], "
                        + "valuing it at 0",
                    instrumentId,
                    accountId
                );
            }
        }
    }
}
