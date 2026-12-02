import "@testing-library/jest-dom/vitest"
import {
    act,
    cleanup,
    render,
    renderHook,
    screen,
    waitFor,
} from "@testing-library/react"
import { createMemoryRouter, RouterProvider } from "react-router"
import {
    QueryClient,
    QueryClientProvider,
    focusManager,
} from "@tanstack/react-query"
import { PortfolioInsights } from "../../pages/protected/PortfolioInsights"
import { BizEvents } from "../../api/bizEvents"
import { ApiError } from "../../api/http"
import type { PortfolioInsights as InsightsResponse } from "../../api/portfolioInsights/types"
import type { Alert } from "../../api/alerts/types"
import type { Instrument } from "../../api/instrument/types"
import { SESSION_KEY } from "../../contexts/AuthContext/storage"
import { useFormatter } from "../../contexts/FormatterContext/context"
import type { IFormatterContext } from "../../contexts/FormatterContext/types"
import { UserContextProvider } from "../../contexts/UserContext/context"
import { portfolioInsightsFlagQuery } from "../../hooks/useFeatureFlags"
import { portfolioInsightsQuery } from "../../hooks/usePortfolioInsights"
import {
    captureFeatureContext,
    onPortfolioInsightsDisabled,
    recordFeatureResultContext,
} from "../../utils/portfolioInsightsFeature"
import {
    alertKeys,
    featureFlagKeys,
    instrumentKeys,
    invalidateBalance,
    invalidateOnLogout,
    invalidateQuickTransaction,
    portfolioKeys,
} from "../../utils/queryKeys"
import { FormatterWrapper, ToastWrapper } from "../providers"

// Covers the page's own branches: loading, with the allocation rows its
// placeholder reserves, up to 100, from the row counts the page showed
// earlier in the session, which a logout forgets and no storage keeps, the
// cached instruments or, with neither, the instruments once they settle,
// before which it shows the loading message but neither the placeholder nor
// the alerts panel, and then a new message node in place of the first; error,
// which keeps a reserved footprint hidden under its message; disclaimer; and
// the view event, sent once per mount for the first result that is current
// for the request that produced it: after an in-place account change, only
// for the new account, after a shutdown and resume while the page stays
// mounted, for the result loaded afresh, and on a return after a trade or a
// balance change outdated the cached figures, for the refetched result only,
// with the loading state shown in place of the outdated figures meanwhile;
// fresh cached figures, and figures that have only aged while their
// background refresh runs, still send it at once. The 403 case checks that the
// shared shutdown, which the insights query runs, sets the flag false and
// that the page then leaves for /home; the page runs no shutdown itself, and
// renders nothing of the feature while that navigation is pending. The
// figures, the alerts panel and the flag query have their own suites.

/** The account the page opens with, also stored as the tab's session user. */
const ACCOUNT_ID = "ac000000-0000-4000-8000-000000000001"

/** The account the tab switches to in place while the page stays mounted. */
const OTHER_ACCOUNT_ID = "ac000000-0000-4000-8000-000000000002"

const TRAVEL_ID = "c0000000-0000-4000-8000-000000000001"
const HEALTH_ID = "c0000000-0000-4000-8000-000000000002"

/** Query-core's default delays before its three retries: 1 s, 2 s, 4 s. */
const DEFAULT_RETRY_BACKOFF_MS = 1_000 + 2_000 + 4_000

const FLAG_KEY = "GET /feature-flag-service/v1/flags/portfolio-insights-enabled"
const INSIGHTS_KEY = `GET /broker-service/v1/portfolio/insights/${ACCOUNT_ID}`
const INSTRUMENTS_KEY = `GET /broker-service/v1/instrument?accountId=${ACCOUNT_ID}`
const ALERTS_KEY = `GET /broker-service/v1/alerts?accountId=${ACCOUNT_ID}`
const NOTIFICATIONS_KEY = `GET /broker-service/v1/alerts/notifications?accountId=${ACCOUNT_ID}&unacknowledged=true`
const OTHER_INSIGHTS_KEY = `GET /broker-service/v1/portfolio/insights/${OTHER_ACCOUNT_ID}`
const OTHER_INSTRUMENTS_KEY = `GET /broker-service/v1/instrument?accountId=${OTHER_ACCOUNT_ID}`
const OTHER_ALERTS_KEY = `GET /broker-service/v1/alerts?accountId=${OTHER_ACCOUNT_ID}`
const OTHER_NOTIFICATIONS_KEY = `GET /broker-service/v1/alerts/notifications?accountId=${OTHER_ACCOUNT_ID}&unacknowledged=true`

const instruments: Instrument[] = [
    {
        id: TRAVEL_ID,
        code: "ETRAVE",
        name: "EasyTravel",
        description: "EasyTravel Incorporated",
        productId: 1,
        productName: "Share",
        price: {
            timestamp: "2026-01-01T09:00:00Z",
            open: 9.5,
            close: 10,
            low: 9.25,
            high: 10.25,
        },
        amount: 30,
    },
    {
        id: HEALTH_ID,
        code: "EHEALT",
        name: "EasyHealth",
        description: "EasyHealth Incorporated",
        productId: 1,
        productName: "Share",
        price: {
            timestamp: "2026-01-01T09:00:00Z",
            open: 19.5,
            close: 20,
            low: 19.25,
            high: 20.25,
        },
        amount: 5,
    },
]

const travelAllocation = {
    instrumentId: TRAVEL_ID,
    name: "EasyTravel",
    quantity: 30,
    value: 300,
    percent: 75,
}

const insights: InsightsResponse = {
    totalValue: 400,
    totalInvested: 350,
    unrealizedPnl: 50,
    unrealizedPnlPercent: 14.285714285714286,
    allocations: [
        travelAllocation,
        {
            instrumentId: HEALTH_ID,
            name: "EasyHealth",
            quantity: 5,
            value: 100,
            percent: 25,
        },
    ],
    largestPosition: travelAllocation,
    riskLevel: "HIGH",
}

/** The same holdings after the EasyTravel close moved from 10 to 11. */
const refreshedTravelAllocation = {
    ...travelAllocation,
    value: 330,
    percent: 76.74418604651163,
}

const refreshedInsights: InsightsResponse = {
    totalValue: 430,
    totalInvested: 350,
    unrealizedPnl: 80,
    unrealizedPnlPercent: 22.857142857142858,
    allocations: [
        refreshedTravelAllocation,
        {
            instrumentId: HEALTH_ID,
            name: "EasyHealth",
            quantity: 5,
            value: 100,
            percent: 23.25581395348837,
        },
    ],
    largestPosition: refreshedTravelAllocation,
    riskLevel: "HIGH",
}

/**
 * The portfolio of `OTHER_ACCOUNT_ID`: two equal positions, so the largest
 * (EasyTravel, the lower id) holds exactly 50% and the risk is MEDIUM.
 */
const otherTravelAllocation = {
    instrumentId: TRAVEL_ID,
    name: "EasyTravel",
    quantity: 10,
    value: 100,
    percent: 50,
}

const otherAccountInsights: InsightsResponse = {
    totalValue: 200,
    totalInvested: 180,
    unrealizedPnl: 20,
    unrealizedPnlPercent: 11.11111111111111,
    allocations: [
        otherTravelAllocation,
        {
            instrumentId: HEALTH_ID,
            name: "EasyHealth",
            quantity: 5,
            value: 100,
            percent: 50,
        },
    ],
    largestPosition: otherTravelAllocation,
    riskLevel: "MEDIUM",
}

const HOTELS_ID = "c0000000-0000-4000-8000-000000000003"

/**
 * The stub's holdings after a Quick Buy of a third instrument, EasyHotels:
 * EasyTravel then holds exactly 50%, so the risk is MEDIUM.
 */
const threeHoldingTravelAllocation = { ...travelAllocation, percent: 50 }

const threeHoldingInsights: InsightsResponse = {
    totalValue: 600,
    totalInvested: 550,
    unrealizedPnl: 50,
    unrealizedPnlPercent: 9.090909090909092,
    allocations: [
        threeHoldingTravelAllocation,
        {
            instrumentId: HOTELS_ID,
            name: "EasyHotels",
            quantity: 10,
            value: 200,
            percent: 33.333333333333336,
        },
        {
            instrumentId: HEALTH_ID,
            name: "EasyHealth",
            quantity: 5,
            value: 100,
            percent: 16.666666666666668,
        },
    ],
    largestPosition: threeHoldingTravelAllocation,
    riskLevel: "MEDIUM",
}

const noAlerts: Alert[] = []

type StubResponse = { status: number; body?: unknown }
type Handler = () => StubResponse | Promise<StubResponse>

/** Every request the page made, and those no handler expected. */
type FetchStub = { requests: string[]; unexpected: string[] }

function respond({ status, body }: StubResponse): Response {
    if (body === undefined) {
        return new Response(null, { status })
    }
    return new Response(JSON.stringify(body), {
        status,
        headers: { "Content-Type": "application/json" },
    })
}

/**
 * Answers the page's requests by `METHOD path?search`, with defaults for the
 * flag, instrument and alert reads. A request no handler expects is rejected
 * and recorded, and `afterEach` fails the case for it.
 */
function stubFetch(handlers: Record<string, Handler>): FetchStub {
    const defaults: Record<string, Handler> = {
        [FLAG_KEY]: () => ({
            status: 200,
            body: {
                id: "portfolio-insights-enabled",
                enabled: true,
                name: "Portfolio insights",
                description: "d",
                isModifiable: true,
                tag: "feature",
            },
        }),
        [INSIGHTS_KEY]: () => ({ status: 200, body: insights }),
        [INSTRUMENTS_KEY]: () => ({
            status: 200,
            body: { results: instruments },
        }),
        [ALERTS_KEY]: () => ({ status: 200, body: { results: noAlerts } }),
        [NOTIFICATIONS_KEY]: () => ({
            status: 200,
            body: { results: noAlerts },
        }),
    }
    const stub: FetchStub = { requests: [], unexpected: [] }
    vi.spyOn(window, "fetch").mockImplementation(
        async (
            input: RequestInfo | URL,
            init?: RequestInit
        ): Promise<Response> => {
            const href =
                typeof input === "string"
                    ? input
                    : input instanceof URL
                      ? input.href
                      : input.url
            const { pathname, search } = new URL(href)
            const key = `${init?.method ?? "GET"} ${pathname}${search}`
            stub.requests.push(key)
            const handler = handlers[key] ?? defaults[key]
            if (handler === undefined) {
                stub.unexpected.push(key)
                throw new Error(`Unexpected request ${key}`)
            }
            return respond(await handler())
        }
    )
    return stub
}

let client: QueryClient
let stub: FetchStub | undefined
let releaseHeld: (() => void)[] = []

/**
 * A handler whose response waits until the case calls `release`, or until
 * `afterEach` releases it.
 */
function releasableHandler(response: StubResponse): {
    handler: Handler
    release: () => void
} {
    let release: () => void = () => undefined
    const held = new Promise<void>((resolve) => {
        release = resolve
    })
    releaseHeld.push(release)
    return {
        handler: async () => {
            await held
            return response
        },
        release,
    }
}

/** A handler whose response waits until `afterEach` releases it. */
function heldHandler(response: StubResponse): Handler {
    return releasableHandler(response).handler
}

function insightsRequestCount(fetchStub: FetchStub): number {
    return fetchStub.requests.filter((key) => key === INSIGHTS_KEY).length
}

/** The abort signal of every insights request the page sent, in order. */
function insightsRequestSignals(): (AbortSignal | null | undefined)[] {
    return vi
        .mocked(window)
        .fetch.mock.calls.filter(([input, init]) => {
            const href =
                typeof input === "string"
                    ? input
                    : input instanceof URL
                      ? input.href
                      : input.url
            const { pathname, search } = new URL(href)
            return (
                `${init?.method ?? "GET"} ${pathname}${search}` === INSIGHTS_KEY
            )
        })
        .map(([, init]) => init?.signal)
}

/**
 * Renders `/insights` for `accountId`, `ACCOUNT_ID` unless given, which must
 * be the tab's session user. `switchAccount` moves the tab to another account
 * in place, as `AuthProvider` does: it stores the id as the session user,
 * then re-renders the user provider with it while the page stays mounted.
 * `homeLoader`, when given, is the `/home` route's loader: the page stays
 * mounted until it settles, as it does while the app's protected loaders run
 * for a navigation.
 */
function renderPage(
    queryClient: QueryClient,
    homeLoader?: () => Promise<null>,
    accountId = ACCOUNT_ID
) {
    const router = createMemoryRouter(
        [
            { path: "/insights", element: <PortfolioInsights /> },
            {
                path: "/home",
                loader: homeLoader,
                element: <p>home marker</p>,
            },
        ],
        { initialEntries: ["/insights"] }
    )
    const logoutHandler = vi.fn()
    const page = (userId: string) => (
        <QueryClientProvider client={queryClient}>
            <UserContextProvider userId={userId} logoutHandler={logoutHandler}>
                <FormatterWrapper>
                    <ToastWrapper>
                        <RouterProvider router={router} />
                    </ToastWrapper>
                </FormatterWrapper>
            </UserContextProvider>
        </QueryClientProvider>
    )
    const { rerender } = render(page(accountId))
    function switchAccount(userId: string): void {
        sessionStorage.setItem(SESSION_KEY, userId)
        rerender(page(userId))
    }
    return { router, switchAccount }
}

/** Advances the fake clock and lets the work it starts settle and render. */
async function advance(ms: number): Promise<void> {
    await act(async () => {
        await vi.advanceTimersByTimeAsync(ms)
    })
}

/**
 * The formatter `renderPage` gives the page, so an expected figure is the
 * page's own text for a response value.
 */
function pageFormatter(): IFormatterContext {
    const { result } = renderHook(() => useFormatter(), {
        wrapper: FormatterWrapper,
    })
    return result.current
}

/** Every id the loaded summary of `insights` shows, the figures and the table. */
const SUMMARY_IDS = [
    "insights-total-value",
    "insights-total-invested",
    "insights-unrealized-pnl",
    "insights-unrealized-pnl-percent",
    "insights-largest-position",
    "insights-risk-badge",
    "insights-allocations-heading",
    "insights-allocations",
]

/** What the loading placeholder reserves below its figure cards. */
type ReservedFootprint = { allocationRows: number; emptyStates: number }

/**
 * One reserved row: what the page reserves when it remembers no count, has
 * none of the account's instruments cached, and its instruments request
 * fails.
 */
const DEFAULT_FOOTPRINT: ReservedFootprint = {
    allocationRows: 1,
    emptyStates: 0,
}

/**
 * One reserved row per holding of the stub's instrument listing, EasyTravel
 * and EasyHealth: what the page reserves when it remembers no count and has
 * none of the account's instruments cached, once its instruments query loads
 * that listing.
 */
const LISTING_FOOTPRINT: ReservedFootprint = {
    allocationRows: 2,
    emptyStates: 0,
}

/**
 * An instrument listing of `count` instruments, the first `held` of them
 * owned; its ids differ from those of the stub's listing.
 */
function instrumentListing(count: number, held: number): Instrument[] {
    return Array.from({ length: count }, (_, index) => ({
        ...instruments[0],
        id: `d0000000-0000-4000-8000-${String(index).padStart(12, "0")}`,
        code: `EINS${index}`,
        name: `Instrument ${index}`,
        amount: index < held ? index + 1 : 0,
    }))
}

function reservedFootprint(): ReservedFootprint | null {
    const placeholder = document.querySelector(
        '.insights-content[aria-hidden="true"]'
    )
    if (placeholder === null) {
        return null
    }
    return {
        allocationRows: placeholder.querySelectorAll(
            "table.data-table tbody tr"
        ).length,
        emptyStates: placeholder.querySelectorAll("p.empty-state").length,
    }
}

/**
 * Waits until the loading placeholder shows, as it does once the page has a
 * row estimate; the loading message already shows before that.
 */
async function waitForPlaceholder(): Promise<void> {
    await waitFor(() => expect(reservedFootprint()).not.toBeNull())
}

/**
 * The stub's figures with `rows` allocations of their own, so the page shows
 * that many allocation rows; with none, the account holds nothing.
 */
function insightsWithRows(rows: number): InsightsResponse {
    const allocations = Array.from({ length: rows }, (_, index) => ({
        instrumentId: `e0000000-0000-4000-8000-${String(index).padStart(12, "0")}`,
        name: `Holding ${index}`,
        quantity: index + 1,
        value: 10,
        percent: 100 / rows,
    }))
    return {
        ...insights,
        allocations,
        largestPosition: rows === 0 ? null : allocations[0],
        riskLevel: rows === 0 ? null : insights.riskLevel,
    }
}

/** Allocation rows the page showed for an account earlier in the session. */
type Showing = { accountId: string; rows: number }

/**
 * A handler that answers its first requests with `answers`, one each in
 * order, and every later one with `rest`.
 */
function handlerSequence(answers: Handler[], rest: Handler): Handler {
    let served = 0
    return () => {
        const answer = served < answers.length ? answers[served] : rest
        served += 1
        return answer()
    }
}

/**
 * `OTHER_ACCOUNT_ID`'s instrument and alert reads, answered as the stub's
 * defaults answer those of `ACCOUNT_ID`.
 */
function otherAccountReads(): Record<string, Handler> {
    return {
        [OTHER_INSTRUMENTS_KEY]: () => ({
            status: 200,
            body: { results: instruments },
        }),
        [OTHER_ALERTS_KEY]: () => ({
            status: 200,
            body: { results: noAlerts },
        }),
        [OTHER_NOTIFICATIONS_KEY]: () => ({
            status: 200,
            body: { results: noAlerts },
        }),
    }
}

/**
 * The stub handlers of a case that first shows `showings`: each account's
 * insights requests answer its own showings in order, and every later one
 * waits until `afterEach`.
 */
function showingHandlers(showings: Showing[]): Record<string, Handler> {
    const insightsHandler = (accountId: string): Handler =>
        handlerSequence(
            showings
                .filter((showing) => showing.accountId === accountId)
                .map(({ rows }): Handler => () => ({
                    status: 200,
                    body: insightsWithRows(rows),
                })),
            heldHandler({ status: 200, body: insights })
        )
    return {
        ...otherAccountReads(),
        [INSIGHTS_KEY]: insightsHandler(ACCOUNT_ID),
        [OTHER_INSIGHTS_KEY]: insightsHandler(OTHER_ACCOUNT_ID),
    }
}

/**
 * Leaves the page and drops the figures and instruments from the cache, as
 * once they are garbage-collected, so the next render of the page loads them
 * again; the tab's session user is `ACCOUNT_ID` again.
 */
function leavePage(): void {
    cleanup()
    client.removeQueries({ queryKey: portfolioKeys.insightsAll })
    client.removeQueries({ queryKey: instrumentKeys.all })
    sessionStorage.setItem(SESSION_KEY, ACCOUNT_ID)
}

/**
 * Shows each of `showings` in order, as earlier visits to the page in this
 * session do: the page opens for the account as the tab's session user,
 * shows the figures `showingHandlers` answers and is left.
 */
async function showEarlier(showings: Showing[]): Promise<void> {
    for (const { accountId } of showings) {
        sessionStorage.setItem(SESSION_KEY, accountId)
        renderPage(client, undefined, accountId)
        // The total value of every `insightsWithRows` figure set.
        await screen.findByText("$400.00")
        leavePage()
    }
}

/**
 * The summary block's children, each by its id or else its class, the status
 * region's role and text, the reserved footprint, and whether the alerts
 * panel below the block is shown.
 */
function summaryAndPanel() {
    const block = document.querySelector(".insights-summary-block")
    const statusRegion = document.getElementById("insights-status")
    return {
        blockChildren: Array.from(
            block?.children ?? [],
            (child) => child.id || child.className
        ),
        status: {
            role: statusRegion?.getAttribute("role") ?? null,
            text: statusRegion?.textContent ?? null,
        },
        reserved: reservedFootprint(),
        panelShown: document.getElementById("alerts-panel") !== null,
    }
}

/** The text of each cell of each row of the loaded allocation table. */
function allocationRowTexts(): (string | null)[][] {
    return Array.from(
        document.querySelectorAll("#insights-allocations tbody tr"),
        (row) =>
            Array.from(row.querySelectorAll("td"), (cell) => cell.textContent)
    )
}

/** What `summaryAndPanel` reads while the placeholder of `reserved` shows. */
function reservingState(reserved: ReservedFootprint) {
    return {
        blockChildren: ["insights-status", "insights-content"],
        status: { role: "status", text: "Loading portfolio insights\u2026" },
        reserved,
        panelShown: true,
    }
}

describe("PortfolioInsights page", () => {
    beforeEach(() => {
        // Read by the activation guard every feature request passes through.
        sessionStorage.setItem(SESSION_KEY, ACCOUNT_ID)
        client = new QueryClient({
            defaultOptions: { queries: { retry: false } },
        })
        client.setQueryData(featureFlagKeys.portfolioInsights, true)
    })

    afterEach(() => {
        // Unmount first, so nothing released below reaches a mounted page and
        // restoring focus starts no read.
        cleanup()
        // Forgets the allocation rows the page remembered, as a logout does.
        invalidateOnLogout(client)
        focusManager.setFocused(undefined)
        releaseHeld.forEach((release) => release())
        releaseHeld = []
        client.clear()
        vi.useRealTimers()
        vi.restoreAllMocks()
        sessionStorage.clear()
        const unexpected = stub?.unexpected ?? []
        stub = undefined
        expect(unexpected).toEqual([])
    })

    it("portfolioInsightsPage_loading_showsLoadingMessage", () => {
        stub = stubFetch({
            [INSIGHTS_KEY]: heldHandler({ status: 200, body: insights }),
        })
        renderPage(client)

        // Shown as the first render completes, while the instruments still
        // load and nothing gives a row estimate yet.
        const loading = screen.getByText("Loading portfolio insights\u2026")
        expect(loading).toHaveAttribute("id", "insights-loading")
        // Announced through the summary's persistent status region.
        const statusRegion = document.getElementById("insights-status")
        expect(statusRegion).toHaveAttribute("role", "status")
        expect(statusRegion).toContainElement(loading)
    })

    // A status region inserted already holding its text may stay silent, so
    // the loading message enters the region one commit after the region
    // itself in either first-render state: with rows already reserved from
    // the cached instruments, or while the estimate is unknown. The
    // instruments request is held, so only the cache gives an estimate.
    it.each<{
        state: string
        cached?: Instrument[]
        reserved: ReservedFootprint | null
    }>([
        {
            state: "rows reserved from cached instruments",
            cached: instrumentListing(4, 2),
            reserved: { allocationRows: 2, emptyStates: 0 },
        },
        { state: "estimate unknown", reserved: null },
    ])(
        "portfolioInsightsPage_firstRender_addsLoadingMessageToPresentStatusRegion ($state)",
        async ({ cached, reserved }) => {
            if (cached !== undefined) {
                client.setQueryData(instrumentKeys.byUser(ACCOUNT_ID), cached)
            }
            stub = stubFetch({
                [INSIGHTS_KEY]: heldHandler({ status: 200, body: insights }),
                [INSTRUMENTS_KEY]: heldHandler({
                    status: 200,
                    body: { results: instruments },
                }),
            })
            const records: MutationRecord[] = []
            const observer = new MutationObserver((delivered) => {
                records.push(...delivered)
            })
            observer.observe(document.body, { childList: true, subtree: true })
            try {
                renderPage(client)
                await screen.findByText("Loading portfolio insights\u2026")
                records.push(...observer.takeRecords())
            } finally {
                observer.disconnect()
            }

            const statusRegion = document.getElementById("insights-status")
            const loading = document.getElementById("insights-loading")
            // The insertion that put the region in the page, and the one that
            // added the message as a node of its own.
            const regionInserted = records.findIndex((record) =>
                Array.from(record.addedNodes).some((node) =>
                    node.contains(statusRegion)
                )
            )
            const loadingAdded = records.find((record) =>
                Array.from(record.addedNodes).some((node) => node === loading)
            )
            expect({
                reserved: reservedFootprint(),
                loadingAddedTo:
                    loadingAdded?.target instanceof Element
                        ? loadingAdded.target.id
                        : null,
                regionPresentBefore:
                    loadingAdded !== undefined &&
                    regionInserted !== -1 &&
                    regionInserted < records.indexOf(loadingAdded),
            }).toEqual({
                reserved,
                loadingAddedTo: "insights-status",
                regionPresentBefore: true,
            })
        }
    )

    it("portfolioInsightsPage_loading_reservesSummaryWithHiddenPlaceholder", async () => {
        stub = stubFetch({
            [INSIGHTS_KEY]: heldHandler({ status: 200, body: insights }),
        })
        renderPage(client)
        // The placeholder shows once the instruments give a row estimate.
        await waitFor(() =>
            expect(document.querySelector(".insights-content")).not.toBeNull()
        )
        const loading = screen.getByText("Loading portfolio insights\u2026")

        const placeholder = document.querySelector(".insights-content")
        const statusRegion = document.getElementById("insights-status")
        expect({
            hidden: placeholder?.getAttribute("aria-hidden"),
            labels: Array.from(
                placeholder?.querySelectorAll(
                    ".insights-summary > .insights-figure > .form-label"
                ) ?? [],
                (label) => label.textContent
            ),
            allocationRows: placeholder?.querySelectorAll(
                "table.data-table tbody tr"
            ).length,
            idsInPlaceholder: Array.from(
                placeholder?.querySelectorAll("[id]") ?? [],
                (element) => element.id
            ),
            summaryIdsShown: SUMMARY_IDS.filter(
                (id) => document.getElementById(id) !== null
            ),
            statusHoldsLoading: statusRegion?.contains(loading),
            statusInsidePlaceholder: placeholder?.contains(statusRegion),
        }).toEqual({
            hidden: "true",
            labels: [
                "Total value",
                "Total invested",
                "Unrealized P/L",
                "Unrealized P/L %",
                "Largest position",
                "Risk",
            ],
            allocationRows: LISTING_FOOTPRINT.allocationRows,
            idsInPlaceholder: [],
            summaryIdsShown: [],
            statusHoldsLoading: true,
            statusInsidePlaceholder: false,
        })
    })

    it("portfolioInsightsPage_loaded_replacesPlaceholderWithFigures", async () => {
        const { handler, release } = releasableHandler({
            status: 200,
            body: insights,
        })
        stub = stubFetch({ [INSIGHTS_KEY]: handler })
        renderPage(client)
        await waitForPlaceholder()

        release()

        expect(await screen.findByText("$400.00")).toHaveAttribute(
            "id",
            "insights-total-value"
        )
        expect({
            loadingShown:
                screen.queryByText("Loading portfolio insights\u2026") !== null,
            placeholders: document.querySelectorAll(
                '.insights-content[aria-hidden="true"]'
            ).length,
            summaries: document.querySelectorAll(".insights-content").length,
            summaryIdCounts: SUMMARY_IDS.map(
                (id) => document.querySelectorAll(`#${id}`).length
            ),
        }).toEqual({
            loadingShown: false,
            placeholders: 0,
            summaries: 1,
            summaryIdCounts: SUMMARY_IDS.map(() => 1),
        })
    })

    // The placeholder reserves the row count the page last showed for the
    // account earlier in the session, so figures that load again keep the
    // alerts panel in place; with none of the account's instruments cached,
    // an account it showed nothing for reserves one row per holding of the
    // listing its instruments query loads.
    it.each<{
        shown: string
        earlier: Showing[]
        reserved: ReservedFootprint
    }>([
        {
            shown: "0 rows",
            earlier: [{ accountId: ACCOUNT_ID, rows: 0 }],
            reserved: { allocationRows: 0, emptyStates: 1 },
        },
        {
            shown: "1 row",
            earlier: [{ accountId: ACCOUNT_ID, rows: 1 }],
            reserved: { allocationRows: 1, emptyStates: 0 },
        },
        {
            shown: "15 rows, then another account's 3",
            earlier: [
                { accountId: ACCOUNT_ID, rows: 15 },
                { accountId: OTHER_ACCOUNT_ID, rows: 3 },
            ],
            reserved: { allocationRows: 15, emptyStates: 0 },
        },
        {
            shown: "15 rows, then 4",
            earlier: [
                { accountId: ACCOUNT_ID, rows: 15 },
                { accountId: ACCOUNT_ID, rows: 4 },
            ],
            reserved: { allocationRows: 4, emptyStates: 0 },
        },
        { shown: "nothing", earlier: [], reserved: LISTING_FOOTPRINT },
        {
            shown: "only another account's 15 rows",
            earlier: [{ accountId: OTHER_ACCOUNT_ID, rows: 15 }],
            reserved: LISTING_FOOTPRINT,
        },
    ])(
        "portfolioInsightsPage_loading_reservesRememberedAllocationRows (shown: $shown)",
        async ({ earlier, reserved }) => {
            stub = stubFetch(showingHandlers(earlier))
            await showEarlier(earlier)

            renderPage(client)
            await waitForPlaceholder()

            expect(reservedFootprint()).toEqual(reserved)
        }
    )

    // With no count shown earlier in the session, as on the page's first
    // visit after /home or /instruments cached the account's instruments, the
    // placeholder reserves one row per holding they list. A remembered count
    // still wins, and with neither it reserves once the page's instruments
    // query loads the stub's listing, two holdings. Otherwise that query
    // reloads the listing while the figures load, and the reservation stays
    // as it started.
    it.each<{
        known: string
        earlier?: Showing[]
        cached?: { accountId: string; listing: Instrument[] }
        reserved: ReservedFootprint
    }>([
        {
            known: "3 cached instruments, none held",
            cached: { accountId: ACCOUNT_ID, listing: instrumentListing(3, 0) },
            reserved: { allocationRows: 0, emptyStates: 1 },
        },
        {
            known: "4 cached instruments, 2 held",
            cached: { accountId: ACCOUNT_ID, listing: instrumentListing(4, 2) },
            reserved: { allocationRows: 2, emptyStates: 0 },
        },
        {
            known: "16 cached instruments, 15 held",
            cached: {
                accountId: ACCOUNT_ID,
                listing: instrumentListing(16, 15),
            },
            reserved: { allocationRows: 15, emptyStates: 0 },
        },
        {
            known: "another account's 3 rows shown, 15 cached holdings",
            earlier: [{ accountId: OTHER_ACCOUNT_ID, rows: 3 }],
            cached: {
                accountId: ACCOUNT_ID,
                listing: instrumentListing(16, 15),
            },
            reserved: { allocationRows: 15, emptyStates: 0 },
        },
        {
            known: "3 rows shown, 15 cached holdings",
            earlier: [{ accountId: ACCOUNT_ID, rows: 3 }],
            cached: {
                accountId: ACCOUNT_ID,
                listing: instrumentListing(16, 15),
            },
            reserved: { allocationRows: 3, emptyStates: 0 },
        },
        {
            known: "0 rows shown, 2 cached holdings",
            earlier: [{ accountId: ACCOUNT_ID, rows: 0 }],
            cached: { accountId: ACCOUNT_ID, listing: instrumentListing(4, 2) },
            reserved: { allocationRows: 0, emptyStates: 1 },
        },
        {
            known: "only another account's cached holdings",
            cached: {
                accountId: OTHER_ACCOUNT_ID,
                listing: instrumentListing(16, 15),
            },
            reserved: LISTING_FOOTPRINT,
        },
        { known: "nothing", reserved: LISTING_FOOTPRINT },
    ])(
        "portfolioInsightsPage_loading_reservesRememberedElseCachedHoldingRows (known: $known)",
        async ({ earlier = [], cached, reserved }) => {
            stub = stubFetch(showingHandlers(earlier))
            await showEarlier(earlier)
            if (cached !== undefined) {
                client.setQueryData(
                    instrumentKeys.byUser(cached.accountId),
                    cached.listing
                )
            }
            renderPage(client)
            await waitForPlaceholder()
            const reservedAtStart = reservedFootprint()

            await waitFor(() =>
                expect(
                    client.getQueryData(instrumentKeys.byUser(ACCOUNT_ID))
                ).toEqual(instruments)
            )

            expect({
                reservedAtStart,
                reservedAfterListing: reservedFootprint(),
            }).toEqual({
                reservedAtStart: reserved,
                reservedAfterListing: reserved,
            })
        }
    )

    // The placeholder reserves at most 100 rows, whether its estimate comes
    // from the cached holdings or from a count shown earlier in the session.
    it.each<{ known: string; earlier?: Showing[]; cachedHoldings?: number }>([
        { known: "100 cached holdings", cachedHoldings: 100 },
        { known: "101 cached holdings", cachedHoldings: 101 },
        { known: "150 cached holdings", cachedHoldings: 150 },
        {
            known: "150 rows shown",
            earlier: [{ accountId: ACCOUNT_ID, rows: 150 }],
        },
    ])(
        "portfolioInsightsPage_loading_reservesAtMostOneHundredRows ($known)",
        async ({ earlier = [], cachedHoldings }) => {
            stub = stubFetch(showingHandlers(earlier))
            await showEarlier(earlier)
            if (cachedHoldings !== undefined) {
                client.setQueryData(
                    instrumentKeys.byUser(ACCOUNT_ID),
                    instrumentListing(cachedHoldings, cachedHoldings)
                )
            }
            renderPage(client)
            await screen.findByText("Loading portfolio insights\u2026")

            expect(reservedFootprint()).toEqual({
                allocationRows: 100,
                emptyStates: 0,
            })
        }
    )

    // With no count shown earlier in the session and none of the account's
    // instruments cached, as on a document load of /insights in a new tab,
    // the page shows only the status region with the loading message until
    // its instruments query settles. Then the placeholder and the alerts
    // panel appear together, so the panel first paints where it stays, and
    // a new loading message node at the placeholder's end replaces the
    // first, so the message is inserted there rather than moved. A later
    // listing never resizes the reservation.
    it.each<{
        instruments: string
        response: StubResponse
        reserved: ReservedFootprint
    }>([
        {
            instruments: "4 listed, 3 held",
            response: {
                status: 200,
                body: { results: instrumentListing(4, 3) },
            },
            reserved: { allocationRows: 3, emptyStates: 0 },
        },
        {
            instruments: "3 listed, none held",
            response: {
                status: 200,
                body: { results: instrumentListing(3, 0) },
            },
            reserved: { allocationRows: 0, emptyStates: 1 },
        },
        {
            instruments: "request failed",
            response: { status: 500 },
            reserved: DEFAULT_FOOTPRINT,
        },
    ])(
        "portfolioInsightsPage_nothingKnown_reservesOnceInstrumentsSettle (instruments: $instruments)",
        async ({ response, reserved }) => {
            const firstListing = releasableHandler(response)
            const relisting = instrumentListing(16, 15)
            let listings = 0
            stub = stubFetch({
                [INSIGHTS_KEY]: heldHandler({ status: 200, body: insights }),
                [INSTRUMENTS_KEY]: () => {
                    listings += 1
                    return listings === 1
                        ? firstListing.handler()
                        : { status: 200, body: { results: relisting } }
                },
            })
            renderPage(client)
            // The alerts list has loaded, so the page has rendered what it
            // shows before the instruments settle.
            await waitFor(() =>
                expect(
                    client.getQueryState(alertKeys.list(ACCOUNT_ID))?.status
                ).toBe("success")
            )
            const whileEstimating = summaryAndPanel()
            const loadingWhileEstimating =
                document.getElementById("insights-loading")

            firstListing.release()
            await waitForPlaceholder()
            const onceSettled = summaryAndPanel()
            const loadingOnceSettled =
                document.getElementById("insights-loading")
            await act(async () => {
                await client.refetchQueries({
                    queryKey: instrumentKeys.byUser(ACCOUNT_ID),
                })
            })

            expect({
                whileEstimating,
                onceSettled,
                loadingNodeReplaced:
                    loadingWhileEstimating !== null &&
                    loadingOnceSettled !== null &&
                    loadingOnceSettled !== loadingWhileEstimating &&
                    !loadingWhileEstimating.isConnected,
                afterRelisting: summaryAndPanel(),
                relisted: client.getQueryData(
                    instrumentKeys.byUser(ACCOUNT_ID)
                ),
            }).toEqual({
                whileEstimating: {
                    blockChildren: ["insights-status"],
                    status: {
                        role: "status",
                        text: "Loading portfolio insights\u2026",
                    },
                    reserved: null,
                    panelShown: false,
                },
                onceSettled: reservingState(reserved),
                loadingNodeReplaced: true,
                afterRelisting: reservingState(reserved),
                relisted: relisting,
            })
        }
    )

    // Figures that settle before any estimate, loaded or failed, end the
    // loading period with nothing reserved: the page shows them, or the
    // error message, with the alerts panel, and the instruments that arrive
    // later reserve nothing.
    it.each<{
        figures: string
        response: StubResponse
        shown: string
        blockChildren: string[]
    }>([
        {
            figures: "loaded",
            response: { status: 200, body: insights },
            shown: "$400.00",
            blockChildren: ["insights-status", "insights-content"],
        },
        {
            figures: "failed",
            response: { status: 500 },
            shown: "Could not load portfolio insights. Please try again later.",
            blockChildren: ["insights-status", "insights-error"],
        },
    ])(
        "portfolioInsightsPage_figuresSettleBeforeInstruments_reservesNothing ($figures)",
        async ({ response, shown, blockChildren }) => {
            // The page logs a failure; the log itself is not under test.
            vi.spyOn(console, "error").mockImplementation(() => undefined)
            vi.useFakeTimers({ shouldAdvanceTime: true })
            const listing = releasableHandler({
                status: 200,
                body: { results: instruments },
            })
            stub = stubFetch({
                [INSIGHTS_KEY]: () => response,
                [INSTRUMENTS_KEY]: listing.handler,
            })
            renderPage(client)
            // A failure shows once the back-off before its three retries has
            // elapsed.
            for (
                let elapsed = 0;
                elapsed <= DEFAULT_RETRY_BACKOFF_MS;
                elapsed += 1_000
            ) {
                await advance(1_000)
            }
            await screen.findByText(shown)
            const beforeListing = summaryAndPanel()

            listing.release()
            await waitFor(() =>
                expect(
                    client.getQueryData(instrumentKeys.byUser(ACCOUNT_ID))
                ).toEqual(instruments)
            )

            const settled = {
                blockChildren,
                status: { role: "status", text: "" },
                reserved: null,
                panelShown: true,
            }
            expect({
                beforeListing,
                afterListing: summaryAndPanel(),
            }).toEqual({ beforeListing: settled, afterListing: settled })
        }
    )

    // Each account's loading period reserves the rows the page last showed
    // for that account, whichever account it showed in between, and showing
    // an account's figures replaces its own count only.
    it("portfolioInsightsPage_accountChangedInPlace_reservesAndRemembersRowsPerAccount", async () => {
        const otherAccount = releasableHandler({
            status: 200,
            body: {
                ...otherAccountInsights,
                allocations: [otherTravelAllocation],
            },
        })
        const fetchStub = stubFetch({
            ...otherAccountReads(),
            [INSIGHTS_KEY]: handlerSequence(
                [() => ({ status: 200, body: insightsWithRows(4) })],
                heldHandler({ status: 200, body: insights })
            ),
            [OTHER_INSIGHTS_KEY]: handlerSequence(
                [
                    () => ({ status: 200, body: insightsWithRows(3) }),
                    otherAccount.handler,
                ],
                heldHandler({ status: 200, body: insights })
            ),
        })
        stub = fetchStub
        await showEarlier([{ accountId: OTHER_ACCOUNT_ID, rows: 3 }])
        const first = renderPage(client)
        await screen.findByText("$400.00")

        // The first account's four rows were shown; the other account's
        // figures load while the page stays mounted.
        first.switchAccount(OTHER_ACCOUNT_ID)
        await screen.findByText("Loading portfolio insights\u2026")
        const reservedForOther = reservedFootprint()
        otherAccount.release()
        await screen.findByText("$200.00")

        // Both accounts' figures load again, the other account's while the
        // first account's still load.
        leavePage()
        const later = renderPage(client)
        await screen.findByText("Loading portfolio insights\u2026")
        const reservedForFirstLater = reservedFootprint()
        later.switchAccount(OTHER_ACCOUNT_ID)
        await waitFor(() =>
            expect(
                fetchStub.requests.filter((key) => key === OTHER_INSIGHTS_KEY)
            ).toHaveLength(3)
        )

        expect({
            reservedForOther,
            reservedForFirstLater,
            reservedForOtherLater: reservedFootprint(),
        }).toEqual({
            reservedForOther: { allocationRows: 3, emptyStates: 0 },
            reservedForFirstLater: { allocationRows: 4, emptyStates: 0 },
            reservedForOtherLater: { allocationRows: 1, emptyStates: 0 },
        })
    })

    // A reservation belongs to the account it was decided for: an in-place
    // switch while the first account's figures still load decides it afresh
    // from the new account's own cached holdings.
    it("portfolioInsightsPage_accountChangedWhileLoading_reservesNewAccountsRows", async () => {
        client.setQueryData(
            instrumentKeys.byUser(ACCOUNT_ID),
            instrumentListing(4, 3)
        )
        client.setQueryData(
            instrumentKeys.byUser(OTHER_ACCOUNT_ID),
            instrumentListing(6, 5)
        )
        const fetchStub = stubFetch({
            ...otherAccountReads(),
            [INSIGHTS_KEY]: heldHandler({ status: 200, body: insights }),
            [OTHER_INSIGHTS_KEY]: heldHandler({
                status: 200,
                body: otherAccountInsights,
            }),
        })
        stub = fetchStub
        const { switchAccount } = renderPage(client)
        await screen.findByText("Loading portfolio insights\u2026")
        const reservedForFirst = reservedFootprint()

        switchAccount(OTHER_ACCOUNT_ID)
        await waitFor(() =>
            expect(fetchStub.requests).toContain(OTHER_INSIGHTS_KEY)
        )

        expect({
            reservedForFirst,
            reservedForOther: reservedFootprint(),
        }).toEqual({
            reservedForFirst: { allocationRows: 3, emptyStates: 0 },
            reservedForOther: { allocationRows: 5, emptyStates: 0 },
        })
    })

    // The counts live in memory only: loading and leaving the page writes
    // nothing to sessionStorage, which keeps only the session user the case
    // stored.
    it("portfolioInsightsPage_loadedAndLeft_writesNothingToSessionStorage", async () => {
        stub = stubFetch({})
        renderPage(client)
        await screen.findByText("$400.00")
        // Unmounting runs every effect still pending.
        cleanup()

        expect(
            Array.from({ length: sessionStorage.length }, (_, index) =>
                sessionStorage.key(index)
            )
        ).toEqual([SESSION_KEY])
    })

    // A logout forgets every count the page showed: when the same account
    // logs in again, its next loading period reserves the rows of the listing
    // its instruments query loads, two, not the five shown before.
    it("portfolioInsightsPage_logoutAfterShowingRows_forgetsShownRowCount", async () => {
        const earlier = [{ accountId: ACCOUNT_ID, rows: 5 }]
        stub = stubFetch(showingHandlers(earlier))
        await showEarlier(earlier)

        invalidateOnLogout(client)
        renderPage(client)
        await waitForPlaceholder()

        expect(reservedFootprint()).toEqual(LISTING_FOOTPRINT)
    })

    it("portfolioInsightsPage_unmountedWhileLoading_abortsInsightsRequest", async () => {
        const fetchStub = stubFetch({
            [INSIGHTS_KEY]: heldHandler({ status: 200, body: insights }),
        })
        stub = fetchStub
        renderPage(client)
        await waitFor(() => expect(insightsRequestCount(fetchStub)).toBe(1))

        // The page is the insights query's only observer.
        cleanup()

        expect(
            insightsRequestSignals().map((signal) => signal?.aborted)
        ).toEqual([true])
    })

    // A 200 that breaks the contract must fail like a 500, never in render.
    it.each<{ failure: string; response: StubResponse }>([
        { failure: "status 500", response: { status: 500 } },
        {
            failure: "200 without allocations",
            response: {
                status: 200,
                body: { ...insights, allocations: undefined },
            },
        },
        {
            failure: "200 with an unknown risk level",
            response: { status: 200, body: { ...insights, riskLevel: "LOW_" } },
        },
    ])(
        "portfolioInsightsPage_requestFails_showsErrorKeepsLayout ($failure)",
        async ({ response }) => {
            // The page logs the failure; the log itself is not under test.
            vi.spyOn(console, "error").mockImplementation(() => undefined)
            vi.useFakeTimers({ shouldAdvanceTime: true })
            stub = stubFetch({ [INSIGHTS_KEY]: () => response })
            renderPage(client)

            // Feature queries keep the default back-off before each of their
            // three retries, so the error shows only once all of it elapsed.
            for (
                let elapsed = 0;
                elapsed <= DEFAULT_RETRY_BACKOFF_MS;
                elapsed += 1_000
            ) {
                await advance(1_000)
            }

            expect(
                await screen.findByText(
                    "Could not load portfolio insights. Please try again later."
                )
            ).toHaveAttribute("id", "insights-error")
            // Other regions of the page may be alert regions too.
            expect(screen.getAllByRole("alert")).toContain(
                screen.getByText(
                    "Could not load portfolio insights. Please try again later."
                )
            )
            expect(document.getElementById("alerts-panel")).toBeInTheDocument()
        }
    )

    // A failure after the placeholder showed keeps its footprint: the error
    // message sits at the top of the block, in one cell with the same
    // placeholder kept hidden, so the block keeps its height and the same
    // alerts panel stays below it.
    it.each<{ holdings: number; reserved: ReservedFootprint }>([
        { holdings: 15, reserved: { allocationRows: 15, emptyStates: 0 } },
        { holdings: 0, reserved: { allocationRows: 0, emptyStates: 1 } },
    ])(
        "portfolioInsightsPage_requestFailsWithReservedRows_keepsHiddenFootprintUnderError (cached holdings: $holdings)",
        async ({ holdings, reserved }) => {
            // The page logs the failure; the log itself is not under test.
            vi.spyOn(console, "error").mockImplementation(() => undefined)
            vi.useFakeTimers({ shouldAdvanceTime: true })
            client.setQueryData(
                instrumentKeys.byUser(ACCOUNT_ID),
                instrumentListing(16, holdings)
            )
            stub = stubFetch({ [INSIGHTS_KEY]: () => ({ status: 503 }) })
            renderPage(client)
            await screen.findByText("Loading portfolio insights\u2026")
            const whileLoading = summaryAndPanel()
            const panelWhileLoading = document.getElementById("alerts-panel")

            for (
                let elapsed = 0;
                elapsed <= DEFAULT_RETRY_BACKOFF_MS;
                elapsed += 1_000
            ) {
                await advance(1_000)
            }
            const message = await screen.findByText(
                "Could not load portfolio insights. Please try again later."
            )
            const footprint = document.querySelector(
                ".insights-summary-block > .insights-error-footprint"
            )

            expect({
                whileLoading,
                failed: summaryAndPanel(),
                footprintChildren: Array.from(
                    footprint?.children ?? [],
                    (child) => child.id || child.className
                ),
                message: {
                    id: message.id,
                    className: message.className,
                    role: message.getAttribute("role"),
                },
                samePanel:
                    document.getElementById("alerts-panel") ===
                    panelWhileLoading,
            }).toEqual({
                whileLoading: reservingState(reserved),
                failed: {
                    blockChildren: [
                        "insights-status",
                        "insights-error-footprint",
                    ],
                    status: { role: "status", text: "" },
                    reserved,
                    panelShown: true,
                },
                footprintChildren: ["insights-error", "insights-content"],
                message: {
                    id: "insights-error",
                    className: "status-message status-error",
                    role: "alert",
                },
                samePanel: true,
            })
        }
    )

    it("portfolioInsightsPage_requestFails_logsEndpointTemplateWithoutAccountId", async () => {
        const consoleError = vi
            .spyOn(console, "error")
            .mockImplementation(() => undefined)
        vi.useFakeTimers({ shouldAdvanceTime: true })
        stub = stubFetch({ [INSIGHTS_KEY]: () => ({ status: 500 }) })
        renderPage(client)
        for (
            let elapsed = 0;
            elapsed <= DEFAULT_RETRY_BACKOFF_MS;
            elapsed += 1_000
        ) {
            await advance(1_000)
        }
        await waitFor(() =>
            expect(consoleError).toHaveBeenCalledWith(
                "Could not load portfolio insights",
                expect.anything()
            )
        )

        const logged = consoleError.mock.calls.find(
            ([message]) => message === "Could not load portfolio insights"
        )?.[1] as Error & { status?: number; endpoint?: string }
        const queryError = client.getQueryState(
            portfolioKeys.insights(ACCOUNT_ID)
        )?.error

        expect({
            logged: {
                name: logged.name,
                status: logged.status,
                endpoint: logged.endpoint,
                message: logged.message,
                stackHasAccountId: (logged.stack ?? "").includes(
                    `/insights/${ACCOUNT_ID}`
                ),
            },
            queryError: {
                isApiError: queryError instanceof ApiError,
                url: queryError instanceof ApiError ? queryError.url : null,
            },
        }).toEqual({
            logged: {
                name: "ApiError",
                status: 500,
                endpoint: "/broker-service/v1/portfolio/insights/{id}",
                message:
                    "HTTP 500 for /broker-service/v1/portfolio/insights/{id}",
                stackHasAccountId: false,
            },
            queryError: {
                isApiError: true,
                url: `${window.location.origin}/broker-service/v1/portfolio/insights/${ACCOUNT_ID}`,
            },
        })
    })

    // The parser's error for a body that is not JSON quotes the body; only the
    // content-safe error of the parse boundary may reach the console.
    it("portfolioInsightsPage_malformedJsonBody_logsNeitherBodyNorAccountId", async () => {
        const marker = "LEAK4d1c"
        const spies = {
            error: vi
                .spyOn(console, "error")
                .mockImplementation(() => undefined),
            warn: vi.spyOn(console, "warn").mockImplementation(() => undefined),
            info: vi.spyOn(console, "info").mockImplementation(() => undefined),
            debug: vi
                .spyOn(console, "debug")
                .mockImplementation(() => undefined),
            log: vi.spyOn(console, "log").mockImplementation(() => undefined),
        }
        /** A console argument as text, error message and stack included. */
        const consoleText = (value: unknown): string =>
            JSON.stringify(value, (_key, item: unknown) =>
                item instanceof Error
                    ? {
                          ...item,
                          name: item.name,
                          message: item.message,
                          stack: item.stack,
                      }
                    : item
            ) ?? String(value)
        vi.useFakeTimers({ shouldAdvanceTime: true })
        stub = stubFetch({})
        const answer = vi.mocked(window).fetch.getMockImplementation()
        vi.mocked(window).fetch.mockImplementation((input, init) => {
            const href =
                typeof input === "string"
                    ? input
                    : input instanceof URL
                      ? input.href
                      : input.url
            const { pathname, search } = new URL(href)
            if (
                `${init?.method ?? "GET"} ${pathname}${search}` === INSIGHTS_KEY
            ) {
                return Promise.resolve(
                    new Response(`<${marker}>`, {
                        status: 200,
                        headers: { "Content-Type": "application/json" },
                    })
                )
            }
            return answer === undefined
                ? Promise.reject(new Error("fetch is not stubbed"))
                : answer(input, init)
        })
        renderPage(client)
        for (
            let elapsed = 0;
            elapsed <= DEFAULT_RETRY_BACKOFF_MS;
            elapsed += 1_000
        ) {
            await advance(1_000)
        }
        await waitFor(() =>
            expect(spies.error).toHaveBeenCalledWith(
                "Could not load portfolio insights",
                expect.anything()
            )
        )

        const logged = spies.error.mock.calls.find(
            ([message]) => message === "Could not load portfolio insights"
        )?.[1] as Error
        const shown = Object.values(spies)
            .flatMap((spy): unknown[] => spy.mock.calls.flat())
            .map(consoleText)
            .join("\n")
        expect({
            loggedName: logged.name,
            errorShown:
                screen.queryByText(
                    "Could not load portfolio insights. Please try again later."
                ) !== null,
            leaked: [marker, `/insights/${ACCOUNT_ID}`].filter((part) =>
                shown.includes(part)
            ),
        }).toEqual({
            loggedName: "MalformedJsonError",
            errorShown: true,
            leaked: [],
        })
    })

    it("portfolioInsightsPage_forbidden_shutsDownAndNavigatesHome", async () => {
        stub = stubFetch({ [INSIGHTS_KEY]: () => ({ status: 403 }) })
        const { router } = renderPage(client)

        expect(await screen.findByText("home marker")).toBeInTheDocument()
        expect(router.state.location.pathname).toBe("/home")
        expect(client.getQueryData(featureFlagKeys.portfolioInsights)).toBe(
            false
        )
    })

    // The page stays mounted until the navigation to /home settles, and in
    // the meantime it renders nothing of the feature, whichever way the flag
    // turned off.
    it.each<{
        trigger: string
        turnOff: (queryClient: QueryClient) => void
    }>([
        // Run on a 403 or a flag read answering false; drops the page's data.
        {
            trigger: "the shared shutdown",
            turnOff: onPortfolioInsightsDisabled,
        },
        // The flag alone reading false, with the page's data still cached.
        {
            trigger: "the flag query reading false",
            turnOff: (queryClient) => {
                queryClient.setQueryData(
                    featureFlagKeys.portfolioInsights,
                    false
                )
            },
        },
    ])(
        "portfolioInsightsPage_flagTurnsOffWhileNavigating_rendersNothing ($trigger)",
        async ({ turnOff }) => {
            stub = stubFetch({})
            // Held until the case releases it, or else until `afterEach`.
            let releaseHome: () => void = () => undefined
            const homeHeld = new Promise<void>((resolve) => {
                releaseHome = resolve
                releaseHeld.push(resolve)
            })
            const { router } = renderPage(client, async () => {
                await homeHeld
                return null
            })
            await screen.findByText("$400.00")
            await waitFor(() =>
                expect(document.getElementById("alerts-panel")).not.toBeNull()
            )

            act(() => {
                turnOff(client)
            })
            await waitFor(() =>
                expect(router.state.navigation.location?.pathname).toBe("/home")
            )

            expect({
                location: router.state.location.pathname,
                shown: [
                    "#portfolio-insights",
                    "#insights-disclaimer",
                    ".insights-summary-block",
                    "#insights-status",
                    "#alerts-panel",
                ].filter(
                    (selector) => document.querySelector(selector) !== null
                ),
                heading:
                    screen.queryByRole("heading", {
                        name: "Portfolio Insights",
                    }) !== null,
                figures: screen.queryByText("$400.00") !== null,
            }).toEqual({
                location: "/insights",
                shown: [],
                heading: false,
                figures: false,
            })

            releaseHome()
            expect(await screen.findByText("home marker")).toBeInTheDocument()
            expect(router.state.location.pathname).toBe("/home")
        }
    )

    it("portfolioInsightsPage_loaded_keepsEmptyStatusRegion", async () => {
        stub = stubFetch({})
        renderPage(client)
        // The loaded total value: the summary has replaced the loading state.
        await screen.findByText("$400.00")

        // The region outlives the loading text, so a later loading state is
        // added to a region that is already present and gets announced.
        const statusRegion = document.getElementById("insights-status")
        expect(statusRegion).toHaveAttribute("role", "status")
        expect(statusRegion).toBeEmptyDOMElement()
    })

    it("portfolioInsightsPage_disclaimer_isShown", async () => {
        stub = stubFetch({})
        renderPage(client)

        expect(
            await screen.findByText(
                "Simulated demo data. Portfolio Insights is not financial advice."
            )
        ).toHaveAttribute("id", "insights-disclaimer")
    })

    // A trade or a balance change refreshes the figures through the
    // invalidator its forms already call, which reaches the insights query
    // only through the `portfolioKeys.all` prefix. The page then shows the
    // refreshed figures and sends no second view event.
    it.each<{
        name: string
        invalidate: (queryClient: QueryClient) => Promise<void>
    }>([
        // QuickBuyForm and QuickSellForm.
        {
            name: "invalidateQuickTransaction",
            invalidate: invalidateQuickTransaction,
        },
        // DepositForm and WithdrawForm.
        { name: "invalidateBalance", invalidate: invalidateBalance },
    ])(
        "portfolioInsightsPage_loaded_sendsViewEventOnce (refreshed by $name)",
        async ({ invalidate }) => {
            const { formatCurrency, formatPercent } = pageFormatter()
            const viewSpy = vi
                .spyOn(BizEvents, "portfolioInsightsView")
                .mockImplementation(() => undefined)
            let served = 0
            const fetchStub = stubFetch({
                [INSIGHTS_KEY]: () => {
                    served += 1
                    return {
                        status: 200,
                        body: served === 1 ? insights : refreshedInsights,
                    }
                },
            })
            stub = fetchStub
            renderPage(client)
            await waitFor(() => expect(viewSpy).toHaveBeenCalledTimes(1))
            const fetchedBefore = insightsRequestCount(fetchStub)

            // The invalidator settles once the refetches it starts have.
            await act(async () => {
                await invalidate(client)
            })
            expect(insightsRequestCount(fetchStub)).toBe(fetchedBefore + 1)
            // Query-core tells the page of the refetched result on its next
            // tick. The refreshed figures are then on screen, so the view
            // effect of the render that showed them has run.
            await screen.findByText(
                formatCurrency(refreshedInsights.totalValue)
            )

            expect({
                figures: {
                    totalValue:
                        document.getElementById("insights-total-value")
                            ?.textContent ?? null,
                    unrealizedPnl:
                        document.getElementById("insights-unrealized-pnl")
                            ?.textContent ?? null,
                    unrealizedPnlPercent:
                        document.getElementById(
                            "insights-unrealized-pnl-percent"
                        )?.textContent ?? null,
                },
                allocationRows: Array.from(
                    document.querySelectorAll("#insights-allocations tbody tr"),
                    (row) =>
                        Array.from(
                            row.querySelectorAll("td"),
                            (cell) => cell.textContent
                        )
                ),
                viewEvents: viewSpy.mock.calls,
            }).toEqual({
                figures: {
                    totalValue: formatCurrency(refreshedInsights.totalValue),
                    // A gain shows unsigned, in the currency format.
                    unrealizedPnl: formatCurrency(
                        refreshedInsights.unrealizedPnl
                    ),
                    unrealizedPnlPercent: formatPercent(
                        refreshedInsights.unrealizedPnlPercent / 100
                    ),
                },
                allocationRows: refreshedInsights.allocations.map(
                    (allocation) => [
                        allocation.name,
                        String(allocation.quantity),
                        formatCurrency(allocation.value),
                        formatPercent(allocation.percent / 100),
                    ]
                ),
                viewEvents: [
                    [
                        {
                            accountId: ACCOUNT_ID,
                            holdingCount: 2,
                            riskLevel: "HIGH",
                        },
                    ],
                ],
            })
        }
    )

    // A trade or a balance change while the page is not mounted invalidates
    // the cached figures without refetching them, so a return to the page
    // finds the pre-trade figures cached and refetches them, as the entry
    // loader's prefetch also does. Until that refetch settles the page shows
    // its loading state in place of the outdated figures, with the rows it
    // last showed reserved, and the return's view event reports the
    // refetched result, here with a third holding.
    it.each<{
        name: string
        invalidate: (queryClient: QueryClient) => Promise<void>
    }>([
        // QuickBuyForm and QuickSellForm.
        {
            name: "invalidateQuickTransaction",
            invalidate: invalidateQuickTransaction,
        },
        // DepositForm and WithdrawForm.
        { name: "invalidateBalance", invalidate: invalidateBalance },
    ])(
        "portfolioInsightsPage_returnAfterInvalidation_sendsViewEventForRefetchedResult (invalidated by $name)",
        async ({ invalidate }) => {
            const { formatCurrency, formatPercent } = pageFormatter()
            const viewSpy = vi
                .spyOn(BizEvents, "portfolioInsightsView")
                .mockImplementation(() => undefined)
            const refetch = releasableHandler({
                status: 200,
                body: threeHoldingInsights,
            })
            const fetchStub = stubFetch({
                [INSIGHTS_KEY]: handlerSequence(
                    [() => ({ status: 200, body: insights })],
                    refetch.handler
                ),
            })
            stub = fetchStub
            renderPage(client)
            await screen.findByText(formatCurrency(insights.totalValue))
            await waitFor(() => expect(viewSpy).toHaveBeenCalledTimes(1))
            cleanup()

            await act(async () => {
                await invalidate(client)
            })
            const requestsWhileAway = insightsRequestCount(fetchStub)
            renderPage(client)
            // The message enters the status region one commit after the page
            // mounts, so the view effect of its first render has run.
            await screen.findByText("Loading portfolio insights\u2026")
            await waitFor(() => expect(insightsRequestCount(fetchStub)).toBe(2))
            const whileRefetching = {
                ...summaryAndPanel(),
                loadingShown:
                    document.getElementById("insights-loading") !== null,
                summaryIdsShown: SUMMARY_IDS.filter(
                    (id) => document.getElementById(id) !== null
                ),
                viewEvents: [...viewSpy.mock.calls],
            }

            refetch.release()
            // The refetched figures are on screen, so the view effect of the
            // render that showed them has run.
            await screen.findByText(
                formatCurrency(threeHoldingInsights.totalValue)
            )

            const twoHoldingsView = {
                accountId: ACCOUNT_ID,
                holdingCount: 2,
                riskLevel: "HIGH",
            }
            expect({
                requestsWhileAway,
                whileRefetching,
                allocationRows: allocationRowTexts(),
                viewEvents: viewSpy.mock.calls,
            }).toEqual({
                requestsWhileAway: 1,
                whileRefetching: {
                    // The two rows the page showed before the invalidation.
                    ...reservingState({ allocationRows: 2, emptyStates: 0 }),
                    loadingShown: true,
                    summaryIdsShown: [],
                    viewEvents: [[twoHoldingsView]],
                },
                allocationRows: threeHoldingInsights.allocations.map(
                    (allocation) => [
                        allocation.name,
                        String(allocation.quantity),
                        formatCurrency(allocation.value),
                        formatPercent(allocation.percent / 100),
                    ]
                ),
                viewEvents: [
                    [twoHoldingsView],
                    [
                        {
                            accountId: ACCOUNT_ID,
                            holdingCount: 3,
                            riskLevel: "MEDIUM",
                        },
                    ],
                ],
            })
        }
    )

    // A refetch of outdated figures that fails shows the error state, never
    // the outdated figures, and sends no view event; the next refetch that
    // succeeds sends it for its own result.
    it("portfolioInsightsPage_invalidatedRefetchFails_sendsViewEventOnlyForLaterSuccess", async () => {
        // The page logs the failure; the log itself is not under test.
        vi.spyOn(console, "error").mockImplementation(() => undefined)
        vi.useFakeTimers({ shouldAdvanceTime: true })
        const viewSpy = vi
            .spyOn(BizEvents, "portfolioInsightsView")
            .mockImplementation(() => undefined)
        stub = stubFetch({
            [INSIGHTS_KEY]: handlerSequence(
                [
                    () => ({ status: 200, body: insights }),
                    // The page's refetch and its three retries.
                    ...Array.from({ length: 4 }, (): Handler => () => ({
                        status: 503,
                    })),
                ],
                () => ({ status: 200, body: threeHoldingInsights })
            ),
        })
        // Loaded by a current request of this session, as the entry loader's
        // prefetch loads it, then outdated by a trade while no page observes
        // the entry.
        await client.query(portfolioInsightsQuery(ACCOUNT_ID))
        await invalidateQuickTransaction(client)

        renderPage(client)
        // The message enters the status region one commit after the page
        // mounts, so the view effect of its first render has run.
        await screen.findByText("Loading portfolio insights\u2026")
        const whileRefetching = {
            figuresShown:
                document.getElementById("insights-total-value") !== null,
            viewEvents: [...viewSpy.mock.calls],
        }
        for (
            let elapsed = 0;
            elapsed <= DEFAULT_RETRY_BACKOFF_MS;
            elapsed += 1_000
        ) {
            await advance(1_000)
        }
        await screen.findByText(
            "Could not load portfolio insights. Please try again later."
        )
        const failed = {
            figuresShown:
                document.getElementById("insights-total-value") !== null,
            viewEvents: [...viewSpy.mock.calls],
        }

        await act(async () => {
            await client.refetchQueries({
                queryKey: portfolioKeys.insights(ACCOUNT_ID),
            })
        })
        // The refetched figures are on screen, so the view effect of the
        // render that showed them has run.
        await screen.findByText("$600.00")

        expect({
            whileRefetching,
            failed,
            viewEvents: viewSpy.mock.calls,
        }).toEqual({
            whileRefetching: { figuresShown: false, viewEvents: [] },
            failed: { figuresShown: false, viewEvents: [] },
            viewEvents: [
                [
                    {
                        accountId: ACCOUNT_ID,
                        holdingCount: 3,
                        riskLevel: "MEDIUM",
                    },
                ],
            ],
        })
    })

    // Figures still fresh on a return, as within the app client's 60 s
    // `staleTime` of a visit with no trade since, are not refetched, and the
    // return's view event reports them as the page mounts.
    it("portfolioInsightsPage_returnWithFreshCachedResult_sendsViewEventOnMount", async () => {
        client.setQueryDefaults(portfolioKeys.insightsAll, {
            staleTime: 60_000,
        })
        const viewSpy = vi
            .spyOn(BizEvents, "portfolioInsightsView")
            .mockImplementation(() => undefined)
        const fetchStub = stubFetch({})
        stub = fetchStub
        renderPage(client)
        await screen.findByText("$400.00")
        await waitFor(() => expect(viewSpy).toHaveBeenCalledTimes(1))
        cleanup()
        const alertsRequestCount = () =>
            fetchStub.requests.filter((key) => key === ALERTS_KEY).length
        const alertsRequestsBefore = alertsRequestCount()

        renderPage(client)
        // `render` runs the effects of the first commit before it returns.
        const sentOnMount = [...viewSpy.mock.calls]
        // The alerts list, which is not fresh, is refetched by the same
        // mount that would have refetched the figures.
        await waitFor(() =>
            expect(alertsRequestCount()).toBeGreaterThan(alertsRequestsBefore)
        )

        const view = {
            accountId: ACCOUNT_ID,
            holdingCount: 2,
            riskLevel: "HIGH",
        }
        expect({
            sentOnMount,
            insightsRequests: insightsRequestCount(fetchStub),
        }).toEqual({ sentOnMount: [[view], [view]], insightsRequests: 1 })
    })

    // Figures that have only aged by a return, as past the suite client's
    // default `staleTime` of 0 with no trade or balance change since, show as
    // loaded while the mount refreshes them in the background, and the
    // return's view event reports them as the page mounts. Leaving before
    // that refresh settles sends nothing more, nor does its late response.
    it("portfolioInsightsPage_returnWithAgedCachedResultLeftDuringRefresh_sendsViewEventOnMount", async () => {
        const viewSpy = vi
            .spyOn(BizEvents, "portfolioInsightsView")
            .mockImplementation(() => undefined)
        // The same holdings at a later price, as a refresh with no trade
        // since answers.
        const refresh = releasableHandler({
            status: 200,
            body: refreshedInsights,
        })
        let refreshAnswer: ReturnType<Handler> | undefined
        const fetchStub = stubFetch({
            [INSIGHTS_KEY]: handlerSequence(
                [() => ({ status: 200, body: insights })],
                () => {
                    refreshAnswer = refresh.handler()
                    return refreshAnswer
                }
            ),
        })
        stub = fetchStub
        renderPage(client)
        await screen.findByText("$400.00")
        await waitFor(() => expect(viewSpy).toHaveBeenCalledTimes(1))
        cleanup()

        renderPage(client)
        // `render` runs the effects of the first commit before it returns.
        const sentOnMount = [...viewSpy.mock.calls]
        await waitFor(() => expect(insightsRequestCount(fetchStub)).toBe(2))
        const whileRefreshing = {
            totalValue:
                document.getElementById("insights-total-value")?.textContent ??
                null,
            allocationRows: allocationRowTexts().length,
            loadingShown: document.getElementById("insights-loading") !== null,
        }

        cleanup()
        await act(async () => {
            refresh.release()
            await refreshAnswer
        })

        const view = {
            accountId: ACCOUNT_ID,
            holdingCount: 2,
            riskLevel: "HIGH",
        }
        expect({
            sentOnMount,
            whileRefreshing,
            viewEvents: viewSpy.mock.calls,
        }).toEqual({
            sentOnMount: [[view], [view]],
            whileRefreshing: {
                totalValue: "$400.00",
                allocationRows: 2,
                loadingShown: false,
            },
            viewEvents: [[view], [view]],
        })
    })

    // The OneAgent call and its `reportError` fallback both throw, so the
    // event call itself throws: the loaded page must stay and log that throw.
    it("portfolioInsightsPage_viewEventReportingFails_keepsPageRendered", async () => {
        const reportingError = new Error("reportError failed")
        const sendBizEvent = vi.fn((): void => {
            throw new Error("sendBizEvent failed")
        })
        window.dynatrace = { sendBizEvent }
        window.dtrum = {
            reportError: () => {
                throw reportingError
            },
        }
        const consoleError = vi
            .spyOn(console, "error")
            .mockImplementation(() => undefined)
        try {
            stub = stubFetch({})
            renderPage(client)
            await waitFor(() => expect(sendBizEvent).toHaveBeenCalled())

            expect({
                totalValue:
                    document.getElementById("insights-total-value")
                        ?.textContent ?? null,
                sends: sendBizEvent.mock.calls,
                loggedFailure: consoleError.mock.calls.some(
                    ([message, error]) =>
                        message ===
                            "[PortfolioInsights] portfolioInsightsView event failed" &&
                        error === reportingError
                ),
            }).toEqual({
                totalValue: "$400.00",
                sends: [
                    [
                        "com.easytrade.portfolio-insights.view",
                        {
                            accountId: ACCOUNT_ID,
                            holdingCount: 2,
                            riskLevel: "HIGH",
                        },
                    ],
                ],
                loggedFailure: true,
            })
        } finally {
            // jsdom defines neither global; no other case expects them.
            delete window.dynatrace
            delete window.dtrum
        }
    })

    it("portfolioInsightsPage_windowRefocus_doesNotRefetchInsights", async () => {
        const fetchStub = stubFetch({})
        stub = fetchStub
        renderPage(client)
        await screen.findByText("$400.00")
        const fetchedBefore = insightsRequestCount(fetchStub)
        // Query-core starts its focus refetches from this call, a few
        // microtasks after the event; it runs them synchronously.
        const queryCoreFocus = vi.spyOn(client.getQueryCache(), "onFocus")

        act(() => {
            focusManager.setFocused(false)
            focusManager.setFocused(true)
        })
        await waitFor(() => expect(queryCoreFocus).toHaveBeenCalled())

        expect(insightsRequestCount(fetchStub)).toBe(fetchedBefore)
    })

    it("portfolioInsightsPage_accountChangedInPlace_sendsViewEventForNewAccountOnly", async () => {
        const viewSpy = vi
            .spyOn(BizEvents, "portfolioInsightsView")
            .mockImplementation(() => undefined)
        const firstAccount = releasableHandler({ status: 200, body: insights })
        const otherAccount = releasableHandler({
            status: 200,
            body: otherAccountInsights,
        })
        const fetchStub = stubFetch({
            [INSIGHTS_KEY]: firstAccount.handler,
            [OTHER_INSIGHTS_KEY]: otherAccount.handler,
            [OTHER_INSTRUMENTS_KEY]: () => ({
                status: 200,
                body: { results: instruments },
            }),
            [OTHER_ALERTS_KEY]: () => ({
                status: 200,
                body: { results: noAlerts },
            }),
            [OTHER_NOTIFICATIONS_KEY]: () => ({
                status: 200,
                body: { results: noAlerts },
            }),
        })
        stub = fetchStub
        const { switchAccount } = renderPage(client)
        await waitFor(() => expect(fetchStub.requests).toContain(INSIGHTS_KEY))

        // The account changes before the page's first result. The first
        // account's response then arrives late and settles before the new
        // account's response is released.
        switchAccount(OTHER_ACCOUNT_ID)
        await waitFor(() =>
            expect(fetchStub.requests).toContain(OTHER_INSIGHTS_KEY)
        )
        const lateFetch = client
            .getQueryCache()
            .find({ queryKey: portfolioKeys.insights(ACCOUNT_ID) })?.promise
        await act(async () => {
            firstAccount.release()
            await Promise.allSettled([lateFetch])
        })
        otherAccount.release()
        // The new account's figures are on screen, so the view effect of the
        // render that showed them has run.
        await screen.findByText("$200.00")

        expect(viewSpy.mock.calls).toEqual([
            [
                {
                    accountId: OTHER_ACCOUNT_ID,
                    holdingCount: 2,
                    riskLevel: "MEDIUM",
                },
            ],
        ])
    })

    it("portfolioInsightsPage_shutdownAndResumeWhileMounted_sendsViewEventForCurrentResult", async () => {
        const viewSpy = vi
            .spyOn(BizEvents, "portfolioInsightsView")
            .mockImplementation(() => undefined)
        const firstRequest = releasableHandler({ status: 200, body: insights })
        let served = 0
        const fetchStub = stubFetch({
            [INSIGHTS_KEY]: () => {
                served += 1
                return served === 1
                    ? firstRequest.handler()
                    : { status: 200, body: refreshedInsights }
            },
        })
        stub = fetchStub
        // The navigation to /home stays pending until `afterEach`, so the page
        // stays mounted after the shutdown.
        const homeHeld = new Promise<void>((resolve) => {
            releaseHeld.push(resolve)
        })
        const { router } = renderPage(client, async () => {
            await homeHeld
            return null
        })
        await waitFor(() => expect(fetchStub.requests).toContain(INSIGHTS_KEY))

        // The shutdown lands before the page's first result. A flag read that
        // starts after it answers `true` before the page has left, and the
        // page loads its figures afresh under the new activation.
        act(() => {
            onPortfolioInsightsDisabled(client)
        })
        await waitFor(() =>
            expect(router.state.navigation.location?.pathname).toBe("/home")
        )
        await act(async () => {
            await client.query(portfolioInsightsFlagQuery(client))
        })
        await screen.findByText("$430.00")

        expect(viewSpy.mock.calls).toEqual([
            [{ accountId: ACCOUNT_ID, holdingCount: 2, riskLevel: "HIGH" }],
        ])
    })

    it.each<{
        cache: string
        seed: (cached: InsightsResponse) => Record<string, Handler>
    }>([
        {
            // The session has moved to another account before the page
            // re-renders, so its own insights request is never sent, and the
            // entry of the account it still shows holds a result that a
            // current request for the other account produced.
            cache: "produced for another account",
            seed: (cached) => {
                sessionStorage.setItem(SESSION_KEY, OTHER_ACCOUNT_ID)
                recordFeatureResultContext(cached, captureFeatureContext())
                return {}
            },
        },
        {
            // Written into the cache by no request at all; the page's own
            // request is held, so the written entry stays.
            cache: "written without a request",
            seed: () => ({
                [INSIGHTS_KEY]: heldHandler({
                    status: 200,
                    body: refreshedInsights,
                }),
            }),
        },
    ])(
        "portfolioInsightsPage_cachedResultNotProducedForAccountShown_sendsNoViewEvent ($cache)",
        async ({ seed }) => {
            const viewSpy = vi
                .spyOn(BizEvents, "portfolioInsightsView")
                .mockImplementation(() => undefined)
            const cached: InsightsResponse = { ...insights }
            stub = stubFetch(seed(cached))
            client.setQueryData(portfolioKeys.insights(ACCOUNT_ID), cached)

            renderPage(client)
            // The figures are on screen, so the view effect of the render
            // that showed them has run.
            await screen.findByText("$400.00")

            expect(viewSpy.mock.calls).toEqual([])
        }
    )

    it("portfolioInsightsPage_cachedResultFromEarlierSession_sendsViewEventOnCurrentEqualRefetch", async () => {
        const viewSpy = vi
            .spyOn(BizEvents, "portfolioInsightsView")
            .mockImplementation(() => undefined)
        const mountRefetch = releasableHandler({ status: 200, body: insights })
        let served = 0
        const fetchStub = stubFetch({
            [INSIGHTS_KEY]: () => {
                served += 1
                return served === 1
                    ? { status: 200, body: insights }
                    : mountRefetch.handler()
            },
        })
        stub = fetchStub
        // A preload in an earlier session of the same account, as the entry
        // loader makes before a switch away and back, leaves its result
        // cached; the page's refetch then answers the same figures.
        await client.query(portfolioInsightsQuery(ACCOUNT_ID))
        sessionStorage.setItem(SESSION_KEY, OTHER_ACCOUNT_ID)
        captureFeatureContext()
        sessionStorage.setItem(SESSION_KEY, ACCOUNT_ID)

        renderPage(client)
        await waitFor(() => expect(insightsRequestCount(fetchStub)).toBe(2))
        const beforeRefetch = [...viewSpy.mock.calls]
        mountRefetch.release()

        await waitFor(() =>
            expect({ beforeRefetch, afterRefetch: viewSpy.mock.calls }).toEqual(
                {
                    beforeRefetch: [],
                    afterRefetch: [
                        [
                            {
                                accountId: ACCOUNT_ID,
                                holdingCount: 2,
                                riskLevel: "HIGH",
                            },
                        ],
                    ],
                }
            )
        )
    })
})
