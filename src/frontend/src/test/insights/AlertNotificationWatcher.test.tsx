import "@testing-library/jest-dom/vitest"
import {
    QueryClient,
    QueryClientProvider,
    defaultScheduler,
    notifyManager,
} from "@tanstack/react-query"
import {
    type RenderResult,
    act,
    cleanup,
    render,
    screen,
    waitFor,
} from "@testing-library/react"
import userEvent from "@testing-library/user-event"
import {
    type ReactElement,
    type ReactNode,
    StrictMode,
    useEffect,
    useLayoutEffect,
    useRef,
} from "react"
import { flushSync } from "react-dom"
import { createRoot } from "react-dom/client"
import type { Alert, AlertDirection, AlertType } from "../../api/alerts/types"
import { ApiError } from "../../api/http"
import type { Instrument } from "../../api/instrument/types"
import { AlertNotificationWatcher } from "../../components/insights/AlertNotificationWatcher"
import { SESSION_KEY } from "../../contexts/AuthContext/storage"
import { useToast } from "../../contexts/ToastContext/context"
import { UserContextProvider } from "../../contexts/UserContext/context"
import {
    alertNotificationsQuery,
    useAlertNotificationsQuery,
} from "../../hooks/useAlerts"
import { portfolioInsightsFlagQuery } from "../../hooks/useFeatureFlags"
import {
    NOTIFIED_STORAGE_KEY,
    hasBeenShown,
    notificationKey,
} from "../../utils/alertNotificationTracker"
import {
    captureFeatureContext,
    onPortfolioInsightsDisabled,
    recordFeatureResultContext,
} from "../../utils/portfolioInsightsFeature"
import {
    alertKeys,
    featureFlagKeys,
    instrumentKeys,
    invalidateOnLogout,
} from "../../utils/queryKeys"
import { ToastWrapper } from "../providers"

/** The account the watcher is rendered for unless a case names another. */
const ACCOUNT_ID = "ac000000-0000-4000-8000-000000000001"

/** The account an in-place switch moves the tab to, and back from. */
const OTHER_ACCOUNT_ID = "ac000000-0000-4000-8000-000000000002"

const INSTRUMENT_ID = "c0000000-0000-4000-8000-000000000001"

/** The notification and flag poll interval on a visible tab. */
const POLL_INTERVAL_MS = 15_000

/** Query-core's default delays before its three retries: 1 s, 2 s, 4 s. */
const DEFAULT_RETRY_BACKOFF_MS = 1_000 + 2_000 + 4_000

const FLAG_ID = "portfolio-insights-enabled"

const FLAG_URL = `${window.location.origin}/feature-flag-service/v1/flags/${FLAG_ID}`

const NOTIFICATIONS_ENDPOINT = `${window.location.origin}/broker-service/v1/alerts/notifications`

const NOTIFICATIONS_URL = `${NOTIFICATIONS_ENDPOINT}?accountId=${ACCOUNT_ID}&unacknowledged=true`

const triggeredAlert: Alert = {
    id: "a0000000-0000-4000-8000-000000000001",
    accountId: ACCOUNT_ID,
    instrumentId: INSTRUMENT_ID,
    type: "TARGET_PRICE",
    direction: "ABOVE",
    threshold: 10,
    enabled: true,
    armingRevision: 1,
    triggeredAt: "2026-01-01T10:00:00Z",
    triggerValue: 10.5,
    acknowledged: false,
    createdAt: "2026-01-01T09:00:00Z",
}

const instruments: Instrument[] = [
    {
        id: INSTRUMENT_ID,
        code: "ETRAVE",
        name: "EasyTravel",
        description: "EasyTravel Incorporated",
        productId: 1,
        productName: "Share",
        price: {
            timestamp: "2026-01-01T09:00:00Z",
            open: 9.5,
            close: 10.5,
            low: 9.25,
            high: 10.75,
        },
        amount: 10,
    },
]

/**
 * One notification poll's answer: a 200 with these notifications, a 200 with
 * exactly this JSON body, an error status, or `"hold"` to keep it pending
 * until released.
 */
type NotificationReply =
    Alert[] | { body: unknown } | { status: number } | "hold"

/** A held notification poll; `release` answers it. */
type HeldPoll = { release: (notifications: Alert[]) => void }

type FetchStub = {
    /** The state the feature-flag-service stub reports for the flag. */
    flagEnabled: boolean
    /** Replies to successive notification polls, used up in order. */
    replies: NotificationReply[]
    /** The reply once `replies` is used up. */
    fallback: NotificationReply
    flagRequests: number
    notificationRequests: number
    /**
     * The `accountId` of every notification poll for an account other than
     * `ACCOUNT_ID`, an empty one included, in order. Each is answered with no
     * notifications.
     */
    otherAccountPolls: string[]
    /** Notification polls still waiting for their response, oldest first. */
    held: HeldPoll[]
    /** Every notification response handed to the app, held ones on release. */
    served: Response[]
}

function jsonResponse(body: unknown): Response {
    return new Response(JSON.stringify(body), {
        status: 200,
        headers: { "Content-Type": "application/json" },
    })
}

function requestUrl(input: RequestInfo | URL): string {
    if (typeof input === "string") return input
    if (input instanceof URL) return input.href
    return input.url
}

/**
 * The account of an unacknowledged-notifications poll for any account but
 * `ACCOUNT_ID`, or `null` for every other request.
 */
function otherAccountPoll(url: string): string | null {
    const parsed = new URL(url, window.location.origin)
    if (
        `${parsed.origin}${parsed.pathname}` !== NOTIFICATIONS_ENDPOINT ||
        parsed.searchParams.get("unacknowledged") !== "true"
    ) {
        return null
    }
    const accountId = parsed.searchParams.get("accountId") ?? ""
    return accountId === ACCOUNT_ID ? null : accountId
}

/**
 * Answers the two requests the watcher makes, the flag read and the
 * notification poll, through `window.fetch`, which `api/http.ts` calls. A
 * poll for any account other than `ACCOUNT_ID` answers no notifications and
 * is recorded in `otherAccountPolls`. Anything else is rejected, so an
 * unexpected request fails loudly.
 */
function stubFetch(): FetchStub {
    const stub: FetchStub = {
        flagEnabled: true,
        replies: [],
        fallback: [],
        flagRequests: 0,
        notificationRequests: 0,
        otherAccountPolls: [],
        held: [],
        served: [],
    }
    const serve = (notifications: Alert[]): Response => {
        const response = jsonResponse({ results: notifications })
        stub.served.push(response)
        return response
    }
    vi.spyOn(window, "fetch").mockImplementation(
        (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
            const url = requestUrl(input)
            const method = init?.method ?? "GET"
            if (method === "GET" && url === FLAG_URL) {
                stub.flagRequests += 1
                return Promise.resolve(
                    jsonResponse({
                        id: FLAG_ID,
                        enabled: stub.flagEnabled,
                        name: "Portfolio insights",
                        description: "Portfolio Insights demo feature",
                        isModifiable: true,
                        tag: "feature",
                    })
                )
            }
            if (method === "GET" && url === NOTIFICATIONS_URL) {
                stub.notificationRequests += 1
                const reply = stub.replies.shift() ?? stub.fallback
                if (Array.isArray(reply)) {
                    return Promise.resolve(serve(reply))
                }
                if (reply !== "hold" && "body" in reply) {
                    const response = jsonResponse(reply.body)
                    stub.served.push(response)
                    return Promise.resolve(response)
                }
                if (reply !== "hold") {
                    return Promise.resolve(
                        new Response(null, { status: reply.status })
                    )
                }
                return new Promise<Response>((resolve) => {
                    stub.held.push({
                        release: (notifications) =>
                            resolve(serve(notifications)),
                    })
                })
            }
            const otherAccount = otherAccountPoll(url)
            if (method === "GET" && otherAccount !== null) {
                stub.otherAccountPolls.push(otherAccount)
                return Promise.resolve(serve([]))
            }
            return Promise.reject(
                new Error(`Unexpected request ${method} ${url}`)
            )
        }
    )
    return stub
}

/** Answers the oldest held notification poll with `notifications`. */
function releaseHeldPoll(stub: FetchStub, notifications: Alert[]): void {
    const poll = stub.held.shift()
    if (poll === undefined) throw new Error("No notification poll is held")
    poll.release(notifications)
}

/**
 * One Toast as it was added: its message and its variant, which its
 * `toast-*` class names (`toast toast-info` is an info Toast).
 */
type ShownToast = { message: string; variant: string }

// Toasts dismiss themselves after 4 s, and a 15 s poll outlives that, so the
// recorder keeps every Toast ever added instead of counting visible nodes.
let toasts: ShownToast[] = []
let toastObserver: MutationObserver | null = null

/** The variants the Toast's `toast-*` classes name, "" when none does. */
function toastVariant(toast: Element): string {
    return Array.from(toast.classList)
        .filter((name) => name.startsWith("toast-"))
        .map((name) => name.slice("toast-".length))
        .join(" ")
}

function collectToasts(records: MutationRecord[]): void {
    for (const record of records) {
        record.addedNodes.forEach((node) => {
            if (!(node instanceof Element)) return
            const added = node.matches(".toast")
                ? [node]
                : Array.from(node.querySelectorAll(".toast"))
            for (const toast of added) {
                toasts.push({
                    message:
                        toast.querySelector(".toast-message")?.textContent ??
                        "",
                    variant: toastVariant(toast),
                })
            }
        })
    }
}

function startToastRecorder(): void {
    toasts = []
    toastObserver = new MutationObserver(collectToasts)
    toastObserver.observe(document.body, { childList: true, subtree: true })
}

/** Every Toast shown so far, dismissed ones included, with its variant. */
function shownToastEntries(): ShownToast[] {
    // Records not yet delivered to the callback are drained here, so an
    // assertion never depends on when the observer callback runs.
    if (toastObserver !== null) collectToasts(toastObserver.takeRecords())
    return toasts
}

/** Every Toast message shown so far, dismissed ones included. */
function shownToasts(): string[] {
    return shownToastEntries().map((toast) => toast.message)
}

let clients: QueryClient[] = []

/** A client as the app holds it while the flag is on. */
function newClient(): QueryClient {
    const client = new QueryClient({
        defaultOptions: { queries: { retry: false } },
    })
    client.setQueryData<boolean>(featureFlagKeys.portfolioInsights, true)
    clients.push(client)
    return client
}

function seedInstruments(client: QueryClient): void {
    client.setQueryData<Instrument[]>(
        instrumentKeys.byUser(ACCOUNT_ID),
        instruments
    )
}

/**
 * The watcher under the providers `ProtectedLayout` gives it, signed in as
 * `userId`, with `probe`, when given, just before it. Passing the tree with
 * another `userId` to `rerender` switches the account the way the auth
 * provider does, without remounting anything.
 */
function watcherTree(
    client: QueryClient,
    userId: string,
    probe?: ReactNode
): ReactElement {
    return (
        <QueryClientProvider client={client}>
            <UserContextProvider userId={userId} logoutHandler={vi.fn()}>
                <ToastWrapper>
                    {probe}
                    <AlertNotificationWatcher />
                </ToastWrapper>
            </UserContextProvider>
        </QueryClientProvider>
    )
}

/** Renders the watcher for `ACCOUNT_ID`, with `probe`, when given, just before it. */
function renderWatcher(client: QueryClient, probe?: ReactNode): RenderResult {
    return render(watcherTree(client, ACCOUNT_ID, probe))
}

/**
 * Renders the watcher for `ACCOUNT_ID`, with `probe` just before it.
 * `switchAccount` moves the tab to another account in place, as
 * `AuthProvider` does: it stores the id as the session user, then re-renders
 * the user provider with it.
 */
function renderSwitchableWatcher(
    client: QueryClient,
    probe: ReactNode
): { switchAccount: (userId: string) => void } {
    const { rerender } = render(watcherTree(client, ACCOUNT_ID, probe))
    return {
        switchAccount: (userId) => {
            sessionStorage.setItem(SESSION_KEY, userId)
            rerender(watcherTree(client, userId, probe))
        },
    }
}

/**
 * Loads the app's modules afresh, as a tab reload does, and returns the
 * watcher tree of that new page for `ACCOUNT_ID`: its own watcher, tracker,
 * feature and query modules under its own user and Toast providers, so
 * nothing the earlier page held in memory carries over. The tab's
 * `sessionStorage` stays, and so do the installed packages, React and the
 * query library among them, which both pages share.
 */
async function loadReloadedWatcherTree(): Promise<
    (client: QueryClient) => ReactElement
> {
    vi.resetModules()
    const { AlertNotificationWatcher: ReloadedWatcher } =
        await import("../../components/insights/AlertNotificationWatcher")
    // The modules the reloaded watcher reads its user and Toast contexts from.
    const { UserContextProvider: ReloadedUserProvider } =
        await import("../../contexts/UserContext/context")
    const { ToastProvider: ReloadedToastProvider } =
        await import("../../contexts/ToastContext/context")
    return function reloadedWatcherTree(client: QueryClient): ReactElement {
        return (
            <QueryClientProvider client={client}>
                <ReloadedUserProvider
                    userId={ACCOUNT_ID}
                    logoutHandler={vi.fn()}
                >
                    <ReloadedToastProvider>
                        <ReloadedWatcher />
                    </ReloadedToastProvider>
                </ReloadedUserProvider>
            </QueryClientProvider>
        )
    }
}

/** A change of the tab's account, session, activation or shared flag state. */
type Transition = (target: QueryClient) => void

/**
 * Runs `transition` once, from a layout effect of the commit that first
 * renders a triggered notification. React runs every layout effect of a
 * commit before any of its passive effects, so the transition lands after
 * the watcher rendered that poll and before its Toast effect runs.
 */
function TransitionBeforeToastEffect({
    client,
    transition,
}: {
    client: QueryClient
    transition: Transition
}): null {
    // Observes the watcher's cache entry without polling it.
    const { data } = useAlertNotificationsQuery(ACCOUNT_ID, false)
    const landed = useRef(false)
    useLayoutEffect(() => {
        if (landed.current) return
        if (data?.some((alert) => alert.triggeredAt !== null) !== true) return
        landed.current = true
        transition(client)
    }, [client, data, transition])
    return null
}

/** Advances the fake clock and lets the work it starts settle and render. */
async function advance(ms: number): Promise<void> {
    await act(async () => {
        await vi.advanceTimersByTimeAsync(ms)
    })
}

/**
 * Lets work already started settle without moving the clock to a poll: the
 * advance yields one real macrotask, which drains every pending response
 * chain, and `act` flushes the renders and effects it causes.
 */
async function settle(): Promise<void> {
    await advance(0)
}

/**
 * Waits until the app has read every notification response handed out so
 * far, then lets their outcome settle, so a Toast still absent afterwards was
 * never going to be shown.
 */
async function servedPollsSettled(stub: FetchStub): Promise<void> {
    await waitFor(() =>
        expect(stub.served.every((response) => response.bodyUsed)).toBe(true)
    )
    await settle()
}

/** How long the shared Toast provider keeps a Toast up on its own. */
const TOAST_LIFETIME_MS = 4_000

/** The Toast another component of the app shows through the same provider. */
const UNRELATED_TOAST = "Deposit successful"

/**
 * The Toast text of `triggeredAlert` and `twinAlert`, matched by condition
 * and values, whatever characters frame the instrument name.
 */
const ALERT_TOAST = expect.stringMatching(
    /^Alert triggered: .+ Price above 10 \(now 10\.5\)$/
)

/** Another alert of the account, whose Toast reads as `triggeredAlert`'s. */
const twinAlert: Alert = {
    ...triggeredAlert,
    id: "a0000000-0000-4000-8000-000000000004",
}

/** Another component of the app, which shows its own Toast on demand. */
function UnrelatedToastButton(): ReactElement {
    const { showToast } = useToast()
    return (
        <button
            type="button"
            onClick={() => showToast(UNRELATED_TOAST, "success")}
        >
            Show unrelated Toast
        </button>
    )
}

/**
 * The watcher nested as in the app: the Toast provider above the signed-in
 * part, as `ProviderLayout` places it, with another component of the app
 * beside that part. `userId: null` renders what `ProtectedLayout` shows after
 * a logout: the watcher unmounts and the provider, with its Toasts, stays.
 */
function appTree(client: QueryClient, userId: string | null): ReactElement {
    return (
        <ToastWrapper>
            <UnrelatedToastButton />
            <QueryClientProvider client={client}>
                {userId !== null && (
                    <UserContextProvider
                        userId={userId}
                        logoutHandler={vi.fn()}
                    >
                        <AlertNotificationWatcher />
                    </UserContextProvider>
                )}
            </QueryClientProvider>
        </ToastWrapper>
    )
}

/** Shows `UNRELATED_TOAST` through `UnrelatedToastButton`. */
function showUnrelatedToast(): void {
    act(() => {
        screen.getByRole("button", { name: "Show unrelated Toast" }).click()
    })
}

/** The text of every Toast on screen now, oldest first. */
function visibleToasts(): string[] {
    return Array.from(
        document.querySelectorAll(".toast-container .toast-message"),
        (message) => message.textContent ?? ""
    )
}

/**
 * Signs the tab out of `appTree` as the app does: `AuthProvider` drops the
 * stored account and renders signed out, then `UserPanel` runs
 * `invalidateOnLogout`.
 */
function logOut(view: RenderResult, target: QueryClient): void {
    sessionStorage.removeItem(SESSION_KEY)
    view.rerender(appTree(target, null))
    invalidateOnLogout(target)
}

/**
 * Runs `transition` in an asynchronous `act`, so the Toast dismissals the
 * watcher makes one microtask after its scope ends have landed and rendered
 * when it returns.
 */
async function inAct(transition: () => void): Promise<void> {
    await act(() => {
        transition()
        return Promise.resolve()
    })
}

/** The global React reads to tell whether an update outside `act` warns. */
const reactActEnvironment = globalThis as typeof globalThis & {
    IS_REACT_ACT_ENVIRONMENT?: boolean
}

/**
 * Node's `setImmediate`, through which React's scheduler queues its renders
 * in this test environment; the DOM typings the frontend compiles against
 * do not declare it.
 */
declare function setImmediate(callback: () => void): unknown

/**
 * Queues `end` as a microtask from its mount effect. Mounted before the
 * watcher, its effect runs first in their commit, so `end` runs once that
 * commit's effects are done and before every microtask the watcher's effects
 * queue; mounted after the watcher, `end` runs after those microtasks.
 */
function EndScopeOnMount({ end }: { end: () => void }): null {
    useEffect(() => {
        queueMicrotask(end)
    }, [end])
    return null
}

/**
 * Ends the Toast scope of the tab `deliverAsScopeEnds` mounts. `show` renders
 * that tab signed in as another account, or signed out for `null`, and
 * commits it at once, as the update of a click is committed.
 */
type ScopeEnd = (
    show: (userId: string | null) => void,
    target: QueryClient
) => void

/** Signs the tab out as `logOut` does, with the signed-out render at once. */
const logOutAtOnce: ScopeEnd = (show, target) => {
    sessionStorage.removeItem(SESSION_KEY)
    show(null)
    invalidateOnLogout(target)
}

/**
 * Continues on the tab `deliverAsScopeEnds` mounts, once the end of its scope
 * has rendered and before it unmounts; `show` is the one `ScopeEnd` gets.
 * Runs outside `act` too, so it waits with `waitFor` and `setImmediate`.
 */
type AfterScopeEnd = (
    show: (userId: string | null) => void,
    target: QueryClient
) => Promise<void>

/**
 * Mounts `appTree` for `ACCOUNT_ID` in a root of its own, outside `act`, so
 * React schedules the Toast provider's updates as it does in a browser. The
 * account's triggered arming is cached first, so the effects of the mount
 * commit deliver it, and `end` runs in a microtask of that commit, before or
 * after the microtasks the watcher's effects queue. Resolves with the Toasts
 * on screen as `end` starts, and once every update left pending has
 * rendered, then runs `afterEnd`, when given, and unmounts.
 */
async function deliverAsScopeEnds(
    target: QueryClient,
    stub: FetchStub,
    endAt: "beforeWatcherMicrotasks" | "afterWatcherMicrotasks",
    end: ScopeEnd,
    afterEnd?: AfterScopeEnd
): Promise<{ atEnd: string[]; visible: string[] }> {
    // React schedules its renders through the real `setImmediate` it captured
    // when it loaded; on real timers, the one awaited below runs after them.
    vi.useRealTimers()
    stub.fallback = [triggeredAlert]
    seedInstruments(target)
    await target.query(alertNotificationsQuery(ACCOUNT_ID))
    const actEnvironment = reactActEnvironment.IS_REACT_ACT_ENVIRONMENT
    // Every update below runs outside `act`, as in a browser.
    reactActEnvironment.IS_REACT_ACT_ENVIRONMENT = false
    const container = document.body.appendChild(document.createElement("div"))
    const root = createRoot(container)
    try {
        let atEnd: string[] = []
        const ended = vi.fn(() => {
            atEnd = visibleToasts()
            end(show, target)
        })
        const probe = <EndScopeOnMount end={ended} />
        // The probe keeps its place in every render, so it mounts once.
        const tab = (userId: string | null): ReactElement => (
            <>
                {endAt === "beforeWatcherMicrotasks" && probe}
                {appTree(target, userId)}
                {endAt === "afterWatcherMicrotasks" && probe}
            </>
        )
        const show = (userId: string | null): void => {
            flushSync(() => root.render(tab(userId)))
        }
        root.render(tab(ACCOUNT_ID))
        await waitFor(() => expect(ended).toHaveBeenCalledTimes(1))
        await new Promise<void>((resolve) => setImmediate(resolve))
        const visible = visibleToasts()
        if (afterEnd !== undefined) await afterEnd(show, target)
        return { atEnd, visible }
    } finally {
        root.unmount()
        container.remove()
        reactActEnvironment.IS_REACT_ACT_ENVIRONMENT = actEnvironment
    }
}

/** The button `appTree` renders outside the Toasts, focused before them. */
const ORIGIN_CONTROL = "Show unrelated Toast"

/** The Toast text of `triggeredAlert`, the first alert of the focus cases. */
const FIRST_TOAST =
    "Alert triggered: \u2068EasyTravel\u2069 Price above 10 (now 10.5)"

/** Another alert of the account, whose Toast reads as no other one does. */
const belowAlert: Alert = {
    ...triggeredAlert,
    id: "a0000000-0000-4000-8000-0000000000a2",
    direction: "BELOW",
    threshold: 11,
    triggerValue: 10.75,
}

const SECOND_TOAST =
    "Alert triggered: \u2068EasyTravel\u2069 Price below 11 (now 10.75)"

/** A third alert of the account, with a Toast text of its own too. */
const profitAlert: Alert = {
    ...triggeredAlert,
    id: "a0000000-0000-4000-8000-0000000000a3",
    type: "PROFIT_LOSS",
    threshold: 5,
    triggerValue: 5.25,
}

const THIRD_TOAST =
    "Alert triggered: \u2068EasyTravel\u2069 P/L above 5 (now 5.25)"

/** The Dismiss button of the Toast on screen that reads `message`. */
function dismissOf(message: string): HTMLElement {
    const toast = Array.from(
        document.querySelectorAll(".toast-container .toast")
    ).find(
        (candidate) =>
            candidate.querySelector(".toast-message")?.textContent === message
    )
    const close = toast?.querySelector(".toast-close")
    if (!(close instanceof HTMLElement)) {
        throw new Error(`No Toast on screen reads ${message}`)
    }
    return close
}

/** The control `appTree` renders outside the Toasts. */
function originControl(): HTMLElement {
    return screen.getByRole("button", { name: ORIGIN_CONTROL })
}

/** Moves keyboard focus to `element`, as Tab or a click on it does. */
function focusOn(element: HTMLElement): void {
    act(() => element.focus())
}

/** What `focusedControl` reads while the Dismiss of the Toast reading `message` holds focus. */
function dismissFocus(message: string): string {
    return `Dismiss of "${message}"`
}

/**
 * Where keyboard focus is now: "body" when nothing holds it, a Toast's
 * Dismiss by the text of its Toast, or any other control by its text.
 */
function focusedControl(): string {
    const active = document.activeElement
    if (active === null || active === document.body) return "body"
    if (active.matches(".toast-close")) {
        const toast = active.closest(".toast")
        return dismissFocus(
            toast?.querySelector(".toast-message")?.textContent ?? ""
        )
    }
    return active.textContent ?? ""
}

/** Runs the next notification poll `ms` after the first, which toasts its new alerts. */
async function toastLaterPoll(
    target: QueryClient,
    stub: FetchStub,
    ms: number
): Promise<void> {
    await advance(ms)
    await act(async () => {
        await target.refetchQueries({
            queryKey: alertKeys.notifications(ACCOUNT_ID),
        })
    })
    await servedPollsSettled(stub)
}

/** What a focus case does once the Toasts of its first poll are on screen. */
type FocusSteps = (tab: {
    view: RenderResult
    target: QueryClient
    stub: FetchStub
}) => Promise<void>

/**
 * One focus case: the alerts each notification poll answers, the steps
 * taken once the first poll's Toasts are up, and where focus ends.
 */
type FocusCase = {
    toast: string
    polls: Alert[][]
    steps: FocusSteps
    expected: string
}

describe("AlertNotificationWatcher", () => {
    let client: QueryClient
    let stub: FetchStub

    beforeEach(() => {
        // Query-core delivers notifications through a zero-delay timer, which
        // fake timers would defer; microtasks keep delivery on the same tick.
        notifyManager.setScheduler(queueMicrotask)
        vi.useFakeTimers({ shouldAdvanceTime: true })
        sessionStorage.setItem(SESSION_KEY, ACCOUNT_ID)
        stub = stubFetch()
        client = newClient()
        startToastRecorder()
    })

    afterEach(() => {
        // Unmount first, so nothing below starts a poll.
        cleanup()
        while (stub.held.length > 0) releaseHeldPoll(stub, [])
        toastObserver?.disconnect()
        toastObserver = null
        notifyManager.setScheduler(defaultScheduler)
        vi.useRealTimers()
        vi.restoreAllMocks()
        // Also drops the tracker's stored record of shown notifications. Keys
        // whose write failed stay in the page's memory, hence the unique ids
        // in the failed-write case.
        sessionStorage.clear()
        for (const used of clients) used.clear()
        clients = []
    })

    it.each<{
        repeat: string
        pollAgain: (first: RenderResult) => Promise<void>
    }>([
        {
            repeat: "on the next poll",
            pollAgain: () => advance(POLL_INTERVAL_MS),
        },
        {
            // An identical poll keeps the cached data reference, but its new
            // `dataUpdatedAt` runs delivery again, so the first row is held
            // back by the shown-notification record too. A remount with a new
            // client starts from an empty cache, so only that record keeps
            // the same notification from toasting again. The page's modules
            // stay loaded, so the record may come from the tracker's memory;
            // watcher_sameNotificationAfterTabReload_toastsOnce loads them
            // afresh, as a tab reload does.
            repeat: "after a remount with an empty cache",
            pollAgain: (first) => {
                first.unmount()
                const remounted = newClient()
                seedInstruments(remounted)
                renderWatcher(remounted)
                return settle()
            },
        },
    ])(
        "watcher_sameNotificationPolledTwice_toastsOnce ($repeat)",
        async ({ pollAgain }) => {
            stub.replies = [[triggeredAlert], [triggeredAlert]]
            seedInstruments(client)
            const first = renderWatcher(client)
            await waitFor(() => expect(shownToasts()).toHaveLength(1))

            await pollAgain(first)
            await waitFor(() => expect(stub.notificationRequests).toBe(2))
            await servedPollsSettled(stub)

            expect(shownToasts()).toHaveLength(1)
        }
    )

    // GUIDs compare case-insensitively and the alerts API accepts either case,
    // so a poll that spells the same arming's ids in other letters is the
    // notification already shown. The cached poll shows it was delivered.
    it("watcher_sameNotificationInOtherLetterCase_toastsOnce", async () => {
        const respelled: Alert = {
            ...triggeredAlert,
            id: triggeredAlert.id.toUpperCase(),
            accountId: ACCOUNT_ID.toUpperCase(),
        }
        stub.replies = [[triggeredAlert], [respelled]]
        seedInstruments(client)
        renderWatcher(client)
        await waitFor(() => expect(shownToasts()).toHaveLength(1))

        await advance(POLL_INTERVAL_MS)
        await waitFor(() => expect(stub.notificationRequests).toBe(2))
        await servedPollsSettled(stub)

        expect({
            toasts: shownToasts(),
            delivered: client
                .getQueryData<Alert[]>(alertKeys.notifications(ACCOUNT_ID))
                ?.map((notification) => notification.id),
        }).toEqual({
            toasts: [
                "Alert triggered: \u2068EasyTravel\u2069 Price above 10 (now 10.5)",
            ],
            delivered: [respelled.id],
        })
    })

    it("watcher_sameNotificationAfterTabReload_toastsOnce", async () => {
        // Another alert of the account, triggered while the tab reloads. The
        // reloaded page toasts it, so its watcher polled and delivered, and
        // only the tab's stored record holds the first arming back.
        const triggeredDuringReload: Alert = {
            ...triggeredAlert,
            id: "a0000000-0000-4000-8000-000000000003",
            direction: "BELOW",
            threshold: 11,
            triggerValue: 10.75,
        }
        stub.replies = [
            [triggeredAlert],
            [triggeredAlert, triggeredDuringReload],
        ]
        seedInstruments(client)
        const first = renderWatcher(client)
        await waitFor(() => expect(shownToasts()).toHaveLength(1))
        // The run that marked the arming ends before the page goes away, as
        // it does before a browser handles a reload, so its write lands.
        await settle()
        first.unmount()

        const reloadedTree = await loadReloadedWatcherTree()
        const reloaded = newClient()
        seedInstruments(reloaded)
        render(reloadedTree(reloaded))
        await waitFor(() => expect(stub.notificationRequests).toBe(2))
        await servedPollsSettled(stub)

        expect(shownToastEntries()).toEqual([
            {
                message:
                    "Alert triggered: \u2068EasyTravel\u2069 Price above 10 (now 10.5)",
                variant: "info",
            },
            {
                message:
                    "Alert triggered: \u2068EasyTravel\u2069 Price below 11 (now 10.75)",
                variant: "info",
            },
        ])
    })

    it("watcher_newArmingRevision_toastsAgain", async () => {
        stub.replies = [
            [triggeredAlert],
            [
                {
                    ...triggeredAlert,
                    armingRevision: 2,
                    triggeredAt: "2026-01-01T11:00:00Z",
                },
            ],
        ]
        renderWatcher(client)
        await waitFor(() => expect(shownToasts()).toHaveLength(1))

        await advance(POLL_INTERVAL_MS)

        await waitFor(() => expect(shownToasts()).toHaveLength(2))
    })

    // A notification without its trigger time and value breaks the read's
    // contract, so the whole poll fails: no row toasts, not even a triggered
    // one beside it, and nothing is recorded as shown, so a valid poll later
    // still toasts it.
    it.each<{ poll: string; beside: Alert[]; field: string }>([
        { poll: "alone", beside: [], field: "results[0].triggeredAt" },
        {
            poll: "after a triggered row",
            beside: [triggeredAlert],
            field: "results[1].triggeredAt",
        },
    ])(
        "watcher_untriggeredNotification_showsNoToast ($poll)",
        async ({ beside, field }) => {
            const consoleError = vi
                .spyOn(console, "error")
                .mockImplementation(() => undefined)
            const untriggered: Alert = {
                ...triggeredAlert,
                id: "a0000000-0000-4000-8000-000000000002",
                triggeredAt: null,
                triggerValue: null,
            }
            const polled = [...beside, untriggered]
            stub.fallback = polled
            seedInstruments(client)
            renderWatcher(client, <p>protected content</p>)

            // Ordinary failures keep query-core's default three retries.
            await advance(DEFAULT_RETRY_BACKOFF_MS)
            await waitFor(() =>
                expect(consoleError).toHaveBeenCalledWith(
                    "[AlertNotificationWatcher] notification poll failed",
                    expect.objectContaining({
                        name: "InvalidResponseError",
                        field,
                    })
                )
            )

            expect({
                content: screen.queryByText("protected content") !== null,
                toasts: shownToasts(),
                recorded: polled.filter((notification) =>
                    hasBeenShown(notificationKey(notification))
                ),
            }).toEqual({ content: true, toasts: [], recorded: [] })
        }
    )

    // A notification of another account breaks the read's contract too, so
    // the whole poll fails: it toasts nothing, not even the signed-in
    // account's row beside it, and records nothing as shown.
    it.each<{ poll: string; beside: Alert[]; field: string }>([
        { poll: "alone", beside: [], field: "results[0].accountId" },
        {
            poll: "after a row of the account",
            beside: [triggeredAlert],
            field: "results[1].accountId",
        },
    ])(
        "watcher_otherAccountNotification_showsNoToast ($poll)",
        async ({ beside, field }) => {
            const consoleError = vi
                .spyOn(console, "error")
                .mockImplementation(() => undefined)
            const otherAccountAlert: Alert = {
                ...triggeredAlert,
                id: "a0000000-0000-4000-8000-000000000004",
                accountId: OTHER_ACCOUNT_ID,
            }
            const polled = [...beside, otherAccountAlert]
            stub.fallback = polled
            seedInstruments(client)
            renderWatcher(client)

            // Ordinary failures keep query-core's default three retries.
            await advance(DEFAULT_RETRY_BACKOFF_MS)
            await waitFor(() =>
                expect(consoleError).toHaveBeenCalledWith(
                    "[AlertNotificationWatcher] notification poll failed",
                    expect.objectContaining({
                        name: "InvalidResponseError",
                        field,
                    })
                )
            )

            expect({
                toasts: shownToasts(),
                recorded: polled.filter((notification) =>
                    hasBeenShown(notificationKey(notification))
                ),
            }).toEqual({ toasts: [], recorded: [] })
        }
    )

    it("watcher_flagDisabled_doesNotFetch", async () => {
        vi.spyOn(console, "info").mockImplementation(() => undefined)
        stub.flagEnabled = false
        client.setQueryData<boolean>(featureFlagKeys.portfolioInsights, false)
        renderWatcher(client)

        await advance(POLL_INTERVAL_MS)
        await advance(POLL_INTERVAL_MS)
        // The mount read and both polls ran, so the watcher was observing.
        await waitFor(() => expect(stub.flagRequests).toBeGreaterThanOrEqual(3))

        expect(stub.notificationRequests).toBe(0)
    })

    it("watcher_noAccount_doesNotFetch", async () => {
        // An empty stored id still counts as logged in, so `ProtectedLayout`
        // mounts the watcher with it.
        sessionStorage.setItem(SESSION_KEY, "")
        render(watcherTree(client, ""))

        await advance(POLL_INTERVAL_MS)
        await advance(POLL_INTERVAL_MS)
        // The mount read and both polls ran and kept the flag on, so the
        // watcher was observing and only the missing account stopped polls.
        await waitFor(() => expect(stub.flagRequests).toBeGreaterThanOrEqual(3))
        expect(client.getQueryData(featureFlagKeys.portfolioInsights)).toBe(
            true
        )

        // No poll for any account, the empty one included.
        expect(stub.otherAccountPolls).toEqual([])
    })

    it("watcher_flagDisabledWithCachedNotifications_showsNoToast", async () => {
        vi.spyOn(console, "info").mockImplementation(() => undefined)
        stub.flagEnabled = false
        client.setQueryData<boolean>(featureFlagKeys.portfolioInsights, false)
        // A disabled query still hands its cached data to the watcher.
        client.setQueryData<Alert[]>(alertKeys.notifications(ACCOUNT_ID), [
            triggeredAlert,
        ])
        renderWatcher(client)
        await waitFor(() => expect(stub.flagRequests).toBe(1))
        await settle()

        expect(shownToasts()).toEqual([])
    })

    it("watcher_pollForbidden_shutsDownFeature", async () => {
        // The flag service still answers `true`, so only the 403 can turn the
        // shared flag state off.
        stub.fallback = { status: 403 }
        renderWatcher(client)

        await waitFor(() =>
            expect(client.getQueryData(featureFlagKeys.portfolioInsights)).toBe(
                false
            )
        )
    })

    // A malformed 200 must fail the poll, not the watcher's effect, which
    // would otherwise take the protected route down with it.
    it.each<{ variant: string; body: unknown; field: string }>([
        {
            variant: "results not an array",
            body: { results: {} },
            field: "results",
        },
        {
            variant: "null entry",
            body: { results: [triggeredAlert, null] },
            field: "results[1]",
        },
    ])(
        "watcher_malformedPoll_logsPollErrorKeepsContent ($variant)",
        async ({ body, field }) => {
            const consoleError = vi
                .spyOn(console, "error")
                .mockImplementation(() => undefined)
            stub.fallback = { body }
            seedInstruments(client)
            renderWatcher(client, <p>protected content</p>)

            // Ordinary failures keep query-core's default three retries.
            await advance(DEFAULT_RETRY_BACKOFF_MS)
            await waitFor(() =>
                expect(consoleError).toHaveBeenCalledWith(
                    "[AlertNotificationWatcher] notification poll failed",
                    expect.objectContaining({
                        name: "InvalidResponseError",
                        field,
                    })
                )
            )

            expect({
                content: screen.queryByText("protected content") !== null,
                toasts: shownToasts(),
            }).toEqual({ content: true, toasts: [] })
        }
    )

    // The parser's error for a body that is not JSON quotes the body; only the
    // content-safe error of the parse boundary may reach the console.
    it("watcher_malformedJsonPoll_logsNeitherBodyNorAccountId", async () => {
        const marker = "LEAK5c9e"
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
        const answer = vi.mocked(window).fetch.getMockImplementation()
        vi.mocked(window).fetch.mockImplementation((input, init) =>
            requestUrl(input) === NOTIFICATIONS_URL
                ? Promise.resolve(
                      new Response(`<${marker}>`, {
                          status: 200,
                          headers: { "Content-Type": "application/json" },
                      })
                  )
                : answer === undefined
                  ? Promise.reject(new Error("fetch is not stubbed"))
                  : answer(input, init)
        )
        renderWatcher(client)

        // Ordinary failures keep query-core's default three retries.
        await advance(DEFAULT_RETRY_BACKOFF_MS)
        await waitFor(() =>
            expect(spies.error).toHaveBeenCalledWith(
                "[AlertNotificationWatcher] notification poll failed",
                expect.anything()
            )
        )

        const logged = spies.error.mock.calls.find(
            ([message]) =>
                message ===
                "[AlertNotificationWatcher] notification poll failed"
        )?.[1] as Error
        const shown = Object.values(spies)
            .flatMap((spy): unknown[] => spy.mock.calls.flat())
            .map(consoleText)
            .join("\n")
        expect({
            loggedName: logged.name,
            leaked: [marker, `accountId=${ACCOUNT_ID}`].filter((part) =>
                shown.includes(part)
            ),
        }).toEqual({ loggedName: "MalformedJsonError", leaked: [] })
    })

    it("watcher_pollFailed_logsFullError", async () => {
        const consoleError = vi
            .spyOn(console, "error")
            .mockImplementation(() => undefined)
        stub.fallback = { status: 500 }
        renderWatcher(client)

        // Ordinary failures keep query-core's default three retries.
        await advance(DEFAULT_RETRY_BACKOFF_MS)

        await waitFor(() =>
            expect(consoleError).toHaveBeenCalledWith(
                "[AlertNotificationWatcher] notification poll failed",
                expect.objectContaining({ name: "ApiError", status: 500 })
            )
        )
    })

    it("watcher_pollFailed_logsEndpointTemplateWithoutAccountId", async () => {
        const consoleError = vi
            .spyOn(console, "error")
            .mockImplementation(() => undefined)
        stub.fallback = { status: 500 }
        renderWatcher(client)
        await advance(DEFAULT_RETRY_BACKOFF_MS)
        await waitFor(() =>
            expect(consoleError).toHaveBeenCalledWith(
                "[AlertNotificationWatcher] notification poll failed",
                expect.anything()
            )
        )

        const logged = consoleError.mock.calls.find(
            ([message]) =>
                message ===
                "[AlertNotificationWatcher] notification poll failed"
        )?.[1] as Error & { status?: number; endpoint?: string }
        const queryError = client.getQueryState(
            alertKeys.notifications(ACCOUNT_ID)
        )?.error

        expect({
            logged: {
                name: logged.name,
                status: logged.status,
                endpoint: logged.endpoint,
                message: logged.message,
                stackHasAccountId: (logged.stack ?? "").includes(
                    `accountId=${ACCOUNT_ID}`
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
                endpoint:
                    "/broker-service/v1/alerts/notifications?accountId={value}&unacknowledged={value}",
                message:
                    "HTTP 500 for /broker-service/v1/alerts/notifications?accountId={value}&unacknowledged={value}",
                stackHasAccountId: false,
            },
            queryError: { isApiError: true, url: NOTIFICATIONS_URL },
        })
    })

    it.each<{
        transition: string
        run: (target: QueryClient) => Promise<unknown>
    }>([
        {
            transition: "after flag off",
            run: (target) => {
                onPortfolioInsightsDisabled(target)
                return Promise.resolve()
            },
        },
        {
            transition: "after logout",
            run: (target) => {
                sessionStorage.removeItem(SESSION_KEY)
                invalidateOnLogout(target)
                return Promise.resolve()
            },
        },
        {
            // The fresh read starts after the shutdown, so it publishes
            // `true` and the watcher polls again; that poll answers `[]`.
            transition: "after a quick off and on",
            run: (target) => {
                onPortfolioInsightsDisabled(target)
                return target.query(portfolioInsightsFlagQuery(target))
            },
        },
    ])("watcher_lateResponse_discarded ($transition)", async ({ run }) => {
        stub.replies = ["hold"]
        renderWatcher(client)
        await waitFor(() => expect(stub.held).toHaveLength(1))

        await act(async () => {
            await run(client)
        })
        releaseHeldPoll(stub, [triggeredAlert])
        await servedPollsSettled(stub)

        expect(shownToasts()).toEqual([])
    })

    it("watcher_lateResponse_discarded (after an account switch away and back)", async () => {
        stub.replies = ["hold"]
        const view = renderWatcher(client)
        await waitFor(() => expect(stub.held).toHaveLength(1))

        // The auth provider stores the account, then renders it.
        sessionStorage.setItem(SESSION_KEY, OTHER_ACCOUNT_ID)
        view.rerender(watcherTree(client, OTHER_ACCOUNT_ID))
        // The watcher observes the other account: its poll ran and applied.
        await waitFor(() =>
            expect(
                client.getQueryData(alertKeys.notifications(OTHER_ACCOUNT_ID))
            ).toEqual([])
        )
        sessionStorage.setItem(SESSION_KEY, ACCOUNT_ID)
        view.rerender(watcherTree(client, ACCOUNT_ID))
        // No logout and no shutdown ran, so the cache still holds the first
        // account's poll and only the session check can discard its result.
        releaseHeldPoll(stub, [triggeredAlert])
        // The discarded fetch is re-run for the account the tab is signed in
        // to again, so the cache ends with that current poll, which answers
        // no notifications.
        await waitFor(() => expect(stub.notificationRequests).toBe(2))
        await servedPollsSettled(stub)

        expect({
            toasts: shownToasts(),
            notifications: client.getQueryData(
                alertKeys.notifications(ACCOUNT_ID)
            ),
        }).toEqual({ toasts: [], notifications: [] })
    })

    it.each<{ transition: string; run: Transition }>([
        {
            transition: "flag off",
            run: (target) => onPortfolioInsightsDisabled(target),
        },
        {
            // The activation is unchanged, so only the shared flag state
            // shows that the feature is off.
            transition: "the shared flag state turning false",
            run: (target) =>
                target.setQueryData<boolean>(
                    featureFlagKeys.portfolioInsights,
                    false
                ),
        },
        {
            transition: "logout",
            run: (target) => {
                sessionStorage.removeItem(SESSION_KEY)
                invalidateOnLogout(target)
            },
        },
        {
            transition: "an account switch away and back",
            run: (target) => {
                sessionStorage.setItem(SESSION_KEY, OTHER_ACCOUNT_ID)
                invalidateOnLogout(target)
                sessionStorage.setItem(SESSION_KEY, ACCOUNT_ID)
            },
        },
    ])(
        "watcher_transitionBeforeToastEffect_deliversNothing ($transition)",
        async ({ run }) => {
            stub.replies = [[triggeredAlert]]
            const transition = vi.fn(run)
            renderWatcher(
                client,
                <TransitionBeforeToastEffect
                    client={client}
                    transition={transition}
                />
            )
            await waitFor(() => expect(transition).toHaveBeenCalledTimes(1))
            await servedPollsSettled(stub)

            // No Toast, and no record that would hold this arming back once
            // the feature or the account returns.
            expect({
                toasts: shownToasts(),
                recorded: hasBeenShown(notificationKey(triggeredAlert)),
            }).toEqual({ toasts: [], recorded: false })
        }
    )

    it("watcher_shutdownBeforeToastEffectThenResume_toastsArmingOnce", async () => {
        // Every poll answers the same arming.
        stub.fallback = [triggeredAlert]
        seedInstruments(client)
        const shutdown = vi.fn(onPortfolioInsightsDisabled)
        renderWatcher(
            client,
            <TransitionBeforeToastEffect
                client={client}
                transition={shutdown}
            />
        )
        await waitFor(() => expect(shutdown).toHaveBeenCalledTimes(1))
        await servedPollsSettled(stub)
        const toastsBeforeResume = shownToasts().length
        const pollsBeforeResume = stub.notificationRequests

        // A flag read that starts after the shutdown publishes `true`, so the
        // watcher polls again.
        await act(async () => {
            await client.query(portfolioInsightsFlagQuery(client))
        })
        await waitFor(() =>
            expect(stub.notificationRequests).toBeGreaterThan(pollsBeforeResume)
        )
        await servedPollsSettled(stub)

        expect(shownToasts().slice(toastsBeforeResume)).toEqual([
            "Alert triggered: \u2068EasyTravel\u2069 Price above 10 (now 10.5)",
        ])
    })

    it.each<{ cache: string; seed: (notifications: Alert[]) => void }>([
        {
            // The session has moved to another account before the watcher
            // re-renders, so its own poll sends nothing, and the entry of the
            // account it still shows holds a poll that a current request for
            // the other account produced.
            cache: "produced for another account",
            seed: (notifications) => {
                sessionStorage.setItem(SESSION_KEY, OTHER_ACCOUNT_ID)
                recordFeatureResultContext(
                    notifications,
                    captureFeatureContext()
                )
            },
        },
        {
            // Written into the cache by no request at all; the watcher's own
            // poll is held, so the written entry stays.
            cache: "written without a request",
            seed: () => {
                stub.replies = ["hold"]
            },
        },
    ])(
        "watcher_cachedPollNotProducedForAccountShown_showsNoToast ($cache)",
        async ({ seed }) => {
            const notifications = [triggeredAlert]
            seed(notifications)
            client.setQueryData<Alert[]>(
                alertKeys.notifications(ACCOUNT_ID),
                notifications
            )
            renderWatcher(client)
            await waitFor(() => expect(stub.flagRequests).toBe(1))
            await settle()

            expect({
                toasts: shownToasts(),
                recorded: hasBeenShown(notificationKey(triggeredAlert)),
            }).toEqual({ toasts: [], recorded: false })
        }
    )

    it("watcher_cachedPollAfterSwitchAwayAndBack_toastsOnlyOnFreshPoll", async () => {
        // The first poll answers the arming; the poll the return to the
        // account starts is held, then answers the same arming.
        stub.replies = [[triggeredAlert], "hold"]
        seedInstruments(client)
        // The tab stores the other account as its session user before it
        // re-renders with it, as `AuthProvider` does, so the first poll is
        // not delivered.
        const storeOtherAccount = vi.fn(() => {
            sessionStorage.setItem(SESSION_KEY, OTHER_ACCOUNT_ID)
        })
        const { switchAccount } = renderSwitchableWatcher(
            client,
            <TransitionBeforeToastEffect
                client={client}
                transition={storeOtherAccount}
            />
        )
        await waitFor(() => expect(storeOtherAccount).toHaveBeenCalledTimes(1))
        await servedPollsSettled(stub)

        // Away and back in place, while the first poll stays cached.
        switchAccount(OTHER_ACCOUNT_ID)
        await servedPollsSettled(stub)
        switchAccount(ACCOUNT_ID)
        await waitFor(() => expect(stub.held).toHaveLength(1))
        await settle()
        const beforeFreshPoll = {
            toasts: [...shownToasts()],
            recorded: hasBeenShown(notificationKey(triggeredAlert)),
        }

        releaseHeldPoll(stub, [triggeredAlert])
        await servedPollsSettled(stub)

        expect({ beforeFreshPoll, afterFreshPoll: shownToasts() }).toEqual({
            beforeFreshPoll: { toasts: [], recorded: false },
            afterFreshPoll: [
                "Alert triggered: \u2068EasyTravel\u2069 Price above 10 (now 10.5)",
            ],
        })
    })

    it.each<{
        cache: string
        seedCache: (target: QueryClient) => void
        expected: string
    }>([
        {
            cache: "seeded",
            seedCache: seedInstruments,
            expected:
                "Alert triggered: \u2068EasyTravel\u2069 Price above 10 (now 10.5)",
        },
        {
            // The watcher never requests instruments itself.
            cache: "empty",
            seedCache: () => undefined,
            expected:
                "Alert triggered: \u2068instrument c0000000\u2069 Price above 10 (now 10.5)",
        },
    ])(
        "watcher_instrumentName_resolved ($cache instruments cache)",
        async ({ seedCache, expected }) => {
            stub.replies = [[triggeredAlert]]
            seedCache(client)
            renderWatcher(client)

            await waitFor(() =>
                expect(shownToastEntries()).toEqual([
                    { message: expected, variant: "info" },
                ])
            )
        }
    )

    // TARGET_PRICE above is the fixture of the cases above.
    it.each<{
        type: AlertType
        direction: AlertDirection
        threshold: number
        triggerValue: number
        expected: string
    }>([
        {
            type: "PROFIT_LOSS",
            direction: "ABOVE",
            threshold: 5,
            triggerValue: 5.25,
            expected:
                "Alert triggered: \u2068EasyTravel\u2069 P/L above 5 (now 5.25)",
        },
        {
            type: "TARGET_PRICE",
            direction: "BELOW",
            threshold: 10,
            triggerValue: 9.75,
            expected:
                "Alert triggered: \u2068EasyTravel\u2069 Price below 10 (now 9.75)",
        },
        {
            type: "PROFIT_LOSS",
            direction: "BELOW",
            threshold: -2.5,
            triggerValue: -3,
            expected:
                "Alert triggered: \u2068EasyTravel\u2069 P/L below -2.5 (now -3)",
        },
    ])(
        "watcher_typeAndDirection_toastsMatchingMessage ($type $direction)",
        async ({ expected, ...condition }) => {
            stub.replies = [[{ ...triggeredAlert, ...condition }]]
            seedInstruments(client)
            renderWatcher(client)

            await waitFor(() =>
                expect(shownToastEntries()).toEqual([
                    { message: expected, variant: "info" },
                ])
            )
        }
    )

    it("watcher_storageWriteFails_changedPollDoesNotRepeatToast", async () => {
        // Ids no other case uses: a key whose write failed stays in the
        // tracker's memory for the rest of this file.
        const alertX: Alert = {
            ...triggeredAlert,
            id: "a0000000-0000-4000-8000-0000000000f1",
        }
        const alertY: Alert = {
            ...triggeredAlert,
            id: "a0000000-0000-4000-8000-0000000000f2",
            direction: "BELOW",
            threshold: 11,
            triggerValue: 10.75,
        }
        vi.spyOn(console, "error").mockImplementation(() => undefined)
        // Bound before the spy replaces it; the app writes only sessionStorage.
        const storeItem = Storage.prototype.setItem.bind(sessionStorage)
        vi.spyOn(Storage.prototype, "setItem").mockImplementation(
            (key, value) => {
                if (key === NOTIFIED_STORAGE_KEY) {
                    throw new DOMException("quota", "QuotaExceededError")
                }
                storeItem(key, value)
            }
        )
        // The second poll changes the data, so the Toast effect runs again.
        stub.replies = [[alertX], [alertX, alertY]]
        seedInstruments(client)
        renderWatcher(client)
        await waitFor(() => expect(shownToasts()).toHaveLength(1))

        await advance(POLL_INTERVAL_MS)
        await waitFor(() => expect(stub.notificationRequests).toBe(2))
        await servedPollsSettled(stub)

        expect(shownToasts()).toEqual([
            "Alert triggered: \u2068EasyTravel\u2069 Price above 10 (now 10.5)",
            "Alert triggered: \u2068EasyTravel\u2069 Price below 11 (now 10.75)",
        ])
    })

    it.each<{
        end: string
        run: (view: RenderResult, target: QueryClient) => void
    }>([
        { end: "logout", run: logOut },
        {
            end: "feature shutdown",
            run: (_view, target) => onPortfolioInsightsDisabled(target),
        },
        {
            // The auth provider stores the account, then renders it.
            end: "account switch",
            run: (view, target) => {
                sessionStorage.setItem(SESSION_KEY, OTHER_ACCOUNT_ID)
                view.rerender(appTree(target, OTHER_ACCOUNT_ID))
            },
        },
    ])("watcher_scopeEnds_dismissesItsToastsOnly ($end)", async ({ run }) => {
        stub.replies = ["hold"]
        seedInstruments(client)
        const view = render(appTree(client, ACCOUNT_ID))
        await waitFor(() => expect(stub.held).toHaveLength(1))
        showUnrelatedToast()
        // Two alerts whose Toasts read the same: both copies must go.
        releaseHeldPoll(stub, [triggeredAlert, twinAlert])
        await waitFor(() => expect(visibleToasts()).toHaveLength(3))
        const delivered = visibleToasts()

        await inAct(() => run(view, client))

        // The unrelated Toast came first and is still up, so no 4 s timer has
        // fired yet: the end of the scope took the alert Toasts down.
        expect({ delivered, afterEnd: visibleToasts() }).toEqual({
            delivered: [UNRELATED_TOAST, ALERT_TOAST, ALERT_TOAST],
            afterEnd: [UNRELATED_TOAST],
        })
    })

    it.each<{ repoll: string; reply: Alert[]; expected: unknown[] }>([
        {
            repoll: "an equal poll",
            reply: [triggeredAlert],
            expected: [ALERT_TOAST],
        },
        {
            // Another alert of the account triggered meanwhile, so the poll
            // changes and its Toast joins the first.
            repoll: "a changed poll",
            reply: [triggeredAlert, twinAlert],
            expected: [ALERT_TOAST, ALERT_TOAST],
        },
    ])(
        "watcher_rePollInScope_keepsDeliveredToast ($repoll)",
        async ({ reply, expected }) => {
            stub.replies = [[triggeredAlert], reply]
            seedInstruments(client)
            render(appTree(client, ACCOUNT_ID))
            await waitFor(() => expect(visibleToasts()).toEqual([ALERT_TOAST]))

            // The poll the watcher's timer starts, run before the first
            // Toast's 4 s are up.
            await act(async () => {
                await client.refetchQueries({
                    queryKey: alertKeys.notifications(ACCOUNT_ID),
                })
            })
            await servedPollsSettled(stub)

            expect({
                polls: stub.notificationRequests,
                visible: visibleToasts(),
            }).toEqual({ polls: 2, visible: expected })
        }
    )

    it("watcher_strictModeRemount_keepsToastUntilScopeEnds", async () => {
        stub.fallback = [triggeredAlert]
        seedInstruments(client)
        // Cached under the current scope before the watcher mounts, so its
        // first effect run toasts the arming. StrictMode then runs every
        // effect's cleanup and the effect again at once.
        await act(async () => {
            await client.query(alertNotificationsQuery(ACCOUNT_ID))
        })
        const view = render(appTree(client, ACCOUNT_ID), {
            wrapper: StrictMode,
        })
        await waitFor(() => expect(visibleToasts()).toEqual([ALERT_TOAST]))
        await servedPollsSettled(stub)
        const mounted = visibleToasts()

        await inAct(() => logOut(view, client))

        expect({ mounted, afterLogout: visibleToasts() }).toEqual({
            mounted: [ALERT_TOAST],
            afterLogout: [],
        })
    })

    it("watcher_scopeEndsAfterItsToastTimedOut_leavesOtherToasts", async () => {
        stub.replies = [[triggeredAlert]]
        seedInstruments(client)
        const view = render(appTree(client, ACCOUNT_ID))
        await waitFor(() => expect(visibleToasts()).toEqual([ALERT_TOAST]))
        // The Toast's own timer ends it, well before the next poll.
        await advance(TOAST_LIFETIME_MS)
        showUnrelatedToast()
        const beforeLogout = visibleToasts()

        await inAct(() => logOut(view, client))

        expect({ beforeLogout, afterLogout: visibleToasts() }).toEqual({
            beforeLogout: [UNRELATED_TOAST],
            afterLogout: [UNRELATED_TOAST],
        })
    })

    // The scope ends right after the effects that deliver, before any
    // microtask they queue, as when a logout click's render first runs the
    // effects still pending and then commits. A Toast requested inside those
    // effects would reach the provider only after that commit, past the
    // dismissal, and stay for its 4 s.
    it.each<{ end: string; run: ScopeEnd }>([
        { end: "logout", run: logOutAtOnce },
        {
            end: "account switch",
            run: (show) => {
                sessionStorage.setItem(SESSION_KEY, OTHER_ACCOUNT_ID)
                show(OTHER_ACCOUNT_ID)
            },
        },
    ])(
        "watcher_scopeEndsBeforeProviderCommit_requestsNoToast ($end)",
        async ({ run }) => {
            await deliverAsScopeEnds(
                client,
                stub,
                "beforeWatcherMicrotasks",
                run
            )

            // No Toast was ever added, not even one dismissed at once, and
            // the arming is not recorded as shown.
            expect({
                recorded: hasBeenShown(notificationKey(triggeredAlert)),
                shown: shownToasts(),
            }).toEqual({ recorded: false, shown: [] })
        }
    )

    // The scope ends at the same point, after the effects that deliver and
    // before their microtask. The arming is neither toasted nor recorded, so
    // once the account signs in again or the feature resumes, the next poll
    // toasts it exactly once.
    it.each<{ end: string; run: ScopeEnd; back: AfterScopeEnd }>([
        {
            end: "logout, then a re-login as the same account",
            run: logOutAtOnce,
            back: (show) => {
                // The auth provider stores the account, then renders it.
                sessionStorage.setItem(SESSION_KEY, ACCOUNT_ID)
                show(ACCOUNT_ID)
                return Promise.resolve()
            },
        },
        {
            // The shutdown lands before the watcher re-renders, so its
            // scope is still the live one when the Toast would be requested.
            end: "feature shutdown, then a resume",
            run: (_show, target) => onPortfolioInsightsDisabled(target),
            // A flag read that starts after the shutdown publishes `true`.
            back: async (_show, target) => {
                await target.query(portfolioInsightsFlagQuery(target))
            },
        },
    ])(
        "watcher_scopeEndsBeforeToastRequestThenReturns_toastsArmingOnce ($end)",
        async ({ run, back }) => {
            const key = notificationKey(triggeredAlert)
            let afterEnd: { shown: string[]; recorded: boolean } | null = null
            await deliverAsScopeEnds(
                client,
                stub,
                "beforeWatcherMicrotasks",
                run,
                async (show, target) => {
                    afterEnd = {
                        shown: [...shownToasts()],
                        recorded: hasBeenShown(key),
                    }
                    const pollsAtEnd = stub.notificationRequests
                    await back(show, target)
                    // Every poll answers the arming, so the one the return
                    // starts toasts it; the Toast is requested as the arming
                    // is recorded.
                    await waitFor(() =>
                        expect(stub.notificationRequests).toBeGreaterThan(
                            pollsAtEnd
                        )
                    )
                    await waitFor(() => expect(hasBeenShown(key)).toBe(true))
                    await waitFor(() =>
                        expect(
                            stub.served.every((response) => response.bodyUsed)
                        ).toBe(true)
                    )
                    await new Promise<void>((resolve) => setImmediate(resolve))
                }
            )

            expect({ afterEnd, afterReturn: shownToasts() }).toEqual({
                afterEnd: { shown: [], recorded: false },
                afterReturn: [ALERT_TOAST],
            })
        }
    )

    // The scope ends one microtask after the Toast request, ahead of any
    // update the provider renders later rather than at once. The Toast is
    // committed with its request, so it is on screen when the scope ends,
    // and the end of the scope takes it down.
    it.each<{ end: string; run: ScopeEnd }>([
        { end: "logout", run: logOutAtOnce },
        {
            end: "feature shutdown",
            run: (_show, target) => onPortfolioInsightsDisabled(target),
        },
    ])(
        "watcher_scopeEndsAfterToastRequest_dismissesCommittedToast ($end)",
        async ({ run }) => {
            const outcome = await deliverAsScopeEnds(
                client,
                stub,
                "afterWatcherMicrotasks",
                run
            )

            expect(outcome).toEqual({ atEnd: [ALERT_TOAST], visible: [] })
        }
    )

    /** Renders `appTree` and waits for the Toasts of the first of `polls`. */
    async function showFirstPollToasts(
        polls: Alert[][]
    ): Promise<RenderResult> {
        stub.replies = [...polls]
        seedInstruments(client)
        const view = render(appTree(client, ACCOUNT_ID))
        await waitFor(() =>
            expect(visibleToasts()).toHaveLength(polls[0]?.length ?? 0)
        )
        return view
    }

    it.each<FocusCase>([
        {
            toast: "first of two, dismissed by a click",
            polls: [[triggeredAlert, belowAlert]],
            steps: async () => {
                focusOn(dismissOf(FIRST_TOAST))
                act(() => dismissOf(FIRST_TOAST).click())
                await settle()
            },
            expected: dismissFocus(SECOND_TOAST),
        },
        {
            toast: "first of two, dismissed by Enter",
            polls: [[triggeredAlert, belowAlert]],
            steps: async () => {
                focusOn(dismissOf(FIRST_TOAST))
                await userEvent.setup({ delay: null }).keyboard("{Enter}")
                await settle()
            },
            expected: dismissFocus(SECOND_TOAST),
        },
        {
            // No alert Toast follows the last, so the one before it takes focus.
            toast: "second of two, dismissed",
            polls: [[triggeredAlert, belowAlert]],
            steps: async () => {
                focusOn(dismissOf(SECOND_TOAST))
                act(() => dismissOf(SECOND_TOAST).click())
                await settle()
            },
            expected: dismissFocus(FIRST_TOAST),
        },
        {
            // Both go in one commit, so the Toast after the first is gone too.
            toast: "first of three, dismissed with the second",
            polls: [[triggeredAlert, belowAlert, profitAlert]],
            steps: async () => {
                focusOn(dismissOf(FIRST_TOAST))
                act(() => {
                    dismissOf(FIRST_TOAST).click()
                    dismissOf(SECOND_TOAST).click()
                })
                await settle()
            },
            expected: dismissFocus(THIRD_TOAST),
        },
        {
            // Chrome reports the removal of a focused element as focus leaving
            // for nothing, while the element is still attached; jsdom reports
            // nothing, so the event is sent as Chrome sends it, in the same
            // task as the removal and ahead of it.
            toast: "first of two, removed as Chrome reports it",
            polls: [[triggeredAlert, belowAlert]],
            steps: async () => {
                focusOn(dismissOf(FIRST_TOAST))
                act(() => {
                    const close = dismissOf(FIRST_TOAST)
                    close.dispatchEvent(
                        new FocusEvent("focusout", {
                            bubbles: true,
                            relatedTarget: null,
                        })
                    )
                    close.click()
                })
                await settle()
            },
            expected: dismissFocus(SECOND_TOAST),
        },
        {
            toast: "the only one, dismissed",
            polls: [[triggeredAlert]],
            steps: async () => {
                focusOn(originControl())
                focusOn(dismissOf(FIRST_TOAST))
                act(() => dismissOf(FIRST_TOAST).click())
                await settle()
            },
            expected: ORIGIN_CONTROL,
        },
        {
            // A later poll toasts the second alert while the first is up.
            toast: "first of two, timed out while the later one stays",
            polls: [[triggeredAlert], [triggeredAlert, belowAlert]],
            steps: async ({ target, stub }) => {
                focusOn(dismissOf(FIRST_TOAST))
                await toastLaterPoll(target, stub, TOAST_LIFETIME_MS / 2)
                await advance(TOAST_LIFETIME_MS / 2)
            },
            expected: dismissFocus(SECOND_TOAST),
        },
        {
            toast: "the only one, timed out",
            polls: [[triggeredAlert]],
            steps: async () => {
                focusOn(originControl())
                focusOn(dismissOf(FIRST_TOAST))
                await advance(TOAST_LIFETIME_MS)
            },
            expected: ORIGIN_CONTROL,
        },
        {
            toast: "first of two, timed out with the second",
            polls: [[triggeredAlert, belowAlert]],
            steps: async () => {
                focusOn(originControl())
                focusOn(dismissOf(FIRST_TOAST))
                await advance(TOAST_LIFETIME_MS)
            },
            expected: ORIGIN_CONTROL,
        },
        {
            // `focus` passes over a disabled control, so focus stays put.
            toast: "the only one, dismissed after its origin was disabled",
            polls: [[triggeredAlert]],
            steps: async () => {
                const origin = originControl()
                focusOn(origin)
                focusOn(dismissOf(FIRST_TOAST))
                origin.setAttribute("disabled", "")
                act(() => dismissOf(FIRST_TOAST).click())
                await settle()
            },
            expected: "body",
        },
    ])(
        "watcher_focusedAlertToastGoes_movesFocusToNearestToastElseOrigin ($toast)",
        async ({ polls, steps, expected }) => {
            const view = await showFirstPollToasts(polls)

            await steps({ view, target: client, stub })

            expect(focusedControl()).toBe(expected)
        }
    )

    it.each<FocusCase>([
        {
            toast: "an unfocused alert Toast, dismissed while a control holds focus",
            polls: [[triggeredAlert, belowAlert]],
            steps: async () => {
                focusOn(originControl())
                act(() => dismissOf(FIRST_TOAST).click())
                await settle()
            },
            expected: ORIGIN_CONTROL,
        },
        {
            // Focus is on the body, and the alert Toast left takes none.
            toast: "an unfocused alert Toast, timed out while nothing holds focus",
            polls: [[triggeredAlert], [triggeredAlert, belowAlert]],
            steps: async ({ target, stub }) => {
                await toastLaterPoll(target, stub, TOAST_LIFETIME_MS / 2)
                await advance(TOAST_LIFETIME_MS / 2)
            },
            expected: "body",
        },
        {
            // A click on the page takes focus off the Toast before it times
            // out, so its timeout takes nothing back.
            toast: "a focused alert Toast, left for the page, then timed out",
            polls: [[triggeredAlert], [triggeredAlert, belowAlert]],
            steps: async ({ target, stub }) => {
                focusOn(originControl())
                focusOn(dismissOf(FIRST_TOAST))
                act(() => dismissOf(FIRST_TOAST).blur())
                await toastLaterPoll(target, stub, TOAST_LIFETIME_MS / 2)
                await advance(TOAST_LIFETIME_MS / 2)
            },
            expected: "body",
        },
        {
            // A page handler swallows the move to the control, so only the
            // focus the browser reports keeps the watcher from taking it.
            toast: "a focused alert Toast, dismissed after an unseen move to a control",
            polls: [[triggeredAlert, belowAlert]],
            steps: async () => {
                focusOn(dismissOf(FIRST_TOAST))
                const swallow = (event: FocusEvent): void => {
                    event.stopImmediatePropagation()
                }
                window.addEventListener("focusin", swallow, true)
                try {
                    focusOn(originControl())
                } finally {
                    window.removeEventListener("focusin", swallow, true)
                }
                act(() => dismissOf(FIRST_TOAST).click())
                await settle()
            },
            expected: ORIGIN_CONTROL,
        },
        {
            // Other components' Toasts keep the provider's behaviour.
            toast: "a focused legacy Toast, dismissed beside an alert Toast",
            polls: [[triggeredAlert]],
            steps: async () => {
                focusOn(originControl())
                showUnrelatedToast()
                focusOn(dismissOf(UNRELATED_TOAST))
                act(() => dismissOf(UNRELATED_TOAST).click())
                await settle()
            },
            expected: "body",
        },
        {
            // The logout unmounts the watcher, which then dismisses its Toasts.
            toast: "a focused alert Toast, dismissed after the watcher unmounted",
            polls: [[triggeredAlert, belowAlert]],
            steps: async ({ view, target }) => {
                focusOn(originControl())
                focusOn(dismissOf(FIRST_TOAST))
                await inAct(() => logOut(view, target))
                await settle()
            },
            expected: "body",
        },
    ])(
        "watcher_toastGoesWithoutAlertFocusToKeep_leavesFocusAlone ($toast)",
        async ({ polls, steps, expected }) => {
            const view = await showFirstPollToasts(polls)

            await steps({ view, target: client, stub })

            expect(focusedControl()).toBe(expected)
        }
    )

    it("watcher_noToastProvider_keepsProtectedContent", async () => {
        stub.replies = [[triggeredAlert]]
        seedInstruments(client)
        render(
            <QueryClientProvider client={client}>
                <UserContextProvider
                    userId={ACCOUNT_ID}
                    logoutHandler={vi.fn()}
                >
                    <p>protected content</p>
                    <AlertNotificationWatcher />
                </UserContextProvider>
            </QueryClientProvider>
        )
        await waitFor(() => expect(stub.notificationRequests).toBe(1))
        await servedPollsSettled(stub)

        expect(screen.queryByText("protected content")).not.toBeNull()
    })
})
