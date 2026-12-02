import { onlineManager, useQueryClient } from "@tanstack/react-query"
import { useEffect, useRef, useState, type ReactNode } from "react"
import { useNavigate } from "react-router"
import { BizEvents } from "../../api/bizEvents"
import { loggableError } from "../../api/http"
import type { Instrument } from "../../api/instrument/types"
import { AlertsPanel } from "../../components/insights/AlertsPanel"
import {
    InsightsSummary,
    InsightsSummaryPlaceholder,
} from "../../components/insights/InsightsSummary"
import { useAuthUser } from "../../contexts/UserContext/context"
import { useAlertsQuery } from "../../hooks/useAlerts"
import { usePortfolioInsightsFlag } from "../../hooks/useFeatureFlags"
import { useInstrumentsQuery } from "../../hooks/useInstruments"
import { usePortfolioInsightsQuery } from "../../hooks/usePortfolioInsights"
import {
    featureResultContext,
    isCurrentFeatureContext,
    isFeatureDisabledError,
} from "../../utils/portfolioInsightsFeature"
import { onLogout, portfolioKeys } from "../../utils/queryKeys"

/**
 * Renders its content one commit after it mounts, so text placed in a live
 * region through it is added to a region that is already present: a region
 * inserted already holding its text may stay silent. The state is local, so
 * the page and its queries do not render again when it flips.
 */
function AfterMount({ children }: { children: ReactNode }) {
    const [mounted, setMounted] = useState(false)

    useEffect(() => {
        setMounted(true)
    }, [])

    return mounted ? children : null
}

/**
 * The allocation row count the page last showed for each account in this
 * session, by account id. While the figures load again, as after their cache
 * entry was dropped or on a return to an account, the placeholder reserves
 * that many one-line rows, as tall as that many loaded rows, whose cells
 * never wrap, so the alerts panel stays put when a table of that many rows
 * arrives. The record is held in memory only: a logout empties it, and a
 * reload or closing the tab discards it.
 */
const allocationRowsShown = new Map<string, number>()

// A logout ends the session the record belongs to.
onLogout(() => {
    allocationRowsShown.clear()
})

/**
 * Rows reserved for an account this session has shown no figures for, when
 * its instruments fail to load before its figures arrive.
 */
const DEFAULT_ALLOCATION_ROWS = 1

/**
 * The most rows the placeholder reserves; a larger remembered count or
 * holdings estimate reserves this many, so a very large portfolio cannot
 * build a large table.
 */
const MAX_ALLOCATION_ROWS = 100

/**
 * The allocation row count the page last showed for `accountId` in this
 * session, at most `MAX_ALLOCATION_ROWS`, or `undefined` when it has shown
 * none for the account.
 */
function rememberedAllocationRows(accountId: string): number | undefined {
    const rows = allocationRowsShown.get(accountId)
    return rows === undefined ? undefined : Math.min(rows, MAX_ALLOCATION_ROWS)
}

/**
 * The rows the loading placeholder reserves for an account, at most
 * `MAX_ALLOCATION_ROWS`, or `undefined` while nothing gives an estimate yet.
 * `remembered`, the count this session remembers for the account, comes
 * first, because it is the exact one last shown. Without it, `instruments`,
 * the account's instruments as the page's instruments query holds them,
 * gives an estimate: the figures list one allocation per holding, an
 * instrument with an `amount` above 0, though the instrument listing omits
 * instruments without price or product data. With no listing,
 * `instrumentsFailed`, set once that query has failed, gives
 * `DEFAULT_ALLOCATION_ROWS`; a listing still loading gives no estimate.
 */
function placeholderAllocationRows(
    remembered: number | undefined,
    instruments: Instrument[] | undefined,
    instrumentsFailed: boolean
): number | undefined {
    if (remembered !== undefined) {
        return remembered
    }
    if (instruments === undefined) {
        return instrumentsFailed ? DEFAULT_ALLOCATION_ROWS : undefined
    }
    const holdings = instruments.filter(
        (instrument) => instrument.amount > 0
    ).length
    return Math.min(holdings, MAX_ALLOCATION_ROWS)
}

/** The rows a placeholder footprint was decided with, and for which account. */
type AllocationRowsReservation = { accountId: string; rows: number }

/**
 * Records that the page showed `rows` allocation rows for `accountId`,
 * keeping the entries of other accounts.
 */
function rememberAllocationRows(accountId: string, rows: number): void {
    allocationRowsShown.set(accountId, rows)
}

/**
 * The `/insights` page: the broker's portfolio figures and the alerts panel,
 * shown only while the Portfolio Insights flag is on. The page holds no
 * shutdown logic: its feature queries run the shared shutdown on a 403
 * themselves, and the page leaves for `/home` once the flag reads `false`.
 */
export function PortfolioInsights() {
    const { userId } = useAuthUser()
    const flag = usePortfolioInsightsFlag()
    const navigate = useNavigate()
    const insights = usePortfolioInsightsQuery(userId, flag)
    const { data: instruments, isError: instrumentsFailed } =
        useInstrumentsQuery(userId)
    // Started with the page's other queries; `AlertsPanel` renders this
    // cache entry.
    useAlertsQuery(userId, flag)
    const viewSent = useRef(false)
    const [reservation, setReservation] = useState<
        AllocationRowsReservation | undefined
    >(undefined)

    // Leaves for `/home` once the flag reads `false`. Offline, that
    // navigation could load neither the `/home` route's lazy module nor its
    // loader data, and the router would replace the shell with its error
    // page and keep the failed module load, so nothing would recover. The
    // page therefore waits until query-core reports the connection back,
    // rendering nothing of the feature meanwhile, so the shell's flag
    // observer stays to re-read the flag on reconnect. An unmount or the
    // flag turning `true` again ends the wait, which navigates at most once.
    useEffect(() => {
        if (flag) {
            return
        }
        if (onlineManager.isOnline()) {
            void navigate("/home", { replace: true })
            return
        }
        let navigated = false
        return onlineManager.subscribe((online) => {
            if (online && !navigated) {
                navigated = true
                void navigate("/home", { replace: true })
            }
        })
    }, [flag, navigate])

    useEffect(() => {
        if (insights.error && !isFeatureDisabledError(insights.error)) {
            console.error(
                "Could not load portfolio insights",
                loggableError(insights.error, userId)
            )
        }
    }, [insights.error])

    // Whether the account's figures were invalidated since they loaded, as a
    // trade or a balance change invalidates them through `portfolioKeys.all`.
    // An entry no page observes keeps its old figures until the next visit
    // refetches it, and a failed refetch leaves it invalidated as well. Read
    // from the cache during render: the invalidation alone may render
    // nothing, but the refetch that replaces those figures renders the page
    // as it starts and as it settles.
    const invalidated =
        useQueryClient().getQueryState(portfolioKeys.insights(userId))
            ?.isInvalidated === true
    // Figures known to be outdated while their refetch runs or waits for the
    // network: the page shows its loading state in their place, never the
    // outdated figures.
    const outdated =
        flag &&
        insights.isSuccess &&
        insights.fetchStatus !== "idle" &&
        invalidated

    // Sent once per mount, on the first successful result the page shows as
    // loaded whose own request is still current for the account shown. A
    // result invalidated since it loaded, as a trade or a balance change
    // invalidates it, is never reported; the event waits for its refetch and
    // reports that result. A failed refetch sends nothing, and a later one
    // that succeeds sends it. A cached result that has only aged is reported
    // at once, even while its background refresh runs. A refetch after the
    // event never sends it again. Current: the account, session and
    // activation it was requested under all still hold. Data cached under an
    // earlier session or activation, or for another account, is skipped, and
    // a result loaded afresh after an in-place account change or a shutdown
    // and resume while the page stays mounted still sends it. `dataUpdatedAt`
    // re-runs the check when a refetch returns equal data, which keeps its
    // reference but carries the context of the request that just returned it.
    const { data, dataUpdatedAt, status } = insights
    useEffect(() => {
        if (
            viewSent.current ||
            !flag ||
            data === undefined ||
            status !== "success" ||
            invalidated
        ) {
            return
        }
        const produced = featureResultContext(data)
        if (
            produced === undefined ||
            produced.userId !== userId ||
            !isCurrentFeatureContext(produced)
        ) {
            return
        }
        // Marked sent first, so a failed send is not retried on later renders.
        viewSent.current = true
        // The event is best effort, and its `reportError` fallback can throw
        // as well. That throw is logged whole rather than propagated (an
        // exception to the propagate-errors convention): propagating it from
        // this effect would replace the loaded page with the error page.
        try {
            BizEvents.portfolioInsightsView({
                accountId: userId,
                holdingCount: data.allocations.length,
                riskLevel: data.riskLevel,
            })
        } catch (error) {
            console.error(
                "[PortfolioInsights] portfolioInsightsView event failed",
                error
            )
        }
    }, [data, dataUpdatedAt, flag, invalidated, status, userId])

    // The figures are awaited while they load and while outdated ones reload.
    const awaitingFigures = flag && (insights.isPending || outdated)

    // The footprint the summary reserves while its figures load, decided
    // once per loading period of an account, in the first render that has
    // an estimate: at once from the record or the instruments already
    // cached, else when the page's instruments query settles, with its
    // listing or, on failure, the default. Figures that settle first end the
    // period with nothing reserved. Once decided, the count stays while the
    // placeholder or the error state shows it, so neither a later listing
    // nor a refetch resizes it. It is dropped once the figures show, the
    // flag turns off or the account changes, and the next loading period
    // decides afresh. A reload of outdated figures is a loading period too,
    // whose placeholder takes their place with the rows last shown, so the
    // alerts panel stays put. Kept in state and adjusted during render, so
    // the render that first has an estimate already shows its placeholder.
    let reserved =
        flag &&
        (!insights.isSuccess || outdated) &&
        reservation?.accountId === userId
            ? reservation
            : undefined
    if (reserved === undefined && awaitingFigures) {
        const rows = placeholderAllocationRows(
            rememberedAllocationRows(userId),
            instruments,
            instrumentsFailed
        )
        if (rows !== undefined) {
            reserved = { accountId: userId, rows }
        }
    }
    if (reserved !== reservation) {
        setReservation(reserved)
    }
    const reservedRows = reserved?.rows
    // While the figures load with no estimate yet, the page shows neither
    // the placeholder nor the alerts panel below it, so each first paints
    // where it stays: nothing follows the page, so the panel's arrival moves
    // nothing. The loading message shows in this state too.
    const estimating = awaitingFigures && reservedRows === undefined

    // The rows of the summary on screen, remembered for the account it shows
    // once it has rendered; the error state shows none, and outdated figures
    // are not on screen.
    const shownAllocationRows =
        flag && !insights.isError && !outdated && data !== undefined
            ? data.allocations.length
            : undefined
    useEffect(() => {
        if (shownAllocationRows !== undefined) {
            rememberAllocationRows(userId, shownAllocationRows)
        }
    }, [shownAllocationRows, userId])

    if (!flag) {
        return null
    }

    function renderSummary() {
        // The shared shutdown handles a 403 and no message is shown.
        if (isFeatureDisabledError(insights.error)) {
            return null
        }
        // One block keeps the page stack's spacing in every state. The status
        // region in it stays mounted, holds the loading message while the
        // figures load or outdated ones reload and is empty otherwise, and
        // takes no space: it lies over the block, with the message at the
        // block's end, over the placeholder, which holds the loaded summary's
        // place with one-line allocation rows, as tall as the loaded rows,
        // whose cells never wrap. While the estimate is unknown the block
        // holds the region alone, and the message starts at its top and
        // extends below it. The message is a new node in each of those two
        // places, keyed by the state, so it is inserted where it shows rather
        // than moved there, which the browser would count as a layout shift.
        return (
            <div className="insights-summary-block">
                <div id="insights-status" role="status">
                    {awaitingFigures && (
                        <AfterMount>
                            <p
                                id="insights-loading"
                                key={estimating ? "estimating" : "reserved"}
                            >
                                Loading portfolio insights…
                            </p>
                        </AfterMount>
                    )}
                </div>
                {renderSummaryResult()}
            </div>
        )
    }

    function renderSummaryResult() {
        if (insights.isError) {
            const message = (
                <div
                    id="insights-error"
                    className="status-message status-error"
                    role="alert"
                >
                    Could not load portfolio insights. Please try again later.
                </div>
            )
            if (reservedRows === undefined) {
                return message
            }
            // The footprint the placeholder reserved stays: the message
            // shows at its top, over the same placeholder kept hidden, so the
            // block keeps its height and the alerts panel does not move.
            return (
                <div className="insights-error-footprint">
                    {message}
                    <InsightsSummaryPlaceholder allocationRows={reservedRows} />
                </div>
            )
        }
        // `awaitingFigures`, as the flag is on here, written out so that the
        // loaded branch below knows the figures are present.
        if (insights.isPending || outdated) {
            return reservedRows === undefined ? null : (
                <InsightsSummaryPlaceholder allocationRows={reservedRows} />
            )
        }
        return <InsightsSummary insights={insights.data} />
    }

    return (
        // The inline `gap` follows the page stack of `Home.tsx`.
        <div
            id="portfolio-insights"
            className="form"
            style={{ gap: "var(--space-8)" }}
        >
            <h2>Portfolio Insights</h2>
            <p
                id="insights-disclaimer"
                className="status-message status-info"
                role="note"
            >
                Simulated demo data. Portfolio Insights is not financial advice.
            </p>
            {renderSummary()}
            {estimating ? null : (
                <AlertsPanel
                    accountId={userId}
                    instruments={instruments ?? []}
                />
            )}
        </div>
    )
}
