import "@testing-library/jest-dom/vitest"
import {
    getPortfolioInsightsFlag,
    PortfolioInsightsFlagId,
} from "../../api/featureFlags"

// Status, validity and logging cases of the fail-closed flag read. The flag
// service's reply is untrusted, so no part of it may reach the browser log.

type Respond = (init: RequestInit | undefined) => Promise<Response>

const READ_FAILED = "[getPortfolioInsightsFlag] flag read failed"
const INVALID_RESPONSE = "[getPortfolioInsightsFlag] invalid flag response"

// Short and at the start of each body: V8 quotes only about ten characters
// around the failing position in a JSON parse error's message.
const LEAK_MARKER = "LEAK7f3a"

const enabledFlag = {
    id: PortfolioInsightsFlagId,
    enabled: true,
    name: "Portfolio insights",
    description: "Demo feature",
    isModifiable: true,
    tag: "feature",
}

function jsonResponse(body: unknown, status = 200): Response {
    return new Response(JSON.stringify(body), {
        status,
        headers: { "Content-Type": "application/json" },
    })
}

function textResponse(text: string, status = 200): Response {
    return new Response(text, {
        status,
        headers: { "Content-Type": "application/json" },
    })
}

/**
 * A 200 enabling the flag, padded with the leak marker past the read's
 * 4,096-byte limit. Its length is either declared by Content-Length or, as
 * in a chunked reply, unannounced, with the body streamed in 1,024-byte
 * chunks.
 */
function oversizedResponse(declared: boolean): Response {
    const bytes = new TextEncoder().encode(
        JSON.stringify({ ...enabledFlag, padding: LEAK_MARKER.repeat(600) })
    )
    if (declared) {
        return new Response(bytes, {
            status: 200,
            headers: {
                "Content-Type": "application/json",
                "Content-Length": String(bytes.length),
            },
        })
    }
    let offset = 0
    const body = new ReadableStream<Uint8Array>({
        pull(controller) {
            if (offset >= bytes.length) {
                controller.close()
                return
            }
            controller.enqueue(bytes.slice(offset, offset + 1024))
            offset += 1024
        },
    })
    return new Response(body, {
        status: 200,
        headers: { "Content-Type": "application/json" },
    })
}

/**
 * A 200 over the read's 4,096-byte limit whose download fails with a
 * TypeError, as fetch errors the body of a dropped connection, so cancelling
 * the body rejects with that error. With its length declared by
 * Content-Length it has failed before any read; unannounced, it fails right
 * after a first chunk that is over the limit by itself.
 */
function failedOversizedResponse(declared: boolean): Response {
    const excess = new TextEncoder().encode(LEAK_MARKER.repeat(600))
    const body = new ReadableStream<Uint8Array>(
        {
            start(controller) {
                if (declared) {
                    controller.error(new TypeError("network error"))
                }
            },
            pull(controller) {
                controller.enqueue(excess)
                controller.error(new TypeError("network error"))
            },
        },
        { highWaterMark: 0 }
    )
    return new Response(body, {
        status: 200,
        headers: declared
            ? {
                  "Content-Type": "application/json",
                  "Content-Length": String(excess.length),
              }
            : { "Content-Type": "application/json" },
    })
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

function stubFetch(respond: Respond) {
    return vi
        .spyOn(window, "fetch")
        .mockImplementation((_input, init) => respond(init))
}

function requestUrl(input: RequestInfo | URL): string {
    if (typeof input === "string") {
        return input
    }
    return input instanceof URL ? input.href : input.url
}

function respondWith(response: Response): Respond {
    return () => Promise.resolve(response)
}

function spyConsole() {
    return {
        error: vi.spyOn(console, "error").mockImplementation(() => undefined),
        warn: vi.spyOn(console, "warn").mockImplementation(() => undefined),
        info: vi.spyOn(console, "info").mockImplementation(() => undefined),
        debug: vi.spyOn(console, "debug").mockImplementation(() => undefined),
    }
}

type ConsoleSpies = ReturnType<typeof spyConsole>

/** Deep text of a logged value, including the non-enumerable error fields. */
function serialise(value: unknown): string {
    const text = JSON.stringify(value, (_key, item: unknown) =>
        item instanceof Error || item instanceof DOMException
            ? {
                  ...item,
                  name: item.name,
                  message: item.message,
                  stack: item.stack,
                  cause: item.cause,
              }
            : item
    )
    return text ?? String(value)
}

/** Every argument of each console.error, warn, info and debug call, as text. */
function loggedText(spies: ConsoleSpies): string {
    const args: unknown[] = [
        spies.error,
        spies.warn,
        spies.info,
        spies.debug,
    ].flatMap((spy): unknown[] => spy.mock.calls.flat())
    return args.map(serialise).join("\n")
}

/** A logged diagnostic with its error reduced to its name and cause flag. */
function withErrorShape(diagnostic: unknown): unknown {
    if (typeof diagnostic !== "object" || diagnostic === null) {
        return diagnostic
    }
    const { error } = diagnostic as { error?: unknown }
    return error instanceof Error || error instanceof DOMException
        ? {
              ...diagnostic,
              error: { name: error.name, hasCause: "cause" in error },
          }
        : diagnostic
}

afterEach(() => {
    vi.restoreAllMocks()
    vi.useRealTimers()
})

it.each([201, 202, 203, 206])(
    "getPortfolioInsightsFlag_non200Success_returnsFalse (%i)",
    async (status) => {
        const spies = spyConsole()
        stubFetch(respondWith(jsonResponse(enabledFlag, status)))

        const enabled = await getPortfolioInsightsFlag()

        expect({ enabled, logged: spies.error.mock.calls }).toEqual({
            enabled: false,
            logged: [
                [
                    READ_FAILED,
                    expect.objectContaining({ reason: "status", status }),
                ],
            ],
        })
    }
)

it("getPortfolioInsightsFlag_exact200Enabled_returnsTrue", async () => {
    const spies = spyConsole()
    stubFetch(respondWith(jsonResponse(enabledFlag)))

    const enabled = await getPortfolioInsightsFlag()

    expect({ enabled, errors: spies.error.mock.calls.length }).toEqual({
        enabled: true,
        errors: 0,
    })
})

it("getPortfolioInsightsFlag_exact200Disabled_returnsFalseAndLogsInfo", async () => {
    const spies = spyConsole()
    stubFetch(respondWith(jsonResponse({ ...enabledFlag, enabled: false })))

    const enabled = await getPortfolioInsightsFlag()

    expect({
        enabled,
        info: spies.info.mock.calls,
        errors: spies.error.mock.calls.length,
    }).toEqual({
        enabled: false,
        info: [["[getPortfolioInsightsFlag] flag disabled"]],
        errors: 0,
    })
})

it("getPortfolioInsightsFlag_request_usesHyphenatedFlagPath", async () => {
    spyConsole()
    const fetchSpy = stubFetch(respondWith(jsonResponse(enabledFlag)))

    await getPortfolioInsightsFlag()

    expect(fetchSpy.mock.calls.map(([input]) => requestUrl(input))).toEqual([
        `${window.location.origin}/feature-flag-service/v1/flags/portfolio-insights-enabled`,
    ])
})

// Each stub answers as the browser would for the request's fetch options: a
// redirect is followed unless refused, which rejects with a TypeError, and a
// stored reply is served unless the cache is bypassed.
it.each<{ label: string; respond: Respond }>([
    {
        label: "redirect to an enabled flag",
        respond: (init) =>
            init?.redirect === "error"
                ? Promise.reject(new TypeError("Failed to fetch"))
                : Promise.resolve(jsonResponse(enabledFlag)),
    },
    {
        label: "cached enabled flag, now disabled",
        respond: (init) =>
            Promise.resolve(
                jsonResponse(
                    init?.cache === "no-store"
                        ? { ...enabledFlag, enabled: false }
                        : enabledFlag
                )
            ),
    },
])(
    "getPortfolioInsightsFlag_redirectedOrCachedTrue_returnsFalse ($label)",
    async ({ respond }) => {
        spyConsole()
        stubFetch(respond)

        const enabled = await getPortfolioInsightsFlag()

        expect(enabled).toBe(false)
    }
)

const failures: {
    label: string
    read: () => Promise<boolean>
    message: string
    diagnostic: Record<string, unknown>
}[] = [
    {
        label: "404",
        read: () => {
            stubFetch(respondWith(jsonResponse({ error: "not found" }, 404)))
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "status",
            status: 404,
            error: { name: "ApiError", hasCause: false },
        },
    },
    {
        label: "network error",
        read: () => {
            stubFetch(() => Promise.reject(new TypeError("Failed to fetch")))
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "network",
            error: { name: "TypeError", hasCause: false },
        },
    },
    {
        label: "unrecognised error",
        read: () => {
            stubFetch(() => Promise.reject(new RangeError("unexpected")))
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "error",
            errorName: "RangeError",
            error: { name: "RangeError", hasCause: false },
        },
    },
    {
        label: "non-Error thrown value",
        read: () => {
            stubFetch(() => {
                throw "unexpected"
            })
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "error",
            errorName: "string",
            error: "unexpected",
        },
    },
    {
        label: "hung read aborted at the 2 s deadline",
        read: async () => {
            vi.useFakeTimers()
            stubFetch(hangUntilAborted)
            const pending = getPortfolioInsightsFlag()
            await vi.advanceTimersByTimeAsync(2000)
            return pending
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "timeout",
            error: { name: "AbortError", hasCause: false },
        },
    },
    {
        label: "malformed JSON on 200",
        read: () => {
            stubFetch(respondWith(textResponse("<html>not json</html>")))
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "unreadable_json",
            status: 200,
            errorName: "MalformedJsonError",
            error: { name: "MalformedJsonError", hasCause: false },
        },
    },
    {
        label: "enabled flag, then a multi-byte character cut off at the end",
        read: () => {
            const bytes = new Uint8Array([
                ...new TextEncoder().encode(JSON.stringify(enabledFlag)),
                0xe2,
                0x82,
            ])
            stubFetch(
                respondWith(
                    new Response(bytes, {
                        status: 200,
                        headers: { "Content-Type": "application/json" },
                    })
                )
            )
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "unreadable_json",
            status: 200,
            errorName: "MalformedJsonError",
            error: { name: "MalformedJsonError", hasCause: false },
        },
    },
    {
        label: "oversized reply with Content-Length",
        read: () => {
            stubFetch(respondWith(oversizedResponse(true)))
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "too_large",
            status: 200,
            errorName: "ResponseTooLargeError",
            error: { name: "ResponseTooLargeError", hasCause: false },
        },
    },
    {
        label: "oversized chunked reply",
        read: () => {
            stubFetch(respondWith(oversizedResponse(false)))
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "too_large",
            status: 200,
            errorName: "ResponseTooLargeError",
            error: { name: "ResponseTooLargeError", hasCause: false },
        },
    },
    {
        label: "oversized reply with Content-Length, download failed",
        read: () => {
            stubFetch(respondWith(failedOversizedResponse(true)))
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "too_large",
            status: 200,
            errorName: "ResponseTooLargeError",
            error: { name: "ResponseTooLargeError", hasCause: false },
        },
    },
    {
        label: "oversized chunked reply, download failed after the excess",
        read: () => {
            stubFetch(respondWith(failedOversizedResponse(false)))
            return getPortfolioInsightsFlag()
        },
        message: READ_FAILED,
        diagnostic: {
            reason: "too_large",
            status: 200,
            errorName: "ResponseTooLargeError",
            error: { name: "ResponseTooLargeError", hasCause: false },
        },
    },
    {
        label: "array body",
        read: () => {
            stubFetch(respondWith(jsonResponse([enabledFlag])))
            return getPortfolioInsightsFlag()
        },
        message: INVALID_RESPONSE,
        diagnostic: {
            reason: "invalid_response",
            status: 200,
            check: "not_object",
        },
    },
    {
        label: "another id",
        read: () => {
            stubFetch(
                respondWith(jsonResponse({ ...enabledFlag, id: "other" }))
            )
            return getPortfolioInsightsFlag()
        },
        message: INVALID_RESPONSE,
        diagnostic: {
            reason: "invalid_response",
            status: 200,
            check: "id_mismatch",
        },
    },
    {
        label: "non-boolean enabled",
        read: () => {
            stubFetch(
                respondWith(jsonResponse({ ...enabledFlag, enabled: "true" }))
            )
            return getPortfolioInsightsFlag()
        },
        message: INVALID_RESPONSE,
        diagnostic: {
            reason: "invalid_response",
            status: 200,
            check: "enabled_not_boolean",
        },
    },
]

it.each(failures)(
    "getPortfolioInsightsFlag_failure_logsFixedReason ($label)",
    async ({ read, message, diagnostic }) => {
        const spies = spyConsole()

        const enabled = await read()

        expect({
            enabled,
            logged: spies.error.mock.calls.map(
                ([logMessage, logged]: unknown[]) => [
                    logMessage,
                    withErrorShape(logged),
                ]
            ),
        }).toEqual({
            enabled: false,
            logged: [[message, expect.objectContaining(diagnostic)]],
        })
    }
)

// Only the parse boundary in http.ts raises unreadable JSON, so a SyntaxError
// thrown before the body is parsed is an unrecognised error.
it.each<{ label: string; thrown: Error }>([
    { label: "RangeError", thrown: new RangeError("unexpected") },
    {
        label: "SyntaxError before parsing",
        thrown: new SyntaxError("Unexpected request setup"),
    },
])(
    "getPortfolioInsightsFlag_unrecognisedError_logsErrorAsThrown ($label)",
    async ({ thrown }) => {
        const spies = spyConsole()
        stubFetch(() => Promise.reject(thrown))

        await getPortfolioInsightsFlag()

        const [[, diagnostic]] = spies.error.mock.calls as [string, unknown][]
        const logged = diagnostic as { reason?: string; error?: unknown }
        expect({
            reason: logged.reason,
            hasStatus: "status" in logged,
            sameError: logged.error === thrown,
        }).toEqual({ reason: "error", hasStatus: false, sameError: true })
    }
)

// The parse error's stack is set by hand, so each engine's format is covered
// on any engine; the read's parser throws it in place of its own. Blink
// rejects `Response.json()` with a message that gains a binding prefix its
// stack header lacks.
const unreadableBodies: {
    label: string
    message: string
    header: string
    frames: string
}[] = [
    {
        label: "V8 header repeating the message",
        message: `Unexpected token '<', "<${LEAK_MARKER}>" is not valid JSON`,
        header: `SyntaxError: Unexpected token '<', "<${LEAK_MARKER}>" is not valid JSON`,
        frames: "    at JSON.parse (<anonymous>)\n    at parseJSONFromBytes (undici:1:1)",
    },
    {
        label: "Blink header without the message's binding prefix",
        message: `Failed to execute 'json' on 'Response': Unexpected token '<', "<${LEAK_MARKER}>" is not valid JSON`,
        header: `SyntaxError: Unexpected token '<', "<${LEAK_MARKER}>" is not valid JSON`,
        frames: "    at getJsonWithTimeout (http://localhost/src/api/http.ts:369:37)\n    at async getPortfolioInsightsFlag (http://localhost/src/api/featureFlags/index.ts:165:16)",
    },
]

it.each(unreadableBodies)(
    "getPortfolioInsightsFlag_unreadableJson_logsParseFramesWithoutBody ($label)",
    async ({ message, header, frames }) => {
        const spies = spyConsole()
        const parseError = new SyntaxError(message)
        parseError.stack = `${header}\n${frames}`
        stubFetch(respondWith(jsonResponse(enabledFlag)))
        vi.spyOn(JSON, "parse").mockImplementationOnce(() => {
            throw parseError
        })

        await getPortfolioInsightsFlag()

        const [[, diagnostic]] = spies.error.mock.calls as [string, unknown][]
        const { error } = diagnostic as { error: Error }
        expect({
            isSyntaxError: error instanceof SyntaxError,
            name: error.name,
            message: error.message,
            stack: error.stack,
            hasCause: "cause" in error,
            leaked: loggedText(spies).includes(LEAK_MARKER),
        }).toEqual({
            isSyntaxError: true,
            name: "MalformedJsonError",
            message: "Response body is not valid JSON",
            stack: `MalformedJsonError: Response body is not valid JSON\n${frames}`,
            hasCause: false,
            leaked: false,
        })
    }
)

const callerAborts: {
    label: string
    read: (caller: AbortController) => Promise<boolean>
}[] = [
    {
        label: "aborted during the read",
        read: (caller) => {
            const pending = getPortfolioInsightsFlag(caller.signal)
            caller.abort()
            return pending
        },
    },
    {
        label: "aborted before the read",
        read: (caller) => {
            caller.abort()
            return getPortfolioInsightsFlag(caller.signal)
        },
    },
    {
        label: "aborted, then the deadline passed before handling",
        read: (caller) => {
            vi.useFakeTimers()
            const pending = getPortfolioInsightsFlag(caller.signal)
            caller.abort()
            vi.advanceTimersByTime(2000)
            return pending
        },
    },
]

it.each(callerAborts)(
    "getPortfolioInsightsFlag_callerAborted_logsDebugNotError ($label)",
    async ({ read }) => {
        const spies = spyConsole()
        stubFetch(hangUntilAborted)

        const enabled = await read(new AbortController())

        expect({
            enabled,
            debug: spies.debug.mock.calls.map(
                ([logMessage, logged]: unknown[]) => [
                    logMessage,
                    withErrorShape(logged),
                ]
            ),
            errors: spies.error.mock.calls.length,
        }).toEqual({
            enabled: false,
            debug: [
                [
                    READ_FAILED,
                    expect.objectContaining({
                        reason: "aborted",
                        error: { name: "AbortError", hasCause: false },
                    }),
                ],
            ],
            errors: 0,
        })
    }
)

// The synchronous advance lets the caller abort before the rejection is
// handled, so the caller's signal is already aborted when it is classified.
it("getPortfolioInsightsFlag_deadlineThenCallerAbort_logsTimeoutError", async () => {
    vi.useFakeTimers()
    const spies = spyConsole()
    stubFetch(hangUntilAborted)
    const caller = new AbortController()

    const pending = getPortfolioInsightsFlag(caller.signal)
    vi.advanceTimersByTime(2000)
    caller.abort()
    const enabled = await pending

    expect({
        enabled,
        errors: spies.error.mock.calls.map(
            ([logMessage, logged]: unknown[]) => [
                logMessage,
                withErrorShape(logged),
            ]
        ),
        debug: spies.debug.mock.calls.length,
    }).toEqual({
        enabled: false,
        errors: [
            [
                READ_FAILED,
                expect.objectContaining({
                    reason: "timeout",
                    error: { name: "AbortError", hasCause: false },
                }),
            ],
        ],
        debug: 0,
    })
})

// An AbortError that neither a caller signal nor the deadline raised, such as
// the browser aborting the fetch, is not a caller cancellation.
it("getPortfolioInsightsFlag_abortWithoutCallerSignal_logsTimeoutError", async () => {
    const spies = spyConsole()
    stubFetch(() => Promise.reject(new DOMException("Aborted", "AbortError")))

    const enabled = await getPortfolioInsightsFlag()

    expect({
        enabled,
        errors: spies.error.mock.calls.map(
            ([logMessage, logged]: unknown[]) => [
                logMessage,
                withErrorShape(logged),
            ]
        ),
        debug: spies.debug.mock.calls.length,
    }).toEqual({
        enabled: false,
        errors: [
            [
                READ_FAILED,
                expect.objectContaining({
                    reason: "timeout",
                    error: { name: "AbortError", hasCause: false },
                }),
            ],
        ],
        debug: 0,
    })
})

const untrustedResponses: { label: string; response: () => Response }[] = [
    {
        label: "markup body",
        response: () => textResponse(`<${LEAK_MARKER}>secret</html>`),
    },
    {
        label: "unquoted token",
        response: () => textResponse(`{"id":${LEAK_MARKER}}`),
    },
    {
        label: "truncated JSON",
        response: () => textResponse(`{"id":"${LEAK_MARKER}`),
    },
    {
        label: "id carries the marker",
        response: () => jsonResponse({ ...enabledFlag, id: LEAK_MARKER }),
    },
    {
        label: "enabled carries the marker",
        response: () => jsonResponse({ ...enabledFlag, enabled: LEAK_MARKER }),
    },
    {
        label: "array body",
        response: () => jsonResponse([LEAK_MARKER]),
    },
    {
        label: "string body",
        response: () => jsonResponse(LEAK_MARKER),
    },
    {
        label: "non-200 body",
        response: () => jsonResponse({ message: LEAK_MARKER }, 503),
    },
    {
        label: "oversized reply with Content-Length",
        response: () => oversizedResponse(true),
    },
    {
        label: "oversized chunked reply",
        response: () => oversizedResponse(false),
    },
]

it.each(untrustedResponses)(
    "getPortfolioInsightsFlag_untrustedResponse_logsNoResponseContent ($label)",
    async ({ response }) => {
        const spies = spyConsole()
        stubFetch(() => Promise.resolve(response()))

        const enabled = await getPortfolioInsightsFlag()

        expect({
            enabled,
            leaked: loggedText(spies).includes(LEAK_MARKER),
        }).toEqual({ enabled: false, leaked: false })
    }
)
