import "@testing-library/jest-dom/vitest"
import { getPortfolioInsightsFlag } from "../../api/featureFlags"
import { getPortfolioInsights } from "../../api/portfolioInsights"
import type { PortfolioInsights } from "../../api/portfolioInsights/types"
import {
    acknowledgeAlert,
    createAlert,
    deleteAlert,
    listAlertNotifications,
    listAlerts,
    updateAlertEnabled,
} from "../../api/alerts"
import type { Alert, CreateAlertRequest } from "../../api/alerts/types"
import {
    ApiError,
    InvalidResponseError,
    MalformedJsonError,
    patchJson,
    services,
} from "../../api/http"

// Contract cases of the Portfolio Insights fetch modules: what each sends and
// how each maps the reply. The flag read's exact log diagnostics are covered
// in portfolioInsightsFlag.test.ts and the shared transport in http.test.ts.

type Respond = (init: RequestInit | undefined) => Promise<Response>

type Route = {
    method: string
    url: string
    respond: Respond
}

const accountId = "a0000000-0000-4000-8000-000000000000"
const instrumentId = "c0000000-0000-4000-8000-000000000001"
const alertId = "6f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f"

/** Ids no request names: a reply carrying one is about something else. */
const otherAccountId = "b0000000-0000-4000-8000-000000000000"
const otherInstrumentId = "c0000000-0000-4000-8000-000000000009"
const otherAlertId = "6f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e60"

const flagUrl = `${services.featureFlag()}/flags/portfolio-insights-enabled`

const enabledFlag = {
    id: "portfolio-insights-enabled",
    enabled: true,
    name: "Portfolio insights",
    description: "Demo feature, not financial advice.",
    isModifiable: true,
    tag: "feature",
}

const alert: Alert = {
    id: alertId,
    accountId,
    instrumentId,
    type: "TARGET_PRICE",
    direction: "ABOVE",
    threshold: 150.25,
    enabled: true,
    armingRevision: 1,
    triggeredAt: null,
    triggerValue: null,
    acknowledged: false,
    createdAt: "2026-01-15T10:30:00.000Z",
}

function jsonResponse(body: unknown, status = 200): Response {
    return new Response(JSON.stringify(body), {
        status,
        headers: { "Content-Type": "application/json" },
    })
}

function respondWith(body: unknown, status = 200): Respond {
    return () => Promise.resolve(jsonResponse(body, status))
}

/** Never settles on its own; rejects with AbortError once its signal aborts. */
function hangUntilAborted(init: RequestInit | undefined): Promise<Response> {
    return new Promise<Response>((_, reject) => {
        const signal = init?.signal
        const abort = (): void =>
            reject(new DOMException("Aborted", "AbortError"))
        if (signal?.aborted) {
            abort()
            return
        }
        signal?.addEventListener("abort", abort, { once: true })
    })
}

function requestUrl(input: RequestInfo | URL): string {
    if (typeof input === "string") {
        return input
    }
    return input instanceof URL ? input.href : input.url
}

/**
 * Answers each request from the route matching its URL and method. Anything
 * else gets a 404, so a wrong path or method fails the case instead of
 * passing silently.
 */
function stubFetch(...routes: Route[]) {
    return vi.spyOn(window, "fetch").mockImplementation((input, init) => {
        const url = requestUrl(input)
        const method = init?.method ?? "GET"
        const route = routes.find(
            (candidate) => candidate.url === url && candidate.method === method
        )
        return route
            ? route.respond(init)
            : Promise.resolve(
                  jsonResponse({ error: `no stub for ${method} ${url}` }, 404)
              )
    })
}

function spyConsole() {
    return [
        vi.spyOn(console, "error").mockImplementation(() => undefined),
        vi.spyOn(console, "warn").mockImplementation(() => undefined),
        vi.spyOn(console, "info").mockImplementation(() => undefined),
        vi.spyOn(console, "debug").mockImplementation(() => undefined),
    ]
}

/** Resolves with the rejection reason, or `undefined` when the call resolved. */
function rejectionOf(pending: Promise<unknown>): Promise<unknown> {
    return pending.then(
        () => undefined,
        (error: unknown) => error
    )
}

/**
 * Maps each top-level member name of a JSON object text to the raw source
 * text of its value, in any member order and with any insignificant
 * whitespace, so a number token is compared exactly as sent and never
 * through a JavaScript Number. `undefined` unless the text is a JSON object.
 */
function jsonMemberTokens(text: string): Map<string, string> | undefined {
    let parsed: unknown
    try {
        parsed = JSON.parse(text)
    } catch {
        return undefined
    }
    if (
        typeof parsed !== "object" ||
        parsed === null ||
        Array.isArray(parsed)
    ) {
        return undefined
    }
    // The text is now one valid JSON object, so the walk below only finds
    // where each member name and value starts and ends.
    const skipWhitespace = (from: number): number => {
        let at = from
        while (/[ \t\n\r]/.test(text.charAt(at))) {
            at += 1
        }
        return at
    }
    const stringEnd = (opening: number): number => {
        let at = opening + 1
        while (at < text.length && text.charAt(at) !== '"') {
            at += text.charAt(at) === "\\" ? 2 : 1
        }
        return at + 1
    }
    // A nested object or array ends at its matching bracket, counting only
    // brackets outside strings; a number or literal at whitespace, `,` or `}`.
    const valueEnd = (start: number): number => {
        const first = text.charAt(start)
        if (first === '"') {
            return stringEnd(start)
        }
        let at = start
        if (first !== "{" && first !== "[") {
            while (at < text.length && !/[ \t\n\r,}]/.test(text.charAt(at))) {
                at += 1
            }
            return at
        }
        let depth = 0
        do {
            const char = text.charAt(at)
            if (char === '"') {
                at = stringEnd(at)
                continue
            }
            if (char === "{" || char === "[") {
                depth += 1
            } else if (char === "}" || char === "]") {
                depth -= 1
            }
            at += 1
        } while (depth > 0 && at < text.length)
        return at
    }
    const members = new Map<string, string>()
    let at = skipWhitespace(skipWhitespace(0) + 1)
    while (at < text.length && text.charAt(at) !== "}") {
        const nameEnd = stringEnd(at)
        const name: unknown = JSON.parse(text.slice(at, nameEnd))
        const valueStart = skipWhitespace(skipWhitespace(nameEnd) + 1)
        const end = valueEnd(valueStart)
        members.set(String(name), text.slice(valueStart, end))
        at = skipWhitespace(end)
        if (text.charAt(at) === ",") {
            at = skipWhitespace(at + 1)
        }
    }
    return members
}

function apiErrorShape(error: unknown) {
    return {
        isApiError: error instanceof ApiError,
        status: error instanceof ApiError ? error.status : undefined,
    }
}

afterEach(() => {
    vi.restoreAllMocks()
    vi.useRealTimers()
})

const flagResponses: { label: string; respond: Respond; expected: boolean }[] =
    [
        {
            label: "enabled true",
            respond: respondWith(enabledFlag),
            expected: true,
        },
        {
            label: "enabled false",
            respond: respondWith({ ...enabledFlag, enabled: false }),
            expected: false,
        },
        {
            label: "404",
            respond: respondWith({ error: "flag not found" }, 404),
            expected: false,
        },
        {
            label: "network error",
            respond: () => Promise.reject(new TypeError("Failed to fetch")),
            expected: false,
        },
        {
            label: "non-boolean enabled",
            respond: respondWith({ ...enabledFlag, enabled: "true" }),
            expected: false,
        },
        {
            label: "other id",
            respond: respondWith({
                ...enabledFlag,
                id: "frontend_feature_flag_management",
            }),
            expected: false,
        },
    ]

// Every row runs the same clock: only the true row may resolve true, and each
// false row must fail closed and leave a log entry.
it.each(flagResponses)(
    "getPortfolioInsightsFlag_response_mapsToBoolean ($label)",
    async ({ respond, expected }) => {
        vi.useFakeTimers({ shouldAdvanceTime: true })
        const consoleSpies = spyConsole()
        stubFetch({ method: "GET", url: flagUrl, respond })

        const pending = getPortfolioInsightsFlag()
        await vi.advanceTimersByTimeAsync(2000)
        const enabled = await pending

        expect({
            enabled,
            logged: consoleSpies.some((spy) => spy.mock.calls.length > 0),
        }).toEqual({ enabled: expected, logged: !expected })
    }
)

// The hung row of the matrix above, on a clock that moves only when advanced,
// so the deadline is pinned on both sides of 2,000 ms: the request is still
// live 1 ms before it, and is aborted and answered `false` at it.
it("getPortfolioInsightsFlag_response_mapsToBoolean (hung read aborted at 2 s)", async () => {
    vi.useFakeTimers()
    const [consoleError] = spyConsole()
    let requestSignal: AbortSignal | null | undefined
    stubFetch({
        method: "GET",
        url: flagUrl,
        respond: (init) => {
            requestSignal = init?.signal
            return hangUntilAborted(init)
        },
    })
    // Read without awaiting, so a read still open at the deadline fails the
    // assertion below instead of stalling the case.
    let enabled: boolean | undefined

    void getPortfolioInsightsFlag().then((value) => {
        enabled = value
    })
    await vi.advanceTimersByTimeAsync(1999)
    const beforeDeadline = { aborted: requestSignal?.aborted, enabled }
    await vi.advanceTimersByTimeAsync(1)

    expect({
        beforeDeadline,
        atDeadline: { aborted: requestSignal?.aborted, enabled },
        logged: consoleError.mock.calls,
    }).toEqual({
        beforeDeadline: { aborted: false, enabled: undefined },
        atDeadline: { aborted: true, enabled: false },
        logged: [
            [
                "[getPortfolioInsightsFlag] flag read failed",
                expect.objectContaining({ reason: "timeout" }),
            ],
        ],
    })
})

it("getPortfolioInsightsFlag_request_usesHyphenatedPath", async () => {
    spyConsole()
    const fetchSpy = stubFetch({
        method: "GET",
        url: flagUrl,
        respond: respondWith(enabledFlag),
    })

    await getPortfolioInsightsFlag()

    expect(fetchSpy.mock.calls.map(([input]) => requestUrl(input))).toEqual([
        expect.stringMatching(
            /\/feature-flag-service\/v1\/flags\/portfolio-insights-enabled$/
        ),
    ])
})

it("getPortfolioInsights_forbidden_throwsApiError403", async () => {
    stubFetch({
        method: "GET",
        url: `${services.broker()}/portfolio/insights/${accountId}`,
        respond: respondWith({ error: "feature_disabled" }, 403),
    })

    const error = await rejectionOf(getPortfolioInsights(accountId))

    expect(apiErrorShape(error)).toEqual({ isApiError: true, status: 403 })
})

const insightsUrl = `${services.broker()}/portfolio/insights/${accountId}`

/** A 200 whose body is `text` exactly, for tokens JSON.stringify cannot write. */
function respondWithText(text: string): Respond {
    return () =>
        Promise.resolve(
            new Response(text, {
                status: 200,
                headers: { "Content-Type": "application/json" },
            })
        )
}

/** What a rejection tells its logger, and whether it names the request. */
function invalidResponseShape(error: unknown) {
    const message = error instanceof Error ? error.message : ""
    return {
        isInvalidResponse: error instanceof InvalidResponseError,
        name: error instanceof Error ? error.name : undefined,
        field: error instanceof InvalidResponseError ? error.field : undefined,
        message,
        mentionsRequest:
            message.includes(accountId) || message.includes("/broker-service"),
    }
}

const easyTravel = {
    instrumentId,
    name: "EasyTravel",
    quantity: 5,
    value: 60,
    percent: 120,
}

// A negative close values its holding below zero; figures are signed.
const easyHealth = {
    instrumentId: "c0000000-0000-4000-8000-000000000002",
    name: "EasyHealth",
    quantity: 2,
    value: -10,
    percent: -20,
}

const heldInsights: PortfolioInsights = {
    totalValue: 50,
    totalInvested: 80,
    unrealizedPnl: -30,
    unrealizedPnlPercent: -37.5,
    allocations: [easyTravel, easyHealth],
    largestPosition: easyTravel,
    riskLevel: "HIGH",
}

it.each<{ holdings: string; body: PortfolioInsights }>([
    { holdings: "held, signed figures", body: heldInsights },
    {
        holdings: "none",
        body: {
            totalValue: 0,
            totalInvested: 0,
            unrealizedPnl: 0,
            unrealizedPnlPercent: 0,
            allocations: [],
            largestPosition: null,
            riskLevel: null,
        },
    },
])(
    "getPortfolioInsights_validBody_returnsFiguresUnchanged ($holdings)",
    async ({ body }) => {
        stubFetch({
            method: "GET",
            url: insightsUrl,
            respond: respondWith(body),
        })

        const insights = await getPortfolioInsights(accountId)

        expect(insights).toEqual(body)
    }
)

const malformedInsights: {
    variant: string
    bodyText: string
    field: string
}[] = [
    { variant: "array body", bodyText: "[]", field: "body" },
    { variant: "null body", bodyText: "null", field: "body" },
    {
        variant: "missing figure",
        bodyText: JSON.stringify({ ...heldInsights, totalValue: undefined }),
        field: "totalValue",
    },
    {
        variant: "figure as text",
        bodyText: JSON.stringify({ ...heldInsights, totalInvested: "80" }),
        field: "totalInvested",
    },
    {
        variant: "figure overflowing to Infinity",
        bodyText: JSON.stringify(heldInsights).replace(
            '"unrealizedPnl":-30',
            '"unrealizedPnl":1e400'
        ),
        field: "unrealizedPnl",
    },
    {
        variant: "null figure",
        bodyText: JSON.stringify({
            ...heldInsights,
            unrealizedPnlPercent: null,
        }),
        field: "unrealizedPnlPercent",
    },
    {
        variant: "missing allocations",
        bodyText: JSON.stringify({ ...heldInsights, allocations: undefined }),
        field: "allocations",
    },
    {
        variant: "allocations as an object",
        bodyText: JSON.stringify({ ...heldInsights, allocations: {} }),
        field: "allocations",
    },
    {
        variant: "null allocation",
        bodyText: JSON.stringify({
            ...heldInsights,
            allocations: [easyTravel, null],
        }),
        field: "allocations[1]",
    },
    {
        variant: "allocation without instrument id",
        bodyText: JSON.stringify({
            ...heldInsights,
            allocations: [{ ...easyTravel, instrumentId: "" }],
        }),
        field: "allocations[0].instrumentId",
    },
    {
        variant: "allocation name not text",
        bodyText: JSON.stringify({
            ...heldInsights,
            allocations: [{ ...easyTravel, name: 7 }],
        }),
        field: "allocations[0].name",
    },
    {
        variant: "allocation value overflowing to -Infinity",
        bodyText: JSON.stringify(heldInsights).replace(
            '"value":-10',
            '"value":-1e400'
        ),
        field: "allocations[1].value",
    },
    {
        variant: "allocation percent as text",
        bodyText: JSON.stringify({
            ...heldInsights,
            allocations: [easyTravel, { ...easyHealth, percent: "-20" }],
        }),
        field: "allocations[1].percent",
    },
    {
        variant: "missing largest position",
        bodyText: JSON.stringify({
            ...heldInsights,
            largestPosition: undefined,
        }),
        field: "largestPosition",
    },
    {
        variant: "largest position without quantity",
        bodyText: JSON.stringify({
            ...heldInsights,
            largestPosition: { ...easyTravel, quantity: undefined },
        }),
        field: "largestPosition.quantity",
    },
    {
        variant: "lowercase risk level",
        bodyText: JSON.stringify({ ...heldInsights, riskLevel: "high" }),
        field: "riskLevel",
    },
    {
        variant: "unknown risk level",
        bodyText: JSON.stringify({ ...heldInsights, riskLevel: "EXTREME" }),
        field: "riskLevel",
    },
    {
        variant: "missing risk level",
        bodyText: JSON.stringify({ ...heldInsights, riskLevel: undefined }),
        field: "riskLevel",
    },
]

// The message names only the failing field: no URL, account id or value.
it.each(malformedInsights)(
    "getPortfolioInsights_malformedBody_rejectsInvalidResponseError ($variant)",
    async ({ bodyText, field }) => {
        stubFetch({
            method: "GET",
            url: insightsUrl,
            respond: respondWithText(bodyText),
        })

        const error = await rejectionOf(getPortfolioInsights(accountId))

        expect(invalidResponseShape(error)).toEqual({
            isInvalidResponse: true,
            name: "InvalidResponseError",
            field,
            message: `Invalid response body at ${field}`,
            mentionsRequest: false,
        })
    }
)

it("listAlerts_response_unwrapsResults", async () => {
    stubFetch({
        method: "GET",
        url: `${services.broker()}/alerts?accountId=${accountId}`,
        respond: respondWith({ results: [alert] }),
    })

    const alerts = await listAlerts(accountId)

    expect(alerts).toEqual([alert])
})

const triggeredAlert: Alert = {
    ...alert,
    id: "6f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e50",
    armingRevision: 2,
    triggeredAt: "2026-01-15T11:00:00.000Z",
    triggerValue: 151.5,
}

// A disabled alert keeps its trigger data, so it is still a notification, and
// a trigger value of 0 is a reading, not a missing one.
const disabledTriggeredAlert: Alert = {
    ...triggeredAlert,
    id: "6f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e51",
    type: "PROFIT_LOSS",
    direction: "BELOW",
    threshold: 1,
    enabled: false,
    triggeredAt: "2026-01-15T10:45:00.000Z",
    triggerValue: 0,
}

const notificationsUrl = `${services.broker()}/alerts/notifications?accountId=${accountId}&unacknowledged=true`

// Both reads share one envelope decoder, so every case runs against both. The
// list also holds armed alerts; a notification has always triggered.
const alertReads: {
    read: string
    url: string
    call: () => Promise<Alert[]>
    entries: Alert[]
}[] = [
    {
        read: "listAlerts",
        url: `${services.broker()}/alerts?accountId=${accountId}`,
        call: () => listAlerts(accountId),
        entries: [triggeredAlert, alert],
    },
    {
        read: "listAlertNotifications",
        url: notificationsUrl,
        call: () => listAlertNotifications(accountId, true),
        entries: [triggeredAlert, disabledTriggeredAlert],
    },
]

it.each(alertReads)(
    "alertRead_validBody_returnsEntriesUnchanged ($read)",
    async ({ url, call, entries }) => {
        stubFetch({
            method: "GET",
            url,
            respond: respondWith({ results: entries }),
        })

        const alerts = await call()

        expect(alerts).toEqual(entries)
    }
)

// Services may write a GUID in either letter case; the reply still names the
// requested account, so its entries are returned as the broker wrote them.
it.each(alertReads)(
    "alertRead_accountIdInOtherLetterCase_returnsEntriesUnchanged ($read)",
    async ({ url, call, entries }) => {
        const replied = entries.map((entry) => ({
            ...entry,
            accountId: entry.accountId.toUpperCase(),
        }))
        stubFetch({
            method: "GET",
            url,
            respond: respondWith({ results: replied }),
        })

        const alerts = await call()

        expect(alerts).toEqual(replied)
    }
)

const acknowledgedTriggeredAlert: Alert = {
    ...triggeredAlert,
    id: "6f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e52",
    triggeredAt: "2026-01-15T10:50:00.000Z",
    acknowledged: true,
}

// Omitted means true, unacknowledged only; false reads all, acknowledged too.
const unacknowledgedOptions: {
    option: string
    call: () => Promise<Alert[]>
    url: string
    entries: Alert[]
}[] = [
    {
        option: "omitted",
        call: () => listAlertNotifications(accountId),
        url: notificationsUrl,
        entries: [triggeredAlert, disabledTriggeredAlert],
    },
    {
        option: "true",
        call: () => listAlertNotifications(accountId, true),
        url: notificationsUrl,
        entries: [triggeredAlert, disabledTriggeredAlert],
    },
    {
        option: "false",
        call: () => listAlertNotifications(accountId, false),
        url: `${services.broker()}/alerts/notifications?accountId=${accountId}&unacknowledged=false`,
        entries: [
            triggeredAlert,
            acknowledgedTriggeredAlert,
            disabledTriggeredAlert,
        ],
    },
]

it.each(unacknowledgedOptions)(
    "listAlertNotifications_unacknowledgedOption_requestsMatchingQuery ($option)",
    async ({ call, url, entries }) => {
        const fetchSpy = stubFetch({
            method: "GET",
            url,
            respond: respondWith({ results: entries }),
        })

        const alerts = await call()

        expect({
            alerts,
            urls: fetchSpy.mock.calls.map(([input]) => requestUrl(input)),
        }).toEqual({ alerts: entries, urls: [url] })
    }
)

// A row the list accepts as armed is malformed as a notification: one without
// its trigger time and value would show a reading the broker never took. The
// message names only the failing field: no URL, account id or value.
const untriggeredNotificationBodies: {
    variant: string
    bodyText: string
    field: string
}[] = [
    {
        variant: "armed alert after a triggered one",
        bodyText: JSON.stringify({ results: [triggeredAlert, alert] }),
        field: "results[1].triggeredAt",
    },
    {
        variant: "null triggered time",
        bodyText: JSON.stringify({
            results: [{ ...triggeredAlert, triggeredAt: null }],
        }),
        field: "results[0].triggeredAt",
    },
    {
        variant: "missing triggered time",
        bodyText: JSON.stringify({
            results: [{ ...triggeredAlert, triggeredAt: undefined }],
        }),
        field: "results[0].triggeredAt",
    },
    {
        variant: "null trigger value",
        bodyText: JSON.stringify({
            results: [{ ...triggeredAlert, triggerValue: null }],
        }),
        field: "results[0].triggerValue",
    },
    {
        variant: "missing trigger value",
        bodyText: JSON.stringify({
            results: [{ ...triggeredAlert, triggerValue: undefined }],
        }),
        field: "results[0].triggerValue",
    },
    {
        variant: "trigger value overflowing to Infinity",
        bodyText: JSON.stringify({ results: [triggeredAlert] }).replace(
            '"triggerValue":151.5',
            '"triggerValue":1e400'
        ),
        field: "results[0].triggerValue",
    },
]

it.each(untriggeredNotificationBodies)(
    "listAlertNotifications_rowWithoutTrigger_rejectsInvalidResponseError ($variant)",
    async ({ bodyText, field }) => {
        stubFetch({
            method: "GET",
            url: notificationsUrl,
            respond: respondWithText(bodyText),
        })

        const error = await rejectionOf(listAlertNotifications(accountId, true))

        expect(invalidResponseShape(error)).toEqual({
            isInvalidResponse: true,
            name: "InvalidResponseError",
            field,
            message: `Invalid response body at ${field}`,
            mentionsRequest: false,
        })
    }
)

const malformedAlertBodies: {
    variant: string
    bodyText: string
    field: string
}[] = [
    { variant: "array body", bodyText: "[]", field: "body" },
    { variant: "missing results", bodyText: "{}", field: "results" },
    {
        variant: "results as an object",
        bodyText: JSON.stringify({ results: {} }),
        field: "results",
    },
    {
        variant: "null entry",
        bodyText: JSON.stringify({ results: [triggeredAlert, null] }),
        field: "results[1]",
    },
    {
        variant: "empty id",
        bodyText: JSON.stringify({ results: [{ ...alert, id: "" }] }),
        field: "results[0].id",
    },
    {
        variant: "non-GUID id",
        bodyText: JSON.stringify({ results: [{ ...alert, id: "not-a-guid" }] }),
        field: "results[0].id",
    },
    {
        variant: "missing account id",
        bodyText: JSON.stringify({
            results: [{ ...alert, accountId: undefined }],
        }),
        field: "results[0].accountId",
    },
    // A row of another account is refused like a malformed one, so it never
    // reaches the requested account's cache, list or Toasts.
    {
        variant: "empty account id",
        bodyText: JSON.stringify({ results: [{ ...alert, accountId: "" }] }),
        field: "results[0].accountId",
    },
    {
        variant: "non-GUID account id",
        bodyText: JSON.stringify({ results: [{ ...alert, accountId: "1" }] }),
        field: "results[0].accountId",
    },
    {
        variant: "other account id",
        bodyText: JSON.stringify({
            results: [{ ...alert, accountId: otherAccountId }],
        }),
        field: "results[0].accountId",
    },
    {
        variant: "other account in a later entry",
        bodyText: JSON.stringify({
            results: [
                triggeredAlert,
                { ...disabledTriggeredAlert, accountId: otherAccountId },
            ],
        }),
        field: "results[1].accountId",
    },
    {
        variant: "instrument id as a number",
        bodyText: JSON.stringify({ results: [{ ...alert, instrumentId: 1 }] }),
        field: "results[0].instrumentId",
    },
    {
        variant: "empty instrument id",
        bodyText: JSON.stringify({ results: [{ ...alert, instrumentId: "" }] }),
        field: "results[0].instrumentId",
    },
    {
        variant: "non-GUID instrument id",
        bodyText: JSON.stringify({
            results: [{ ...alert, instrumentId: "not-a-guid" }],
        }),
        field: "results[0].instrumentId",
    },
    {
        variant: "lowercase type",
        bodyText: JSON.stringify({
            results: [{ ...alert, type: "target_price" }],
        }),
        field: "results[0].type",
    },
    {
        variant: "unknown direction",
        bodyText: JSON.stringify({ results: [{ ...alert, direction: "UP" }] }),
        field: "results[0].direction",
    },
    {
        variant: "threshold as text",
        bodyText: JSON.stringify({
            results: [{ ...alert, threshold: "150.25" }],
        }),
        field: "results[0].threshold",
    },
    {
        variant: "threshold overflowing to Infinity",
        bodyText: JSON.stringify({ results: [alert] }).replace(
            '"threshold":150.25',
            '"threshold":1e400'
        ),
        field: "results[0].threshold",
    },
    {
        variant: "enabled as text",
        bodyText: JSON.stringify({ results: [{ ...alert, enabled: "true" }] }),
        field: "results[0].enabled",
    },
    {
        variant: "arming revision 0",
        bodyText: JSON.stringify({
            results: [{ ...alert, armingRevision: 0 }],
        }),
        field: "results[0].armingRevision",
    },
    {
        variant: "fractional arming revision",
        bodyText: JSON.stringify({
            results: [{ ...alert, armingRevision: 1.5 }],
        }),
        field: "results[0].armingRevision",
    },
    {
        variant: "triggered time as a number",
        bodyText: JSON.stringify({
            results: [{ ...triggeredAlert, triggeredAt: 0 }],
        }),
        field: "results[0].triggeredAt",
    },
    {
        variant: "trigger value as text",
        bodyText: JSON.stringify({
            results: [{ ...triggeredAlert, triggerValue: "151.5" }],
        }),
        field: "results[0].triggerValue",
    },
    {
        variant: "missing acknowledged",
        bodyText: JSON.stringify({
            results: [{ ...alert, acknowledged: undefined }],
        }),
        field: "results[0].acknowledged",
    },
    {
        variant: "null creation time",
        bodyText: JSON.stringify({ results: [{ ...alert, createdAt: null }] }),
        field: "results[0].createdAt",
    },
]

// The message names only the failing field: no URL, account id or value.
it.each(
    alertReads.flatMap(({ read, url, call }) =>
        malformedAlertBodies.map((body) => ({ read, url, call, ...body }))
    )
)(
    "alertRead_malformedBody_rejectsInvalidResponseError ($read, $variant)",
    async ({ url, call, bodyText, field }) => {
        stubFetch({ method: "GET", url, respond: respondWithText(bodyText) })

        const error = await rejectionOf(call())

        expect(invalidResponseShape(error)).toEqual({
            isInvalidResponse: true,
            name: "InvalidResponseError",
            field,
            message: `Invalid response body at ${field}`,
            mentionsRequest: false,
        })
    }
)

const featureRequests: {
    request: string
    method: string
    url: string
    call: (signal: AbortSignal) => Promise<unknown>
}[] = [
    {
        request: "getPortfolioInsights",
        method: "GET",
        url: `${services.broker()}/portfolio/insights/${accountId}`,
        call: (signal) => getPortfolioInsights(accountId, signal),
    },
    {
        request: "listAlerts",
        method: "GET",
        url: `${services.broker()}/alerts?accountId=${accountId}`,
        call: (signal) => listAlerts(accountId, signal),
    },
    {
        request: "listAlertNotifications",
        method: "GET",
        url: `${services.broker()}/alerts/notifications?accountId=${accountId}&unacknowledged=true`,
        call: (signal) => listAlertNotifications(accountId, true, signal),
    },
    {
        request: "createAlert",
        method: "POST",
        url: `${services.broker()}/alerts`,
        call: (signal) => createAlert(createRequest, signal),
    },
    {
        request: "updateAlertEnabled",
        method: "PATCH",
        url: `${services.broker()}/alerts/${alertId}`,
        call: (signal) => updateAlertEnabled(accountId, alertId, true, signal),
    },
    {
        request: "deleteAlert",
        method: "DELETE",
        url: `${services.broker()}/alerts/${alertId}`,
        call: (signal) => deleteAlert(alertId, signal),
    },
    {
        request: "acknowledgeAlert",
        method: "POST",
        url: `${services.broker()}/alerts/${alertId}/acknowledge`,
        call: (signal) => acknowledgeAlert(alertId, signal),
    },
]

it.each(featureRequests)(
    "featureRequest_signalAborted_rejectsAbortError ($request)",
    async ({ method, url, call }) => {
        const sent: (AbortSignal | null | undefined)[] = []
        stubFetch({
            method,
            url,
            respond: (init) => {
                sent.push(init?.signal)
                return hangUntilAborted(init)
            },
        })
        const caller = new AbortController()

        const pending = rejectionOf(call(caller.signal))
        caller.abort()
        const error = await pending

        expect({
            name: (error as Error).name,
            forwarded: sent.length === 1 && sent[0] === caller.signal,
        }).toEqual({ name: "AbortError", forwarded: true })
    }
)

// The threshold is asserted as its raw token in the body text: parsing it
// would turn the token into a Number and round 9999999999.99999999 to
// 10000000000.
it.each([
    { input: "9999999999.99999999", token: "9999999999.99999999" },
    { input: "1.500", token: "1.5" },
])(
    "createAlert_threshold_sentAsExactToken ($input)",
    async ({ input, token }) => {
        let sentBody: unknown
        stubFetch({
            method: "POST",
            url: `${services.broker()}/alerts`,
            respond: (init) => {
                sentBody = init?.body
                return Promise.resolve(jsonResponse(alert, 201))
            },
        })
        const request: CreateAlertRequest = {
            accountId,
            type: "TARGET_PRICE",
            instrumentId,
            direction: "ABOVE",
            threshold: input,
        }

        await createAlert(request)

        const bodyToken =
            typeof sentBody === "string"
                ? jsonMemberTokens(sentBody)?.get("threshold")
                : undefined
        const otherFields: unknown =
            typeof sentBody === "string"
                ? JSON.parse(sentBody, (name: string, value: unknown) =>
                      name === "threshold" ? undefined : value
                  )
                : undefined
        expect({ bodyToken, otherFields }).toEqual({
            bodyToken: token,
            otherFields: {
                accountId,
                type: "TARGET_PRICE",
                instrumentId,
                direction: "ABOVE",
            },
        })
    }
)

const createRequest: CreateAlertRequest = {
    accountId,
    type: "TARGET_PRICE",
    instrumentId,
    direction: "ABOVE",
    threshold: "150.25",
}

it("deleteAlert_noContent204_resolves", async () => {
    stubFetch({
        method: "DELETE",
        url: `${services.broker()}/alerts/${alertId}`,
        respond: () => Promise.resolve(new Response(null, { status: 204 })),
    })

    const error = await rejectionOf(deleteAlert(alertId))

    expect(error).toBeUndefined()
})

// The action is id-only: nothing is sent, so nothing is described either.
it("acknowledgeAlert_noContent204_sendsIdOnlyRequestAndResolves", async () => {
    let sent: RequestInit | undefined
    stubFetch({
        method: "POST",
        url: `${services.broker()}/alerts/${alertId}/acknowledge`,
        respond: (init) => {
            sent = init
            return Promise.resolve(new Response(null, { status: 204 }))
        },
    })

    const error = await rejectionOf(acknowledgeAlert(alertId))

    expect({ error, body: sent?.body, headers: sent?.headers }).toEqual({
        error: undefined,
        body: undefined,
        headers: { Accept: "application/json" },
    })
})

/** The four alert writes, each with the one status the broker answers. */
const alertWrites: {
    write: string
    method: string
    url: string
    call: () => Promise<unknown>
    others: number[]
}[] = [
    {
        write: "createAlert",
        method: "POST",
        url: `${services.broker()}/alerts`,
        call: () => createAlert(createRequest),
        others: [200, 202],
    },
    {
        write: "updateAlertEnabled",
        method: "PATCH",
        url: `${services.broker()}/alerts/${alertId}`,
        call: () => updateAlertEnabled(accountId, alertId, false),
        others: [201, 202, 204],
    },
    {
        write: "deleteAlert",
        method: "DELETE",
        url: `${services.broker()}/alerts/${alertId}`,
        call: () => deleteAlert(alertId),
        others: [200, 202],
    },
    {
        write: "acknowledgeAlert",
        method: "POST",
        url: `${services.broker()}/alerts/${alertId}/acknowledge`,
        call: () => acknowledgeAlert(alertId),
        others: [200, 202],
    },
]

/** A `status` reply carrying `alert`, or no body where the status forbids one. */
function alertResponse(status: number): Response {
    return status === 204
        ? new Response(null, { status })
        : jsonResponse(alert, status)
}

// An alert-shaped body under any other 2xx must not confirm the write.
it.each(
    alertWrites.flatMap(({ others, ...write }) =>
        others.map((status) => ({ ...write, status }))
    )
)(
    "alertWrite_unexpectedSuccessStatus_rejectsApiErrorBeforeBodyRead ($write $status)",
    async ({ method, url, call, status }) => {
        const response = alertResponse(status)
        stubFetch({ method, url, respond: () => Promise.resolve(response) })

        const error = await rejectionOf(call())

        expect({
            ...apiErrorShape(error),
            bodyRead: response.bodyUsed,
        }).toEqual({ isApiError: true, status, bodyRead: false })
    }
)

it("updateAlertEnabled_ok200_sendsEnabledAndReturnsAlert", async () => {
    const snapshot: Alert = { ...alert, enabled: false }
    let sent: RequestInit | undefined
    stubFetch({
        method: "PATCH",
        url: `${services.broker()}/alerts/${alertId}`,
        respond: (init) => {
            sent = init
            return Promise.resolve(jsonResponse(snapshot))
        },
    })

    const updated = await updateAlertEnabled(accountId, alertId, false)

    expect({ updated, body: sent?.body }).toEqual({
        updated: snapshot,
        body: '{"enabled":false}',
    })
})

/** The two writes whose success carries the alert: create 201, PATCH 200. */
const alertBodyWrites: {
    write: string
    method: string
    url: string
    status: number
    call: () => Promise<unknown>
}[] = [
    {
        write: "createAlert",
        method: "POST",
        url: `${services.broker()}/alerts`,
        status: 201,
        call: () => createAlert(createRequest),
    },
    {
        write: "updateAlertEnabled",
        method: "PATCH",
        url: `${services.broker()}/alerts/${alertId}`,
        status: 200,
        call: () => updateAlertEnabled(accountId, alertId, true),
    },
]

const invalidAlertBodies: { variant: string; body: unknown; field: string }[] =
    [
        { variant: "array body", body: [], field: "body" },
        { variant: "null body", body: null, field: "body" },
        {
            variant: "missing id",
            body: { ...alert, id: undefined },
            field: "body.id",
        },
        // An id other than the canonical GUID the broker writes must not
        // confirm the write.
        {
            variant: "numeric text id",
            body: { ...alert, id: "5" },
            field: "body.id",
        },
        {
            variant: "non-GUID id",
            body: { ...alert, id: "not-a-guid" },
            field: "body.id",
        },
        {
            variant: "unhyphenated GUID id",
            body: { ...alert, id: alertId.replaceAll("-", "") },
            field: "body.id",
        },
        {
            variant: "threshold as text",
            body: { ...alert, threshold: "150.25" },
            field: "body.threshold",
        },
        {
            variant: "missing creation time",
            body: { ...alert, createdAt: undefined },
            field: "body.createdAt",
        },
    ]

// The message names only the failing field: no URL, account id or value.
it.each(
    alertBodyWrites.flatMap((write) =>
        invalidAlertBodies.map((body) => ({ ...write, ...body }))
    )
)(
    "alertWrite_invalidAlertBody_rejectsInvalidResponseError ($write, $variant)",
    async ({ method, url, status, call, body, field }) => {
        stubFetch({ method, url, respond: respondWith(body, status) })

        const error = await rejectionOf(call())

        expect(invalidResponseShape(error)).toEqual({
            isInvalidResponse: true,
            name: "InvalidResponseError",
            field,
            message: `Invalid response body at ${field}`,
            mentionsRequest: false,
        })
    }
)

/**
 * Well-formed write replies about an account, instrument or alert other than
 * the request's: create names its account and instrument, PATCH its account
 * and alert id.
 */
const otherIdentityReplies: {
    write: string
    variant: string
    method: string
    url: string
    status: number
    call: () => Promise<unknown>
    body: Alert
    field: string
}[] = [
    {
        write: "createAlert",
        variant: "other account id",
        method: "POST",
        url: `${services.broker()}/alerts`,
        status: 201,
        call: () => createAlert(createRequest),
        body: { ...alert, accountId: otherAccountId },
        field: "body.accountId",
    },
    {
        write: "createAlert",
        variant: "empty account id",
        method: "POST",
        url: `${services.broker()}/alerts`,
        status: 201,
        call: () => createAlert(createRequest),
        body: { ...alert, accountId: "" },
        field: "body.accountId",
    },
    {
        write: "createAlert",
        variant: "non-GUID account id",
        method: "POST",
        url: `${services.broker()}/alerts`,
        status: 201,
        call: () => createAlert(createRequest),
        body: { ...alert, accountId: "1" },
        field: "body.accountId",
    },
    {
        write: "createAlert",
        variant: "other instrument id",
        method: "POST",
        url: `${services.broker()}/alerts`,
        status: 201,
        call: () => createAlert(createRequest),
        body: { ...alert, instrumentId: otherInstrumentId },
        field: "body.instrumentId",
    },
    {
        write: "createAlert",
        variant: "empty instrument id",
        method: "POST",
        url: `${services.broker()}/alerts`,
        status: 201,
        call: () => createAlert(createRequest),
        body: { ...alert, instrumentId: "" },
        field: "body.instrumentId",
    },
    {
        write: "updateAlertEnabled",
        variant: "other alert id",
        method: "PATCH",
        url: `${services.broker()}/alerts/${alertId}`,
        status: 200,
        call: () => updateAlertEnabled(accountId, alertId, true),
        body: { ...alert, id: otherAlertId },
        field: "body.id",
    },
    {
        write: "updateAlertEnabled",
        variant: "other account id",
        method: "PATCH",
        url: `${services.broker()}/alerts/${alertId}`,
        status: 200,
        call: () => updateAlertEnabled(accountId, alertId, true),
        body: { ...alert, accountId: otherAccountId },
        field: "body.accountId",
    },
]

// The specified status does not confirm a write the reply is not about.
it.each(otherIdentityReplies)(
    "alertWrite_replyForOtherIdentity_rejectsInvalidResponseError ($write, $variant)",
    async ({ method, url, status, call, body, field }) => {
        stubFetch({ method, url, respond: respondWith(body, status) })

        const error = await rejectionOf(call())

        expect(invalidResponseShape(error)).toEqual({
            isInvalidResponse: true,
            name: "InvalidResponseError",
            field,
            message: `Invalid response body at ${field}`,
            mentionsRequest: false,
        })
    }
)

// Ids that differ only in letter case name the same account, instrument and
// alert, so the reply is returned as the broker wrote it.
it.each<{
    write: string
    method: string
    url: string
    status: number
    body: Alert
    call: () => Promise<Alert>
}>([
    {
        write: "createAlert",
        method: "POST",
        url: `${services.broker()}/alerts`,
        status: 201,
        body: {
            ...alert,
            accountId: accountId.toUpperCase(),
            instrumentId: instrumentId.toUpperCase(),
        },
        call: async () => (await createAlert(createRequest)).alert,
    },
    {
        write: "updateAlertEnabled",
        method: "PATCH",
        url: `${services.broker()}/alerts/${alertId}`,
        status: 200,
        body: {
            ...alert,
            id: alertId.toUpperCase(),
            accountId: accountId.toUpperCase(),
        },
        call: () => updateAlertEnabled(accountId, alertId, true),
    },
])(
    "alertWrite_identityInOtherLetterCase_returnsReplyAlert ($write)",
    async ({ method, url, status, body, call }) => {
        stubFetch({ method, url, respond: respondWith(body, status) })

        const returned = await call()

        expect(returned).toEqual(body)
    }
)

/** Account and instrument ids that are not canonical GUIDs. */
const nonGuidIds: { variant: string; value: string }[] = [
    { variant: "empty", value: "" },
    { variant: "non-GUID text", value: "1" },
]

/** Each request id a reply must echo as a GUID, set to `value`. */
const guardedRequestIds: {
    request: string
    field: string
    call: (value: string) => Promise<unknown>
}[] = [
    {
        request: "listAlerts",
        field: "accountId",
        call: (value) => listAlerts(value),
    },
    {
        request: "listAlertNotifications",
        field: "accountId",
        call: (value) => listAlertNotifications(value, true),
    },
    {
        request: "createAlert",
        field: "accountId",
        call: (value) => createAlert({ ...createRequest, accountId: value }),
    },
    {
        request: "createAlert",
        field: "instrumentId",
        call: (value) => createAlert({ ...createRequest, instrumentId: value }),
    },
    {
        request: "updateAlertEnabled",
        field: "accountId",
        call: (value) => updateAlertEnabled(value, alertId, true),
    },
]

// No reply could confirm a request for an id that is not a GUID, so nothing
// is sent; the message names only the field, never the value.
it.each(
    guardedRequestIds.flatMap((request) =>
        nonGuidIds.map((id) => ({ ...request, ...id }))
    )
)(
    "alertRequest_nonGuidIdentity_rejectsBeforeFetch ($request $field, $variant)",
    async ({ field, call, value }) => {
        const fetchSpy = stubFetch()

        const error = await rejectionOf(call(value))

        expect({
            message: error instanceof Error ? error.message : undefined,
            fetched: fetchSpy.mock.calls.length,
        }).toEqual({ message: `Invalid alert request: ${field}`, fetched: 0 })
    }
)

it.each(alertBodyWrites)(
    "alertWrite_malformedJson_rejectsMalformedJsonErrorWithoutBodyText ($write)",
    async ({ method, url, status, call }) => {
        const marker = "LEAK41c7"
        stubFetch({
            method,
            url,
            respond: () =>
                Promise.resolve(
                    new Response(`<${marker} ${accountId}>`, {
                        status,
                        headers: { "Content-Type": "application/json" },
                    })
                ),
        })

        const error = await rejectionOf(call())

        const { name, message, stack } = error as Error
        const shown = `${name}\n${message}\n${stack ?? ""}`
        expect({
            isMalformedJson: error instanceof MalformedJsonError,
            leaked: [marker, accountId, alertId].filter((part) =>
                shown.includes(part)
            ),
        }).toEqual({ isMalformedJson: true, leaked: [] })
    }
)

// The returned threshold is read back out of the raw body text, so the case
// fails if it ever differs from the token the request carried.
it.each([
    { input: "1.500", sent: "1.5" },
    { input: "2.", sent: "2" },
    { input: "9999999999.99999999", sent: "9999999999.99999999" },
])("createAlert_success_returnsSentToken ($input)", async ({ input, sent }) => {
    let sentBody: unknown
    stubFetch({
        method: "POST",
        url: `${services.broker()}/alerts`,
        respond: (init) => {
            sentBody = init?.body
            return Promise.resolve(jsonResponse(alert, 201))
        },
    })
    const request: CreateAlertRequest = {
        accountId,
        type: "TARGET_PRICE",
        instrumentId,
        direction: "ABOVE",
        threshold: input,
    }

    const created = await createAlert(request)

    const bodyToken =
        typeof sentBody === "string"
            ? jsonMemberTokens(sentBody)?.get("threshold")
            : undefined
    const otherFields: unknown =
        typeof sentBody === "string"
            ? JSON.parse(sentBody, (name: string, value: unknown) =>
                  name === "threshold" ? undefined : value
              )
            : undefined
    expect({
        alert: created.alert,
        threshold: created.threshold,
        bodyToken,
        otherFields,
    }).toEqual({
        alert,
        threshold: sent,
        bodyToken: sent,
        otherFields: {
            accountId,
            type: "TARGET_PRICE",
            instrumentId,
            direction: "ABOVE",
        },
    })
})

// A typed-API caller that bypasses the form is held to the same grammar,
// digit domain and target-price rule, and nothing is sent.
it.each<{
    type: CreateAlertRequest["type"]
    input: string
    message: string
}>([
    { type: "TARGET_PRICE", input: "", message: "Enter a threshold." },
    {
        type: "TARGET_PRICE",
        input: "abc",
        message: "Threshold must be a number.",
    },
    {
        type: "TARGET_PRICE",
        input: "12345678901",
        message: "Threshold allows at most 10 integer and 8 decimal digits.",
    },
    {
        type: "TARGET_PRICE",
        input: "0.000000001",
        message: "Threshold allows at most 10 integer and 8 decimal digits.",
    },
    {
        type: "TARGET_PRICE",
        input: "0",
        message: "Target price must be greater than 0.",
    },
    {
        type: "TARGET_PRICE",
        input: "-1",
        message: "Target price must be greater than 0.",
    },
])(
    "createAlert_invalidThreshold_rejectsBeforeRequest ($type $input)",
    async ({ type, input, message }) => {
        const fetchSpy = stubFetch({
            method: "POST",
            url: `${services.broker()}/alerts`,
            respond: respondWith(alert, 201),
        })
        const request: CreateAlertRequest = {
            accountId,
            type,
            instrumentId,
            direction: "ABOVE",
            threshold: input,
        }

        const error = await rejectionOf(createAlert(request))

        expect({
            message: error instanceof Error ? error.message : undefined,
            requests: fetchSpy.mock.calls.length,
        }).toEqual({
            message: `Invalid alert threshold: ${message}`,
            requests: 0,
        })
    }
)

it.each([500, 404])("patchJson_non2xx_throwsApiError (%i)", async (status) => {
    const fetchSpy = stubFetch({
        method: "PATCH",
        url: `${services.broker()}/alerts/${alertId}`,
        respond: respondWith({ statusCode: status, message: "failed" }, status),
    })

    const error = await rejectionOf(
        patchJson(`${services.broker()}/alerts/${alertId}`, { enabled: true })
    )

    expect({
        ...apiErrorShape(error),
        methods: fetchSpy.mock.calls.map(([, init]) => init?.method),
    }).toEqual({ isApiError: true, status, methods: ["PATCH"] })
})
