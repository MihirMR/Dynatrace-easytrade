import { AsyncLocalStorage } from "node:async_hooks"
import { IHandleWrapper } from "@demoability/loadgen-core/lib/handles"
import { createLoggerOptions } from "@demoability/loadgen-core/lib/logger"
import {
    IPageActions,
    PageSetup,
} from "@demoability/loadgen-core/lib/pageActions"
import {
    ISelector,
    XpathSelector,
} from "@demoability/loadgen-core/lib/selectors"
import {
    ClickOptions,
    Connection,
    ElementHandle,
    EvaluateFunc,
    Frame,
    HTTPRequest,
    HTTPResponse,
    Page,
    Protocol,
    Target,
} from "puppeteer"
import { Logger, createLogger } from "winston"
import { selectors } from "../selectors"
import { User } from "../user"
import { gotoPageWithNavBar } from "./common"

export const PORTFOLIO_INSIGHTS_FLAG_ID = "portfolio-insights-enabled"
export const FLAG_PATH =
    "/feature-flag-service/v1/flags/portfolio-insights-enabled"
export const ALERTS_API_PATH = "/broker-service/v1/alerts/"
export const MAX_PRESENCE_CHECKS = 20

/** `status` is the HTTP status as text, or `timeout` / `error`. */
export type OwnedAlertOutcome =
    | { kind: "not_submitted" }
    | { kind: "unconfirmed"; marker: string }
    | { kind: "deleted"; id: string; via: "ui" | "api" }
    | { kind: "absent"; id: string }
    | { kind: "left_in_place"; id: string; status: string }

const MARKER_PREFIX = "1000000."
const MARKER_RANDOM_DIGITS = 7
const UUID_PATTERN =
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const VALUE_ATTRIBUTE_PATTERN = /\svalue="([^"]*)"/

const fallbackLogger: Logger = createLogger(createLoggerOptions("visit"))

/**
 * The logger of the visit whose withVisitLogger scope is running. Each scope
 * holds its own logger across its awaits, so visits of several workers in one
 * process never log through each other's logger.
 */
const visitLogger = new AsyncLocalStorage<Logger>()

/**
 * Runs action with logger as the visit logger of the flag reads it starts, so
 * their lines carry the tags of the visit's worker logger.
 *
 * @param logger the visit's logger
 * @param action work whose flag reads log to logger
 */
export function withVisitLogger<T>(
    logger: Logger,
    action: () => Promise<T>
): Promise<T> {
    return visitLogger.run(logger, action)
}

// The flag read logs classified values only. Its message text, the one part
// the visit log format prints, carries the status, a fixed reason, and the
// error's name and its cause's code, each only when it is one of the fixed
// values below. A failed read, and a failed body cancel, also carry a redacted
// copy of the error, the one loggedError makes: its name, message and code and
// each cause's, every one kept only when it is on a fixed list, so the copy
// carries fixed values only. Their entry carries the copy in its `error`
// field, and their message ends with ` details ` and the copy's JSON, so the
// printed line shows it too; holding fixed values only, the copy is safe to
// print. The body, the parsed value, parser messages, the error object itself
// and any other name, message or code never reach the logger, because they
// can carry upstream bytes or the configured url (CWE-532). That is why these
// lines log that copy instead of the error object that
// .claude/rules/typescript.md asks for.

/** Why a 200 body is not this flag's answer, named without its content. */
type FlagDefect =
    | "invalid_json"
    | "not_object"
    | "id_mismatch"
    | "enabled_not_boolean"
    | "body_too_large"

/**
 * The most bytes a flag answer's body may carry, counted once any content
 * coding is undone. The answer is a few hundred bytes; a longer body is not
 * this flag's answer, and is cancelled instead of buffered (CWE-400).
 */
const MAX_FLAG_BODY_BYTES = 16 * 1024

/**
 * The error names a line, or a logged error copy, may carry: the built-in
 * errors, the DOMException names of an abort or a timeout, and the errors of
 * undici, Node's fetch.
 */
const KNOWN_ERROR_NAMES: ReadonlySet<string> = new Set([
    "AbortError",
    "TimeoutError",
    "TypeError",
    "SyntaxError",
    "RangeError",
    "Error",
    "DOMException",
    "SocketError",
    "ConnectTimeoutError",
    "HeadersTimeoutError",
    "BodyTimeoutError",
    "RequestAbortedError",
    "ClientDestroyedError",
    "ClientClosedError",
    "UndiciError",
    "InformationalError",
])

/**
 * The cause codes a line, and the codes a logged error copy, may carry:
 * network system codes and undici's.
 */
const KNOWN_CAUSE_CODES: ReadonlySet<string> = new Set([
    "ECONNREFUSED",
    "ECONNRESET",
    "ECONNABORTED",
    "ENOTFOUND",
    "EAI_AGAIN",
    "ETIMEDOUT",
    "EHOSTUNREACH",
    "ENETUNREACH",
    "EPIPE",
    "EPROTO",
    "UND_ERR_SOCKET",
    "UND_ERR_CONNECT_TIMEOUT",
    "UND_ERR_HEADERS_TIMEOUT",
    "UND_ERR_BODY_TIMEOUT",
    "UND_ERR_CLOSED",
    "UND_ERR_DESTROYED",
    "UND_ERR_ABORTED",
])

/**
 * The error messages a logged error copy may keep as they are: those of
 * Node's fetch and undici, and of an abort or a timeout. None of them quotes
 * an address, a url or a body.
 */
const KNOWN_ERROR_MESSAGES: ReadonlySet<string> = new Set([
    "fetch failed",
    "terminated",
    "other side closed",
    "socket hang up",
    "This operation was aborted",
    "The operation was aborted",
    "The operation was aborted due to timeout",
    "Connect Timeout Error",
    "Headers Timeout Error",
    "Body Timeout Error",
    "Request aborted",
    "The client is destroyed",
    "The client is closed",
])

/**
 * The system calls of a Node system error whose message a logged error copy
 * shortens to the call and its code, such as `connect ECONNREFUSED` of
 * `connect ECONNREFUSED 127.0.0.1:9`: the address after them names the
 * configured host, so it is left out.
 */
const KNOWN_SYSCALLS: ReadonlySet<string> = new Set([
    "connect",
    "getaddrinfo",
    "read",
    "write",
])

/** What a logged error copy carries in place of any other message. */
const REDACTED_MESSAGE = "[redacted]"

/**
 * How many causes deep a logged error copy follows the error's cause chain,
 * so a cyclic chain ends.
 */
const MAX_LOGGED_CAUSES = 3

/** The plain copy of an error that loggedError makes, safe to log whole. */
type LoggedError = {
    name: string
    message?: string
    code?: string
    cause?: LoggedError
}

/**
 * The `enabled` state a 200 body carries, or the class of its first defect.
 * The parser's message is dropped, because it quotes the body.
 */
function readFlagState(text: string): boolean | FlagDefect {
    let value: unknown
    try {
        value = JSON.parse(text)
    } catch {
        return "invalid_json"
    }
    if (typeof value !== "object" || value === null || Array.isArray(value)) {
        return "not_object"
    }
    if (!("id" in value) || value.id !== PORTFOLIO_INSIGHTS_FLAG_ID) {
        return "id_mismatch"
    }
    if (!("enabled" in value) || typeof value.enabled !== "boolean") {
        return "enabled_not_boolean"
    }
    return value.enabled
}

/**
 * The value of property key of value, or undefined when value is not an
 * object or reading the property throws, as a getter or a proxy trap can:
 * classifying an error must never throw out of the catch block that logs it.
 */
function readProperty(value: unknown, key: string): unknown {
    if (typeof value !== "object" || value === null) {
        return undefined
    }
    try {
        return Reflect.get(value, key)
    } catch {
        return undefined
    }
}

/** value when it is one of known, otherwise undefined. */
function knownValue(
    value: unknown,
    known: ReadonlySet<string>
): string | undefined {
    return typeof value === "string" && known.has(value) ? value : undefined
}

/** The error's name when it is a known error name, otherwise `unknown`. */
export function errorName(error: unknown): string {
    return (
        knownValue(readProperty(error, "name"), KNOWN_ERROR_NAMES) ?? "unknown"
    )
}

/**
 * The code of the error's cause when it is a known code, such as
 * `ECONNREFUSED`, otherwise undefined.
 */
function causeCode(error: unknown): string | undefined {
    return knownValue(
        readProperty(readProperty(error, "cause"), "code"),
        KNOWN_CAUSE_CODES
    )
}

/** Why the read failed: its deadline, or the transport error's identity. */
function unreadableReason(error: unknown, timedOut: boolean): string {
    if (timedOut) {
        return "reason [timeout]"
    }
    const code = causeCode(error)
    const cause = code === undefined ? "" : ` cause [${code}]`
    return `reason [transport] error [${errorName(error)}]${cause}`
}

/**
 * A plain copy of error that is safe to log whole: its name as errorName
 * reads it; its message as loggedMessage keeps it, left out when it has no
 * message text; its code when it is one of KNOWN_CAUSE_CODES, otherwise left
 * out; and the same copy of its cause, followed at most causesLeft causes
 * deep. A property whose read throws is read as absent, so the copy never
 * throws out of the catch block that logs it.
 *
 * @param error the caught value, an error object or anything else thrown
 * @param causesLeft how many causes deep the copy still follows
 */
function loggedError(
    error: unknown,
    causesLeft = MAX_LOGGED_CAUSES
): LoggedError {
    const copy: LoggedError = { name: errorName(error) }
    const code = knownValue(readProperty(error, "code"), KNOWN_CAUSE_CODES)
    const message = loggedMessage(error, code)
    if (message !== undefined) {
        copy.message = message
    }
    if (code !== undefined) {
        copy.code = code
    }
    const cause = readProperty(error, "cause")
    if (cause !== undefined && causesLeft > 0) {
        copy.cause = loggedError(cause, causesLeft - 1)
    }
    return copy
}

/**
 * The message of error as its logged copy carries it: unchanged when it is
 * one of KNOWN_ERROR_MESSAGES; only `<syscall> <code>` when it starts with
 * them, for a Node system error whose syscall is one of KNOWN_SYSCALLS and
 * whose code is known; `[redacted]` for any other text; undefined when error
 * has no message text.
 *
 * @param error the error whose message is copied
 * @param code the error's code, when it is one of KNOWN_CAUSE_CODES
 */
function loggedMessage(
    error: unknown,
    code: string | undefined
): string | undefined {
    const message = readProperty(error, "message")
    if (typeof message !== "string") {
        return undefined
    }
    if (KNOWN_ERROR_MESSAGES.has(message)) {
        return message
    }
    const syscall = knownValue(readProperty(error, "syscall"), KNOWN_SYSCALLS)
    if (syscall !== undefined && code !== undefined) {
        const callAndCode = `${syscall} ${code}`
        if (message === callAndCode || message.startsWith(`${callAndCode} `)) {
            return callAndCode
        }
    }
    return REDACTED_MESSAGE
}

/**
 * Cancels a response body that a status-only outcome leaves unread, so its
 * connection is released instead of staying busy until the server finishes
 * sending. Callers run it while their request deadline is still armed: the
 * cancel starts at once, and is waited for only until signal, that deadline,
 * aborts, so a cancel that never settles cannot hold the caller past it. A
 * failed cancel does not change the outcome the status decided; it is logged
 * at debug by the error's name, followed by ` details ` and the JSON of the
 * error's loggedError copy, which the entry also carries as its `error`
 * field, also when it fails after the wait has ended. The copy holds fixed
 * values only, so printing it is safe.
 *
 * @param response the response whose body is not read
 * @param signal the abort signal of the request's deadline
 * @param logger
 * @param subject the request, as the debug line names it
 */
async function releaseBody(
    response: Response,
    signal: AbortSignal,
    logger: Logger,
    subject: string
): Promise<void> {
    if (response.body === null) {
        return
    }
    await awaitCancel(response.body.cancel(), signal, logger, subject)
}

/**
 * Waits for a body cancel that has already started, but only until signal
 * aborts, as releaseBody describes; a failed cancel is logged at debug by the
 * error's name, followed by ` details ` and the JSON of the error's
 * loggedError copy, which the entry also carries as its `error` field, also
 * when it fails after the wait has ended. The copy holds fixed values only,
 * so printing it is safe.
 *
 * @param cancel the started cancel
 * @param signal the abort signal of the request's deadline
 * @param logger
 * @param subject the request, as the debug line names it
 */
async function awaitCancel(
    cancel: Promise<void>,
    signal: AbortSignal,
    logger: Logger,
    subject: string
): Promise<void> {
    // Handled from the start, so a cancel that fails once the wait has ended
    // is still logged instead of left an unhandled rejection.
    const cancelled = cancel.catch((error: unknown) => {
        const copy = loggedError(error)
        logger.debug(
            `${subject} response body not cancelled: error [${errorName(error)}] details ${JSON.stringify(copy)}`,
            { error: copy }
        )
    })
    await untilSettledOrAborted(cancelled, signal)
}

/**
 * The body of response as text, decoded as response.text() decodes it, or
 * undefined once more than maxBytes have arrived: the stream is then
 * cancelled, so an oversized body is never buffered whole. The cancel is
 * waited for as awaitCancel waits, only until signal, the request's deadline,
 * aborts. A missing body reads as empty text, and a failed read propagates.
 *
 * @param response the response whose body is read
 * @param maxBytes the most body bytes accepted, counted as they arrive, once
 *     any content coding is undone
 * @param signal the abort signal of the request's deadline
 * @param logger
 * @param subject the request, as the debug line of a failed cancel names it
 */
async function readBoundedText(
    response: Response,
    maxBytes: number,
    signal: AbortSignal,
    logger: Logger,
    subject: string
): Promise<string | undefined> {
    if (response.body === null) {
        return ""
    }
    const reader = response.body.getReader()
    const chunks: Uint8Array[] = []
    let size = 0
    let chunk = await reader.read()
    while (!chunk.done) {
        size += chunk.value.byteLength
        if (size > maxBytes) {
            // The reader holds the stream's lock, so it is the one to cancel.
            await awaitCancel(reader.cancel(), signal, logger, subject)
            return undefined
        }
        chunks.push(chunk.value)
        chunk = await reader.read()
    }
    // Decoded once, so a character split across chunks is read whole. As in
    // response.text(), the decoder is UTF-8, drops a leading byte order mark
    // and replaces invalid sequences.
    return new TextDecoder().decode(Buffer.concat(chunks))
}

/**
 * Waits for work, but only until signal aborts if that comes first; a signal
 * already aborted ends the wait at once. The abort listener is removed as the
 * wait ends.
 */
async function untilSettledOrAborted(
    work: Promise<void>,
    signal: AbortSignal
): Promise<void> {
    if (signal.aborted) {
        return
    }
    let onAbort: () => void = () => undefined
    const aborted = new Promise<void>((resolve) => {
        onAbort = () => resolve()
    })
    signal.addEventListener("abort", onAbort, { once: true })
    try {
        await Promise.race([work, aborted])
    } finally {
        signal.removeEventListener("abort", onAbort)
    }
}

/**
 * Reads the portfolio-insights-enabled flag once, fresh and fail-closed: only
 * a 200 whose body carries this flag's id and a boolean `enabled` counts as an
 * answer.
 *
 * A redirect is never followed: its 3xx reads as disabled like any other
 * non-200, so no other endpoint's answer can count as this flag's. A 200 body
 * is read only up to MAX_FLAG_BODY_BYTES; a longer one reads as invalid, with
 * reason `body_too_large`.
 *
 * The feature defines an unreachable flag service as disabled, so every other
 * outcome, the deadline abort included, is logged with its reason and read as
 * false instead of propagated: the documented exception for flag reads to
 * .claude/rules/typescript.md. A read that fails, by its deadline or its
 * transport, is logged with a redacted diagnostic, the error's loggedError
 * copy, rather than the error object, which can carry the configured url.
 *
 * The lines go to the logger of the withVisitLogger scope the read is started
 * in; outside any scope, to a standalone logger.
 *
 * @param url EasyTrade base url
 * @param fetchFn fetch implementation
 * @param timeoutMs abort deadline of the whole read, 2000 ms by default
 */
export async function isPortfolioInsightsEnabled(
    url: URL,
    fetchFn: typeof fetch = fetch,
    timeoutMs = 2000
): Promise<boolean> {
    // Taken before the first await, from the scope this read was started in.
    const logger = visitLogger.getStore() ?? fallbackLogger
    const controller = new AbortController()
    // Armed before the first await, through the global setTimeout looked up at
    // call time, so a mocked clock drives the deadline.
    const deadline = setTimeout(() => controller.abort(), timeoutMs)
    try {
        const response = await fetchFn(new URL(FLAG_PATH, url), {
            method: "GET",
            signal: controller.signal,
            headers: { accept: "application/json" },
            redirect: "manual",
        })
        if (response.status !== 200) {
            await releaseBody(
                response,
                controller.signal,
                logger,
                "Flag [portfolio-insights-enabled]"
            )
            logger.warn(
                `Flag [portfolio-insights-enabled] read returned status [${response.status}], treating as disabled`
            )
            return false
        }
        const text = await readBoundedText(
            response,
            MAX_FLAG_BODY_BYTES,
            controller.signal,
            logger,
            "Flag [portfolio-insights-enabled]"
        )
        const state =
            text === undefined ? "body_too_large" : readFlagState(text)
        if (typeof state !== "boolean") {
            logger.warn(
                `Flag [portfolio-insights-enabled] response invalid, treating as disabled: reason [${state}] status [${response.status}]`
            )
            return false
        }
        if (!state) {
            logger.debug("Flag [portfolio-insights-enabled] is disabled")
        }
        return state
    } catch (error) {
        const copy = loggedError(error)
        logger.warn(
            `Flag [portfolio-insights-enabled] unreadable, treating as disabled: ${unreadableReason(error, controller.signal.aborted)} details ${JSON.stringify(copy)}`,
            { error: copy }
        )
        return false
    } finally {
        clearTimeout(deadline)
    }
}

/**
 * What BoundedPageActions.enterCredential throws when it writes nothing. It
 * names no part of either origin: the configured URL can carry a secret, and
 * the document's origin is untrusted.
 */
export const DOCUMENT_ORIGIN_UNVERIFIED =
    "Browser document not verified at the configured EasyTrade origin; credentials not entered"

/**
 * Assumes starting point on login screen.
 * End point on user Dashboard
 *
 * The steps and selectors of helpers/login.ts, except for how the two fields
 * are filled. Neither credential passes through a loadgen-core page action:
 * PageActions.inputHandle logs the value it types, and clearInput the value it
 * clears, at debug level. And the browser follows HTTP and script redirects,
 * so a credential must reach only a document at the url's origin. Each field
 * is therefore filled by BoundedPageActions.enterCredential, which checks the
 * field's document and writes the credential in one synchronous step in the
 * page, so no navigation or focus change can come between the check and the
 * write. A field in a document anywhere else gets nothing written, and the
 * login throws DOCUMENT_ORIGIN_UNVERIFIED before any later step: a refusal at
 * the username leaves the password field unwritten. holdPageToOrigin, which
 * the visit's setup installs, keeps the page's requests at the url's origin,
 * and each field is written only while that hold still holds: right before
 * each write, enterCredential refuses a page whose hold broke, or was never
 * installed, and the login throws PAGE_NOT_HELD_TO_ORIGIN, the same way
 * before any later step. A hold that breaks once they are written closes the
 * page's browser context, so the login, or the visit step after it, fails.
 * The hold does not confine a WebSocket handshake, a speculation-rules
 * prefetch or prerender, a service worker's own requests, WebRTC traffic or a
 * DNS lookup (see holdPageToOrigin).
 *
 * @param pageActions the visit's bounded page actions; their deadline also
 * bounds the login button's navigation
 * @param user
 * @param url EasyTrade base url, whose origin the login document must be at
 */
export async function loginWithoutLoggingPassword(
    pageActions: BoundedPageActions,
    user: User,
    url: URL
): Promise<void> {
    const username = await pageActions.getHandle(selectors.loginPage_username)
    await pageActions.enterCredential(username, user.username, url.origin)
    await pageActions.shortDelay()
    const password = await pageActions.getHandle(selectors.loginPage_password)
    await pageActions.enterCredential(password, user.password, url.origin)
    await pageActions.shortDelay()
    await pageActions.navigate(selectors.loginPage_loginButton)
}

/**
 * What the visit throws when its page cannot be, or is not, held to the
 * configured origin. It names no part of either origin: the configured URL
 * can carry a secret.
 */
export const PAGE_NOT_HELD_TO_ORIGIN =
    "Browser page not held to the configured EasyTrade origin; portfolio insights visit not run"

/** The only form of method a blocked request is logged by. */
const LOGGED_METHOD_PATTERN = /^[A-Z]{1,16}$/
/** The only form of resource type a blocked request is logged by. */
const LOGGED_RESOURCE_TYPE_PATTERN = /^[a-z]{1,32}$/

/** The origin each page holdPageToOrigin holds is held to, while it is open. */
const heldPages = new WeakMap<Page, string>()

/**
 * The pages whose hold broke. None counts as held again for the rest of its
 * life, so requirePageHeldToOrigin refuses each of them from the break on.
 */
const brokenPages = new WeakSet<Page>()

/**
 * The kinds of target the hold closes when one appears in the held page's
 * browser context: a tab, the page in it, or a shared worker. Each sends its
 * requests outside the held page's interception.
 */
const CLOSED_TARGET_TYPES: ReadonlySet<string> = new Set([
    "tab",
    "page",
    "shared_worker",
])

/** Whether origin is the serialised origin of an http or https URL. */
function isHttpOrigin(origin: string): boolean {
    try {
        const url = new URL(origin)
        return (
            (url.protocol === "http:" || url.protocol === "https:") &&
            url.origin === origin
        )
    } catch {
        return false
    }
}

/**
 * Whether a page held to origin may send a request for url: one for origin,
 * or for a data: URL, which never leaves the browser.
 */
function isRequestOnOrigin(url: string, origin: string): boolean {
    if (url.startsWith("data:")) {
        return true
    }
    try {
        return new URL(url).origin === origin
    } catch {
        return false
    }
}

/** A blocked request, by its method and resource type only. */
function describeBlockedRequest(request: HTTPRequest): string {
    const method = request.method()
    const type = request.resourceType()
    const methodText = LOGGED_METHOD_PATTERN.test(method)
        ? method
        : "non-standard"
    const typeText = LOGGED_RESOURCE_TYPE_PATTERN.test(type) ? type : "other"
    return `[${methodText}] [${typeText}]`
}

/**
 * The connection to the browser that page's session runs on, and the id of
 * page's own target. Throws, with nothing left attached, when either cannot
 * be read.
 */
async function readOwnTarget(
    page: Page,
    logger: Logger
): Promise<{ connection: Connection; targetId: string }> {
    const session = await page.createCDPSession()
    try {
        const connection = session.connection()
        if (connection === undefined) {
            throw new Error(PAGE_NOT_HELD_TO_ORIGIN)
        }
        const { targetInfo } = await session.send("Target.getTargetInfo")
        return { connection, targetId: targetInfo.targetId }
    } finally {
        await session.detach().catch((error: unknown) => {
            logger.debug(
                `Page session not detached: error [${errorName(error)}]`,
                { error }
            )
        })
    }
}

/**
 * Holds page to origin, the configured EasyTrade origin, for the rest of its
 * life, so the credentials the visit types into it reach no other site
 * through its requests. Request interception, which covers the page's frames
 * and dedicated workers, continues each request for origin, or for a data:
 * URL, and aborts any other, logged at warn by its method and resource type
 * only, never its URL: once a credential is typed, the page can put it into
 * any part of an address. Service workers are bypassed, so none answers a
 * request in the page's stead. A tab, page or shared worker that appears in
 * the page's browser context, which the visit has to itself, is closed, since
 * its requests pass outside this interception: one created later as soon as
 * the browser reports it, while it still waits for Puppeteer to let it run,
 * and a page already open.
 *
 * The hold fails closed. It breaks, once per page, when a request off the
 * origin may have escaped its abort, because the abort rejected or threw or
 * the listener threw for that request, and when a tab, page or shared worker
 * beside the page may still run, because its close, of one reported later or
 * of a page already open, rejected or threw. The page then stops counting as
 * held, so requirePageHeldToOrigin and BoundedPageActions.enterCredential
 * refuse it from then on. Its browser context, which the visit has to itself,
 * is closed, so every target in it stops and the visit's next page action
 * fails; a close that fails is logged at debug with its error. And one warn
 * line, `Portfolio insights page hold broken; closing its browser context`,
 * carries the error, naming no URL or origin. A continue that fails, for a
 * request at the origin or for a data: URL, does not break the hold: the
 * request it leaves paused, or whose page is going away, sends nothing
 * elsewhere, so the failure is only logged at debug. No listener throws, since
 * an error thrown in one would break Puppeteer's dispatch.
 *
 * Request interception never sees a WebSocket handshake, a speculation-rules
 * prefetch or prerender, a service worker's own requests, WebRTC traffic or a
 * DNS lookup, so the hold cannot confine those: only a proxy set where the
 * browser or its context is created can.
 *
 * Throws when it cannot be installed, leaving interception off and no
 * listener behind, so the visit fails before any navigation. A page in the
 * browser's default context cannot be held: its targets cannot be told from
 * those of other visits.
 *
 * @param page the visit's page
 * @param origin the configured EasyTrade origin, as URL.origin serialises it
 * @param logger the visit's logger
 */
export async function holdPageToOrigin(
    page: Page,
    origin: string,
    logger: Logger
): Promise<void> {
    if (!isHttpOrigin(origin)) {
        throw new Error(PAGE_NOT_HELD_TO_ORIGIN)
    }
    const context = page.browserContext()
    const contextId = context.id
    if (contextId === undefined) {
        throw new Error(PAGE_NOT_HELD_TO_ORIGIN)
    }
    const { connection, targetId: ownTargetId } = await readOwnTarget(
        page,
        logger
    )
    // Started, not awaited: the break runs inside Puppeteer's dispatch.
    const closeContext = (): void => {
        let closing: Promise<void>
        try {
            closing = context.close()
        } catch (error) {
            closing = Promise.reject(error)
        }
        closing.catch((error: unknown) => {
            logger.debug(
                `Browser context of a broken portfolio insights page hold not closed: error [${errorName(error)}]`,
                { error }
            )
        })
    }
    // Once per page: the context is closed before the line is written, so a
    // logger that throws cannot leave it open.
    const breakHold = (error: unknown): void => {
        if (brokenPages.has(page)) {
            return
        }
        brokenPages.add(page)
        heldPages.delete(page)
        closeContext()
        logger.warn(
            "Portfolio insights page hold broken; closing its browser context",
            { error }
        )
    }
    const closeOtherTarget = ({
        targetInfo,
    }: Protocol.Target.TargetCreatedEvent): void => {
        try {
            if (
                targetInfo.browserContextId !== contextId ||
                targetInfo.targetId === ownTargetId ||
                !CLOSED_TARGET_TYPES.has(targetInfo.type)
            ) {
                return
            }
            logger.warn(
                `Closing a [${targetInfo.type}] target opened beside the portfolio insights page`
            )
            connection
                .send("Target.closeTarget", { targetId: targetInfo.targetId })
                .catch(breakHold)
        } catch (error) {
            // An error thrown here would break Puppeteer's message dispatch,
            // and the target it reports may be left running.
            breakHold(error)
        }
    }
    const resolutionFailed = (error: unknown): void => {
        logger.debug(
            `Intercepted request not resolved: error [${errorName(error)}]`,
            { error }
        )
    }
    const onRequest = (request: HTTPRequest): void => {
        let offOrigin = false
        try {
            if (request.isInterceptResolutionHandled()) {
                return
            }
            if (isRequestOnOrigin(request.url(), origin)) {
                request.continue().catch(resolutionFailed)
                return
            }
            offOrigin = true
            request.abort("blockedbyclient").catch(breakHold)
            logger.warn(
                `Blocked ${describeBlockedRequest(request)} request off the EasyTrade origin`
            )
        } catch (error) {
            // An error thrown here would break Puppeteer's event dispatch. A
            // request off the origin may then be left unaborted, so it breaks
            // the hold; any other is left paused, so it sends nothing.
            if (offOrigin) {
                breakHold(error)
            } else {
                resolutionFailed(error)
            }
        }
    }
    const closeOpenPage = (target: Target): void => {
        try {
            if (target === page.target() || target.type() !== "page") {
                return
            }
            logger.warn(
                "Closing a [page] target opened beside the portfolio insights page"
            )
            target
                .page()
                .then((other) => {
                    if (other === null) {
                        throw new Error(
                            "Page target opened beside the portfolio insights page has no page to close"
                        )
                    }
                    return other.close()
                })
                .catch(breakHold)
        } catch (error) {
            breakHold(error)
        }
    }
    const release = (): void => {
        heldPages.delete(page)
        page.off("request", onRequest)
        connection.off("Target.targetCreated", closeOtherTarget)
    }
    // The listeners come first: once interception is on, every request
    // waits for one. The browser reports a new target before Puppeteer lets
    // it run, so the other closes it before its first request.
    page.on("request", onRequest)
    connection.on("Target.targetCreated", closeOtherTarget)
    page.once("close", release)
    try {
        await page.setBypassServiceWorker(true)
        await page.setRequestInterception(true)
    } catch (error) {
        // Interception may be on: turning it off releases what it paused
        // before the listener that resolves it goes.
        try {
            await page.setRequestInterception(false)
        } catch (cleanupError) {
            logger.debug(
                `Request interception not turned off after a failed hold: error [${errorName(cleanupError)}]`,
                { error: cleanupError }
            )
        }
        page.off("close", release)
        release()
        throw error
    }
    for (const target of context.targets()) {
        closeOpenPage(target)
    }
    heldPages.set(page, origin)
}

/**
 * Throws PAGE_NOT_HELD_TO_ORIGIN unless holdPageToOrigin holds page, still
 * open, to origin, and that page's hold has never broken.
 *
 * @param page the visit's page
 * @param origin the configured EasyTrade origin
 */
export function requirePageHeldToOrigin(page: Page, origin: string): void {
    if (
        page.isClosed() ||
        brokenPages.has(page) ||
        heldPages.get(page) !== origin
    ) {
        throw new Error(PAGE_NOT_HELD_TO_ORIGIN)
    }
}

/**
 * Assumes user is logged in on any protected page.
 * Endpoint Portfolio Insights page (/insights).
 *
 * @param pageActions
 */
export async function gotoPortfolioInsightsPage(
    pageActions: IPageActions
): Promise<void> {
    await gotoPageWithNavBar(
        pageActions,
        selectors.navigation_portfolioInsightsPage
    )
}

/**
 * Whether the Portfolio Insights feature is verifiably gone from the page's
 * UI: the navigation every protected page shows is rendered, its home link
 * present, without the Portfolio Insights link. This classifies the rendered
 * navigation only and does not establish why the link is gone: the frontend
 * hides it while the flag is off, while its own flag read is pending or after
 * one failed, and once a 403 has shut the feature down.
 *
 * Both facts come from one DOM query, featureLossPresence, whose single XPath
 * evaluation reads them from one state of the document. Two lookups could
 * each read a different page, the home link on the protected page and then
 * no Portfolio Insights link on an error page that replaced it, and combine
 * into a loss that neither page shows.
 *
 * Any other answer verifies no loss: either the link is still there, or the
 * page shows no navigation, as an error page that replaced the layout, the
 * login page or a page still loading. It answers false, so the caller
 * rethrows the error of its own page step. The flag itself is not read again,
 * because the visit reads it once, at its start.
 *
 * The query reads the DOM through DomPresenceSelector, which lets browser
 * failures through; the stock check would read any of them, a closed target
 * included, as absence. A failed query verifies no loss either: it is logged
 * at debug, the message naming only the error's name and the entry carrying
 * the error object, and answers false.
 *
 * @param pageActions
 * @param logger
 */
async function isFeatureLost(
    pageActions: IPageActions,
    logger: Logger
): Promise<boolean> {
    try {
        return await pageActions.isSelectorPresent(featureLossPresence)
    } catch (error) {
        logger.debug(
            `Portfolio insights feature check failed, loss not verified: error [${errorName(error)}]`,
            { error }
        )
        return false
    }
}

/**
 * Assumes user is logged in on any protected page.
 * Endpoint Portfolio Insights page, or the page the frontend left for once
 * the feature was lost.
 *
 * Opens the page through gotoPortfolioInsightsPage, then runs
 * createAndDeleteOwnedAlert. Before the navigation, the page's document must
 * be at url's origin, as the Puppeteer page that setupPage hands over reports
 * its URL; otherwise it throws ALERT_DOCUMENT_OFF_ORIGIN and navigates
 * nothing, and CREATE_RESPONSES_UNWATCHED when setupPage hands over no page.
 *
 * A navigation that fails while the page is still at url's origin and the
 * feature is verifiably lost (see isFeatureLost), the navigation still shown
 * without the Portfolio Insights link, ends with nothing submitted. Any other
 * navigation error propagates unchanged: also when the page shows no
 * navigation at all, when the loss check fails, and when the page has left
 * url's origin, whose document proves nothing about the feature.
 *
 * @param pageActions
 * @param url EasyTrade base url
 * @param logger
 * @param options the test seams of createAndDeleteOwnedAlert
 */
export async function openPageAndRunOwnedAlert(
    pageActions: IPageActions,
    url: URL,
    logger: Logger,
    options?: Parameters<typeof createAndDeleteOwnedAlert>[3]
): Promise<OwnedAlertOutcome> {
    const page = await pageOf(pageActions)
    if (!isAtOrigin(page.url(), url.origin)) {
        throw new DocumentOffOriginError()
    }
    try {
        await gotoPortfolioInsightsPage(pageActions)
    } catch (error) {
        if (
            !isAtOrigin(page.url(), url.origin) ||
            !(await isFeatureLost(pageActions, logger))
        ) {
            throw error
        }
        logger.warn("Portfolio insights page unavailable, no alert created", {
            error,
        })
        return { kind: "not_submitted" }
    }
    return await createAndDeleteOwnedAlert(pageActions, url, logger, options)
}

/**
 * The error a visit fails with when its owned alert did not end clean, or
 * undefined when it did. Clean means the create was confirmed and the alert
 * deleted, through the UI or the API, or found already absent.
 *
 * @param outcome the outcome of createAndDeleteOwnedAlert
 */
export function ownedAlertFailure(
    outcome: OwnedAlertOutcome
): Error | undefined {
    switch (outcome.kind) {
        case "deleted":
        case "absent":
            return undefined
        case "not_submitted":
            return new Error(
                "Owned alert outcome [not_submitted]: no alert was submitted"
            )
        case "unconfirmed":
            return new Error(
                `Owned alert outcome [unconfirmed]: create of threshold [${outcome.marker}] not confirmed`
            )
        case "left_in_place":
            return new Error(
                `Owned alert outcome [left_in_place]: alert [${outcome.id}] not deleted, status [${outcome.status}]`
            )
    }
}

/**
 * Deadline of each element action of BoundedPageActions, shared by every
 * stage the action runs: the focus, the viewport checks and the pauses
 * between them, the clickable point, the dispatch and a navigate's wait for
 * its navigation. Stages that each finish in time can together exhaust it.
 * It equals Puppeteer's 30 s default wait, which already bounds getHandle and
 * the navigation individually; a selector form's getHandle runs before the
 * deadline starts.
 */
export const PAGE_ACTION_TIMEOUT_MS = 30_000

/** The longest delay setTimeout honours; it fires a longer one at once. */
const MAX_TIMER_DELAY_MS = 2_147_483_647

/** How often a viewport wait checks intersection, as loadgen-core's does. */
const VIEWPORT_POLL_MS = 500

/** The stages of one BoundedPageActions element action, under its deadline. */
type ActionStages = {
    /**
     * Waits for one stage of the action; when the deadline passes first, it
     * rejects with the action's TimeoutError instead.
     */
    within<T>(stage: Promise<T>): Promise<T>
    /** Waits ms within the deadline; its timer ends with the action. */
    pause(ms: number): Promise<void>
    /**
     * Throws the action's TimeoutError once the deadline has passed. It is
     * synchronous, so a dispatch started right after it, in the same run,
     * cannot start once the deadline has passed.
     */
    gate(): void
    /** Whether error is the action's TimeoutError. */
    isTimeout(error: unknown): boolean
}

/**
 * Runs in the page, as one synchronous step: sets the value of element
 * through the value setter of its prototype chain, then dispatches bubbling
 * input and change events, as typing does. React's controlled inputs see the
 * change, which an assignment to the element's own value property, tracked by
 * React, would hide from them. The value is never returned.
 *
 * When origin is not null, it first requires element to be connected to the
 * document of the frame it runs in and that document to be at origin, and
 * otherwise writes nothing and answers false. The origin is read from the
 * global document: Window.document, Document.location and every member of
 * Location are unforgeable, so no script of the page can change the answer,
 * as it could through a prototype getter such as ownerDocument.
 *
 * Puppeteer sends this function's source to the page, so it uses nothing
 * outside itself but the page's own globals.
 *
 * @param element the field
 * @param text the value the field ends with
 * @param origin the origin the field's document must be at, or null
 * @returns whether the value was written
 */
function writeValueInPage(
    element: Element,
    text: string,
    origin: string | null
): boolean {
    if (
        origin !== null &&
        !(
            element.isConnected &&
            element.ownerDocument === document &&
            document.location.origin === origin
        )
    ) {
        return false
    }
    let prototype: object | null = Object.getPrototypeOf(element)
    let setter: ((value: string) => void) | undefined
    while (prototype !== null && setter === undefined) {
        setter = Object.getOwnPropertyDescriptor(prototype, "value")?.set
        prototype = Object.getPrototypeOf(prototype)
    }
    if (setter === undefined) {
        throw new Error("Element has no value to write")
    }
    setter.call(element, text)
    element.dispatchEvent(new Event("input", { bubbles: true }))
    element.dispatchEvent(new Event("change", { bubbles: true }))
    return true
}

/**
 * Page actions whose element actions end at a deadline and dispatch nothing
 * after it. Before it clicks, types into, selects in or navigates through an
 * element, loadgen-core's PageActions polls until the element intersects the
 * viewport, with no deadline of its own, so a control that is present but
 * never intersects would hold the visit, and the cleanup after it, forever.
 * And a Puppeteer action that is merely abandoned still goes on to click,
 * select or type once its pending step answers, its element disposed or not.
 *
 * So each click, input, selectOption and navigate, in its selector and its
 * handle form, each scrollIntoView and each enterCredential runs its own
 * stages on the Puppeteer element, under one deadline per action. A selector
 * form first acquires the handle through the wrapped getHandle, which
 * Puppeteer's visible wait already bounds. Then comes loadgen-core's viewport
 * wait, which focuses the element and checks every 500 ms until it intersects
 * the viewport, and for a click the element's clickable point. Every stage is
 * raced against the deadline, and the dispatch, the mouse click, the option
 * selection or the one write of the value, starts in the same synchronous run
 * as a check of the deadline, so none is dispatched once the deadline has
 * passed. A navigate starts its navigation wait before its click, as
 * loadgen-core's does, and waits for the navigation within the same deadline.
 *
 * At the deadline the action fails with an error named TimeoutError whose
 * message names the action and the element, never the value written or
 * selected, and how the stage it abandoned ends is logged at debug. When an
 * action fails, at its deadline or otherwise, its element handle is disposed.
 * Every other member delegates unchanged.
 */
export class BoundedPageActions implements IPageActions {
    private readonly inner: IPageActions
    private readonly logger: Logger
    private readonly timeoutMs: number

    /**
     * @param inner the page actions of the visit's worker
     * @param logger receives the debug lines of abandoned actions and of
     * handles that could not be disposed
     * @param timeoutMs deadline of each element action, in whole milliseconds
     * from 1 to the longest delay setTimeout honours
     */
    constructor(
        inner: IPageActions,
        logger: Logger,
        timeoutMs = PAGE_ACTION_TIMEOUT_MS
    ) {
        if (
            !Number.isInteger(timeoutMs) ||
            timeoutMs < 1 ||
            timeoutMs > MAX_TIMER_DELAY_MS
        ) {
            throw new RangeError(
                `Page action deadline must be whole milliseconds from 1 to ${MAX_TIMER_DELAY_MS}, was [${timeoutMs}]`
            )
        }
        this.inner = inner
        this.logger = logger
        this.timeoutMs = timeoutMs
    }

    async click(selector: ISelector): Promise<void> {
        await this.clickHandle(await this.inner.getHandle(selector))
    }

    /** Clicks the element at its clickable point, as Puppeteer's click does. */
    async clickHandle(
        handle: IHandleWrapper,
        options?: ClickOptions
    ): Promise<void> {
        await this.bounded("click", handle, async (stages, element) => {
            await this.clickWithin(stages, element, options)
        })
    }

    async input(selector: ISelector, value: string): Promise<void> {
        await this.inputHandle(await this.inner.getHandle(selector), value)
    }

    /**
     * Replaces the field's value with value in one write in the page, through
     * writeValueInPage, instead of clearing and typing it key by key, and
     * never logs it.
     */
    async inputHandle(handle: IHandleWrapper, value: string): Promise<void> {
        await this.bounded("input", handle, async (stages, element) => {
            await this.waitInViewport(stages, element, VIEWPORT_POLL_MS)
            stages.gate()
            await stages.within(element.evaluate(writeValueInPage, value, null))
        })
    }

    /**
     * Writes a credential into the field, as inputHandle writes a value, but
     * only while the field is connected to a document at origin, in a page
     * holdPageToOrigin still holds to origin. The document check and the
     * write are one synchronous step in the page, through writeValueInPage,
     * so no navigation or focus change can come between them, and the
     * credential never reaches the page's keyboard or a log. The hold is
     * checked, through requirePageHeldToOrigin on the field's page, right
     * before the write starts, in the same synchronous run, so a page whose
     * hold broke at any point before, after the visit's own check included,
     * gets nothing written.
     *
     * Throws PAGE_NOT_HELD_TO_ORIGIN, having written nothing, when the
     * field's page is not held to origin: never held, held to another origin,
     * closed, or its hold broken. Throws DOCUMENT_ORIGIN_UNVERIFIED, having
     * written nothing, when the field's document is anywhere else; when
     * origin is the opaque "null", which every about:blank or data: document
     * shares; and when a stage fails, as the write does once a navigation
     * destroyed the field's document. At the deadline it fails with its
     * TimeoutError, like any action, and the stage it abandoned is logged by
     * its error's name only.
     *
     * @param handle the field
     * @param value the credential
     * @param origin the origin the field's document must be at, as URL.origin
     * gives it
     */
    async enterCredential(
        handle: IHandleWrapper,
        value: string,
        origin: string
    ): Promise<void> {
        const enter = async (
            stages: ActionStages,
            element: ElementHandle
        ): Promise<void> => {
            if (origin === "null") {
                throw new Error(DOCUMENT_ORIGIN_UNVERIFIED)
            }
            // A stage's error is replaced by the fixed one, not propagated or
            // logged whole as .claude/rules/typescript.md asks: Puppeteer
            // quotes the frame's URL in its errors once the frame is
            // detached, and that URL is the untrusted document's.
            const unverified = (error: unknown): unknown =>
                stages.isTimeout(error)
                    ? error
                    : new Error(DOCUMENT_ORIGIN_UNVERIFIED)
            let page: Page
            try {
                await this.waitInViewport(stages, element, VIEWPORT_POLL_MS)
                page = element.frame.page()
                stages.gate()
            } catch (error) {
                throw unverified(error)
            }
            // In the same synchronous run as the start of the write, so a
            // hold that broke at any point before it, after the visit's own
            // check included, gets nothing written.
            requirePageHeldToOrigin(page, origin)
            let written: boolean
            try {
                written = await stages.within(
                    element.evaluate(writeValueInPage, value, origin)
                )
            } catch (error) {
                throw unverified(error)
            }
            if (!written) {
                throw new Error(DOCUMENT_ORIGIN_UNVERIFIED)
            }
        }
        await this.bounded("enterCredential", handle, enter, true)
    }

    async selectOption(selector: ISelector, option: string): Promise<void> {
        await this.selectOptionHandle(
            await this.inner.getHandle(selector),
            option
        )
    }

    async selectOptionHandle(
        handle: IHandleWrapper,
        option: string
    ): Promise<void> {
        await this.bounded("selectOption", handle, async (stages, element) => {
            await this.waitInViewport(stages, element, VIEWPORT_POLL_MS)
            stages.gate()
            // Puppeteer selects in its isolated world, into which the viewport
            // wait's focus already adopted the element, so the selection is
            // sent in this same run.
            await stages.within(element.select(option))
        })
    }

    async navigate(selector: ISelector): Promise<void> {
        await this.navigateHandle(await this.inner.getHandle(selector))
    }

    /**
     * Clicks the element as clickHandle does and waits, within the same
     * deadline, for the navigation the click causes.
     */
    async navigateHandle(handle: IHandleWrapper): Promise<void> {
        await this.bounded("navigate", handle, async (stages, element) => {
            // Started before the click, as loadgen-core starts it, so the
            // navigation the click causes cannot be missed; Puppeteer's own
            // navigation timeout ends it. Its rejection reaches the action
            // through the stage that waits for it; this handler only keeps a
            // wait the action abandons, after a failed click or at the
            // deadline, from ending as an unhandled rejection.
            const navigation = element.frame.waitForNavigation()
            navigation.catch(() => undefined)
            await this.clickWithin(stages, element)
            await stages.within(navigation)
        })
    }

    /** The viewport wait alone, checking every waitInterval ms. */
    async scrollIntoView(
        handle: IHandleWrapper,
        waitInterval = VIEWPORT_POLL_MS
    ): Promise<void> {
        await this.bounded(
            "scrollIntoView",
            handle,
            async (stages, element) => {
                await this.waitInViewport(stages, element, waitInterval)
            }
        )
    }

    async setupPage(setup: PageSetup): Promise<void> {
        await this.inner.setupPage(setup)
    }

    async isSelectorPresent(selector: ISelector): Promise<boolean> {
        return await this.inner.isSelectorPresent(selector)
    }

    async getHandle(selector: ISelector): Promise<IHandleWrapper> {
        return await this.inner.getHandle(selector)
    }

    async getAllHandles(selector: ISelector): Promise<IHandleWrapper[]> {
        return await this.inner.getAllHandles(selector)
    }

    async clearInput(handle: IHandleWrapper): Promise<void> {
        await this.inner.clearInput(handle)
    }

    async sleep(milliseconds: number, noiseProportion?: number): Promise<void> {
        await this.inner.sleep(milliseconds, noiseProportion)
    }

    async getProperty<Type = unknown>(
        selector: ISelector,
        propertyName: string
    ): Promise<Type> {
        return await this.inner.getProperty<Type>(selector, propertyName)
    }

    async getPropertyHandle<Type = unknown>(
        handle: IHandleWrapper,
        propertyName: string
    ): Promise<Type> {
        return await this.inner.getPropertyHandle<Type>(handle, propertyName)
    }

    async endDtSession(): Promise<void> {
        await this.inner.endDtSession()
    }

    async evaluate(
        func: string | EvaluateFunc<unknown[]>,
        ...args: unknown[]
    ): Promise<unknown> {
        return await this.inner.evaluate(func, ...args)
    }

    async getInnerText(selector: ISelector): Promise<string> {
        return await this.inner.getInnerText(selector)
    }

    async gotoPage(url: string): Promise<void> {
        await this.inner.gotoPage(url)
    }

    async standardDelay(): Promise<void> {
        await this.inner.standardDelay()
    }

    async shortDelay(): Promise<void> {
        await this.inner.shortDelay()
    }

    async longDelay(): Promise<void> {
        await this.inner.longDelay()
    }

    /**
     * loadgen-core's viewport wait, within the action's deadline: focuses the
     * element, then checks every waitInterval ms until it intersects the
     * viewport.
     */
    private async waitInViewport(
        stages: ActionStages,
        element: ElementHandle,
        waitInterval: number
    ): Promise<void> {
        await stages.within(element.focus())
        while (
            (await stages.within(element.isIntersectingViewport())) === false
        ) {
            await stages.pause(waitInterval)
        }
    }

    /**
     * Clicks the element at its clickable point after the viewport wait. The
     * mouse click starts right after the gate, and Puppeteer sends its mouse
     * events as the click starts, so none is sent once the deadline has
     * passed.
     */
    private async clickWithin(
        stages: ActionStages,
        element: ElementHandle,
        options?: ClickOptions
    ): Promise<void> {
        await this.waitInViewport(stages, element, VIEWPORT_POLL_MS)
        const point = await stages.within(
            element.clickablePoint(options?.offset)
        )
        stages.gate()
        await stages.within(
            element.frame.page().mouse.click(point.x, point.y, options)
        )
    }

    /**
     * Runs the stages of action on the element of handle under one deadline,
     * and disposes the handle when the action fails, at its deadline or
     * otherwise.
     *
     * @param redacted whether a stage abandoned at the deadline is logged by
     * its error's name only, without the error object
     */
    private async bounded(
        action: string,
        handle: IHandleWrapper,
        run: (stages: ActionStages, element: ElementHandle) => Promise<void>,
        redacted = false
    ): Promise<void> {
        const target = handle.toString()
        const timeout = new Error(
            `Page action [${action}] on [${target}] did not finish within [${this.timeoutMs}] ms`
        )
        timeout.name = "TimeoutError"
        let expired = false
        let expire: (error: Error) => void = () => undefined
        const expiry = new Promise<never>((_resolve, reject) => {
            expire = reject
        })
        // Handled from the start: the deadline can pass between two stages,
        // while no stage races it; the next stage or gate then fails.
        expiry.catch(() => undefined)
        let inFlight: Promise<unknown> | undefined
        let pauseTimer: ReturnType<typeof setTimeout> | undefined
        const stages: ActionStages = {
            within: async <T>(stage: Promise<T>): Promise<T> => {
                inFlight = stage
                return await Promise.race([stage, expiry])
            },
            pause: async (ms: number): Promise<void> => {
                // No browser work runs during a pause, so a deadline that
                // passes in it abandons no stage.
                inFlight = undefined
                const pause = new Promise<void>((resolve) => {
                    pauseTimer = setTimeout(resolve, ms)
                })
                await Promise.race([pause, expiry])
            },
            gate: (): void => {
                if (expired) {
                    throw timeout
                }
            },
            isTimeout: (error: unknown): boolean => error === timeout,
        }
        // Armed before the first stage, through the global setTimeout looked
        // up at call time, so a mocked clock drives the deadline.
        const deadline = setTimeout(() => {
            expired = true
            expire(timeout)
        }, this.timeoutMs)
        try {
            await run(stages, handle.getHandle())
        } catch (error) {
            this.dispose(action, target, handle)
            if (error === timeout && inFlight !== undefined) {
                this.logAbandoned(action, target, inFlight, redacted)
            }
            throw error
        } finally {
            clearTimeout(deadline)
            if (pauseTimer !== undefined) {
                clearTimeout(pauseTimer)
            }
        }
    }

    /**
     * Starts disposing the element handle without waiting for it: Puppeteer
     * marks the handle disposed as the call starts, and its release of the
     * remote object must not hold the caller past the deadline. A failure is
     * logged at debug, never thrown.
     */
    private dispose(
        action: string,
        target: string,
        handle: IHandleWrapper
    ): void {
        let disposal: Promise<void>
        try {
            disposal = Promise.resolve(handle.getHandle().dispose())
        } catch (error) {
            disposal = Promise.reject(error)
        }
        disposal.catch((error: unknown) => {
            this.logger.debug(
                `Page action [${action}] on [${target}] handle not disposed: error [${errorName(error)}]`,
                { error }
            )
        })
    }

    /**
     * Logs at debug how the stage an action abandoned at its deadline ends: a
     * failure by its error's name, and with the error object unless redacted.
     */
    private logAbandoned(
        action: string,
        target: string,
        stage: Promise<unknown>,
        redacted: boolean
    ): void {
        stage.then(
            () => {
                this.logger.debug(
                    `Page action [${action}] on [${target}] finished after its deadline`
                )
            },
            (error: unknown) => {
                const message = `Page action [${action}] on [${target}] failed after its deadline: error [${errorName(error)}]`
                if (redacted) {
                    // Without the whole error object .claude/rules/typescript.md
                    // asks for: a credential field's stage fails with errors
                    // that quote the untrusted document's URL.
                    this.logger.debug(message)
                } else {
                    this.logger.debug(message, { error })
                }
            }
        )
    }
}

/**
 * Assumes starting point Portfolio Insights page.
 * Endpoint Portfolio Insights page.
 *
 * Creates one alert, confirms its id and deletes only that id: through its
 * own row, or through the broker REST API when the UI deletion is not
 * confirmed. It never touches an alert it did not create, so visits sharing
 * one preset user cannot disturb each other.
 *
 * The whole lifecycle runs on the Puppeteer page that setupPage hands over,
 * held to url's origin by pinOrigin from its start to its end; without a
 * page it throws CREATE_RESPONSES_UNWATCHED. Each form field, the submit
 * button and the own row's delete button is acted on only through an
 * OriginBoundSelector, so only an element verified in a document at url's
 * origin is filled or clicked. A page off the origin at the start or once the
 * wait for the options ends without them, or an element refused before the
 * submit click, throws ALERT_DOCUMENT_OFF_ORIGIN with nothing further filled
 * or clicked; that error propagates without an outcome line and without the
 * feature check below.
 *
 * Page content alone never chooses what is deleted. Before the submit click,
 * the page's requests and responses are watched (see watchCreateResponses),
 * and an id is confirmed only when the created-id output shows it while the
 * pin holds and the 201 of this visit's own create request carries it; an id
 * never confirmed ends with the unconfirmed outcome and deletes nothing. The
 * UI deletion clicks only an element verified at url's origin, and its
 * output confirms only while the pin holds; otherwise the API fallback
 * decides.
 *
 * A page step that fails while the pin holds and the feature is verifiably
 * lost mid-visit (see isFeatureLost), the navigation still shown without the
 * Portfolio Insights link, ends with the owned-id outcome reached so far:
 * not_submitted before the submit click, unconfirmed from it until the id is
 * read. Any other page error before the id is read propagates unchanged, also
 * when the page shows no navigation at all, when the loss check fails and
 * when the page has left the origin. Once the id is known, a failing UI
 * deletion is logged and the API fallback decides the outcome, so nothing is
 * thrown after the outcome is decided.
 *
 * @param pageActions
 * @param url EasyTrade base url
 * @param logger
 * @param options test seams: fetch implementation, random source, API deadline
 */
export async function createAndDeleteOwnedAlert(
    pageActions: IPageActions,
    url: URL,
    logger: Logger,
    {
        fetchFn = fetch,
        random = Math.random,
        apiTimeoutMs = 5000,
    }: {
        fetchFn?: typeof fetch
        random?: () => number
        apiTimeoutMs?: number
    } = {}
): Promise<OwnedAlertOutcome> {
    const page = await pageOf(pageActions)
    const pin = pinOrigin(page, url.origin)
    try {
        return await runOwnedAlert(pageActions, page, pin, url, logger, {
            fetchFn,
            random,
            apiTimeoutMs,
        })
    } finally {
        pin.detach()
    }
}

/**
 * The steps of createAndDeleteOwnedAlert on page, the Puppeteer page behind
 * pageActions, while pin holds that page to url's origin.
 */
async function runOwnedAlert(
    pageActions: IPageActions,
    page: Page,
    pin: OriginPin,
    url: URL,
    logger: Logger,
    {
        fetchFn,
        random,
        apiTimeoutMs,
    }: {
        fetchFn: typeof fetch
        random: () => number
        apiTimeoutMs: number
    }
): Promise<OwnedAlertOutcome> {
    if (!pin.atOrigin()) {
        throw new DocumentOffOriginError()
    }
    const bind = (selector: ISelector): ISelector =>
        new OriginBoundSelector(selector, url.origin, pin, logger)
    let marker: string
    let watch: CreateWatch
    try {
        const instrumentId = await waitForInstrumentId(pageActions, logger)
        if (instrumentId === undefined) {
            // A document elsewhere shows no options of the configured origin.
            if (!pin.atOrigin()) {
                throw new DocumentOffOriginError()
            }
            logger.warn(
                "Alert instrument options did not load, no alert created"
            )
            return { kind: "not_submitted" }
        }

        marker = createMarker(random)
        await fillAlertForm(pageActions, bind, instrumentId, marker)
        watch = watchCreateResponses(page, pin, url, marker, logger)
    } catch (error) {
        // Nothing is submitted yet: a verified loss of the feature, the
        // navigation shown without its link, ends the visit without an
        // alert. Any other error propagates without an outcome line: a page
        // without navigation, a refusal of a document off the origin, and
        // any error once the page has left the origin, since a document
        // elsewhere can show any navigation.
        if (
            error instanceof DocumentOffOriginError ||
            !pin.atOrigin() ||
            !(await isFeatureLost(pageActions, logger))
        ) {
            throw error
        }
        logger.warn(
            "Portfolio insights feature lost before submit, no alert created",
            { error }
        )
        return { kind: "not_submitted" }
    }
    let id: string | undefined
    try {
        await pageActions.click(
            bind(selectors.portfolioInsightsPage_alertSubmit)
        )
        id = await readCreatedAlertId(pageActions, watch, pin, marker, logger)
    } catch (error) {
        // The origin-bound submit selector refuses before the click is
        // dispatched, so its refusal submitted nothing and propagates without
        // an outcome line.
        if (error instanceof DocumentOffOriginError) {
            throw error
        }
        // From the submit click on, the alert may exist, so the marker is
        // logged for an operator to find it. A verified loss of the feature,
        // the navigation shown without its link while the page is still at
        // the origin, ends the visit with that outcome; any other error, a
        // page without navigation or off the origin included, still
        // propagates.
        logger.warn(unconfirmedMessage(marker), { error })
        if (!pin.atOrigin() || !(await isFeatureLost(pageActions, logger))) {
            throw error
        }
        return { kind: "unconfirmed", marker }
    } finally {
        watch.detach()
    }
    if (id === undefined) {
        logger.warn(unconfirmedMessage(marker))
        return { kind: "unconfirmed", marker }
    }
    logger.info(`Created alert [${id}] threshold [${marker}]`)

    let outcome: OwnedAlertOutcome | undefined
    try {
        if (await deleteThroughUi(pageActions, bind, id, pin, logger)) {
            logger.info(`Deleted alert [${id}] via ui`)
            outcome = { kind: "deleted", id, via: "ui" }
        }
    } catch (error) {
        // The id is known, so the API fallback below decides the outcome and
        // the UI error ends here instead of failing a visit already decided.
        logger.warn(`UI deletion of alert [${id}] failed, using the api`, {
            error,
        })
    } finally {
        outcome ??= await deleteThroughApi(
            url,
            id,
            logger,
            fetchFn,
            apiTimeoutMs
        )
    }
    return outcome
}

function unconfirmedMessage(marker: string): string {
    return `Create unconfirmed threshold [${marker}], outcome unknown`
}

/**
 * Runs probe up to MAX_PRESENCE_CHECKS times with a short delay between
 * checks, and returns its first defined result.
 */
async function pollBounded<T>(
    pageActions: IPageActions,
    probe: () => Promise<T | undefined>
): Promise<T | undefined> {
    for (let check = 1; check <= MAX_PRESENCE_CHECKS; check++) {
        const result = await probe()
        if (result !== undefined) {
            return result
        }
        if (check < MAX_PRESENCE_CHECKS) {
            await pageActions.shortDelay()
        }
    }
    return undefined
}

async function waitForPresence(
    pageActions: IPageActions,
    selector: ISelector
): Promise<boolean> {
    const present = await pollBounded(
        pageActions,
        async () => (await pageActions.isSelectorPresent(selector)) || undefined
    )
    return present === true
}

/**
 * A selector whose presence check reads the DOM alone, through the wrapped
 * selector's non-waiting selectAll, and releases the handles it acquired.
 * The stock XPath check waits for a visible element, and an <option> of a
 * closed <select> has no layout box, so only this check can report it. The
 * stock check also answers false for any browser failure, while here a failed
 * DOM query propagates, so a false answer is verified absence. Selecting and
 * the string form are the wrapped selector's own.
 */
export class DomPresenceSelector implements ISelector {
    private readonly wrapped: ISelector

    constructor(wrapped: ISelector) {
        this.wrapped = wrapped
    }

    async isPresent(page: Page): Promise<boolean> {
        const handles = await this.wrapped.selectAll(page)
        await Promise.all(handles.map((handle) => handle.getHandle().dispose()))
        return handles.length > 0
    }

    async select(page: Page): Promise<IHandleWrapper | null> {
        return await this.wrapped.select(page)
    }

    async selectAll(page: Page): Promise<IHandleWrapper[]> {
        return await this.wrapped.selectAll(page)
    }

    toString(): string {
        return this.wrapped.toString()
    }
}

/**
 * Runs in the page, as one synchronous step: whether element is connected to
 * the document of the frame it runs in and that document is at origin. Like
 * writeValueInPage, it reads the origin from the global document, whose
 * Window.document, Document.location and Location members are unforgeable,
 * so no script of the page can change the answer.
 *
 * Puppeteer sends this function's source to the page, so it uses nothing
 * outside itself but the page's own globals.
 *
 * @param element the element to act on
 * @param origin the origin its document must be at
 */
function isInDocumentAtOrigin(element: Element, origin: string): boolean {
    return (
        element.isConnected &&
        element.ownerDocument === document &&
        document.location.origin === origin
    )
}

/**
 * A selector whose select hands out the wrapped selector's element only once
 * it is verified to be in the page's main document at origin, so the action
 * that acquired it, a click, a selection or an input, acts on an element of
 * that document. A navigation after the check destroys the element's
 * context, so a later stage of the action on it fails instead of acting
 * elsewhere.
 *
 * The element must be in the page's main frame, connected to that frame's
 * document and that document at origin, checked in one synchronous step in
 * the page by isInDocumentAtOrigin, and pin must still hold the page to
 * origin. Otherwise the handle is released and select throws
 * ALERT_DOCUMENT_OFF_ORIGIN. A check that fails refuses the element too, and
 * is logged at debug, as is a release that fails, each message naming only
 * the error's name and each entry carrying the error object. A wrapped
 * select that throws, or finds nothing, answers as the wrapped selector
 * does. The presence checks and the string form are the wrapped selector's
 * own.
 */
export class OriginBoundSelector implements ISelector {
    private readonly wrapped: ISelector
    private readonly origin: string
    private readonly pin: { atOrigin(): boolean }
    private readonly logger: Logger

    /**
     * @param wrapped the selector of the element
     * @param origin the configured origin, as URL.origin gives it
     * @param pin answers whether the page is still held to origin
     * @param logger receives the debug lines of a check or a release that
     * fails
     */
    constructor(
        wrapped: ISelector,
        origin: string,
        pin: { atOrigin(): boolean },
        logger: Logger
    ) {
        this.wrapped = wrapped
        this.origin = origin
        this.pin = pin
        this.logger = logger
    }

    async isPresent(page: Page): Promise<boolean> {
        return await this.wrapped.isPresent(page)
    }

    async select(page: Page): Promise<IHandleWrapper | null> {
        const handle = await this.wrapped.select(page)
        if (handle === null) {
            return null
        }
        const element = handle.getHandle()
        let verified: boolean
        try {
            verified =
                element.frame === page.mainFrame() &&
                (await element.evaluate(isInDocumentAtOrigin, this.origin)) &&
                this.pin.atOrigin()
        } catch (error) {
            // A check that fails verifies nothing, as when a navigation
            // destroyed the element's context; it is refused like any other.
            this.logger.debug(
                `Element [${this.toString()}] not verified at the configured origin: error [${errorName(error)}]`,
                { error }
            )
            verified = false
        }
        if (!verified) {
            this.release(element)
            throw new DocumentOffOriginError()
        }
        return handle
    }

    async selectAll(page: Page): Promise<IHandleWrapper[]> {
        return await this.wrapped.selectAll(page)
    }

    toString(): string {
        return this.wrapped.toString()
    }

    /**
     * Starts releasing the refused element without waiting for it, as
     * BoundedPageActions releases a failed action's element, and logs a
     * failure at debug.
     */
    private release(element: ElementHandle): void {
        let disposal: Promise<void>
        try {
            disposal = Promise.resolve(element.dispose())
        } catch (error) {
            disposal = Promise.reject(error)
        }
        disposal.catch((error: unknown) => {
            this.logger.debug(
                `Refused element [${this.toString()}] handle not disposed: error [${errorName(error)}]`,
                { error }
            )
        })
    }
}

const instrumentOptionPresence = new DomPresenceSelector(
    selectors.portfolioInsightsPage_alertInstrumentOption
)

/**
 * The home link of the navigation every protected page shows, matched only
 * while no Portfolio Insights link is anywhere in the document: present only
 * on a page that has lost the feature, and looked up by isFeatureLost in the
 * DOM alone. Its XPath is the home link's selector filtered by the absence of
 * the Portfolio Insights link's selector, both single location paths, so one
 * evaluation reads both facts from the same document state.
 */
export const featureLossPresence = new DomPresenceSelector(
    new XpathSelector(
        "nav-without-portfolio-insights",
        `${selectors.navigation_homePage.baseValue}[not(${selectors.navigation_portfolioInsightsPage.baseValue})]`
    )
)

/**
 * Waits for the first instrument option and returns its value. Each of the
 * bounded checks is an isSelectorPresent of the option selector, answered
 * from the DOM because the options of a closed <select> are never visible;
 * once options are present, the first one's value is read, and an empty or
 * non-string value counts as not yet loaded.
 *
 * Each check releases the handles it acquired before it answers: the element
 * handle of every option it found and the handle of the value property it
 * read, so none is left to the page's close. They are released also when the
 * read fails, whose error then propagates, and a release that fails is logged
 * without replacing the check's answer or the read's error.
 *
 * @param pageActions
 * @param logger receives the debug line of a release that fails
 */
async function waitForInstrumentId(
    pageActions: IPageActions,
    logger: Logger
): Promise<string | undefined> {
    return await pollBounded(pageActions, async () => {
        if (!(await pageActions.isSelectorPresent(instrumentOptionPresence))) {
            return undefined
        }
        const options = await pageActions.getAllHandles(
            selectors.portfolioInsightsPage_alertInstrumentOption
        )
        try {
            if (options.length === 0) {
                return undefined
            }
            const value = await readOptionValue(options[0], logger)
            return typeof value === "string" && value !== "" ? value : undefined
        } finally {
            await releaseHandles(
                options.map((option) => () => option.getHandle().dispose()),
                logger
            )
        }
    })
}

/**
 * Reads the value property of option through its element, as
 * PageActions.getPropertyHandle does, but disposes the property's handle,
 * which getPropertyHandle leaves to the page's close, also when the read
 * fails.
 */
async function readOptionValue(
    option: IHandleWrapper,
    logger: Logger
): Promise<unknown> {
    const property = await option.getHandle().getProperty("value")
    try {
        return await property.jsonValue()
    } finally {
        await releaseHandles([() => property.dispose()], logger)
    }
}

/**
 * Runs every disposal, each whether or not another fails, and logs each one
 * that fails at debug, the message naming only the error's name and the entry
 * carrying the error object, instead of throwing: a failed release must not
 * replace the answer or the error of the read the handles served.
 */
async function releaseHandles(
    disposals: readonly (() => Promise<void>)[],
    logger: Logger
): Promise<void> {
    const results = await Promise.allSettled(
        disposals.map(async (dispose) => await dispose())
    )
    for (const result of results) {
        if (result.status === "rejected") {
            const error: unknown = result.reason
            logger.debug(
                `Instrument option handle not released: error [${errorName(error)}]`,
                { error }
            )
        }
    }
}

function randomDigit(random: () => number, lowest: number): number {
    const span = 10 - lowest
    const offset = Math.floor(random() * span)
    return lowest + Math.min(span - 1, Math.max(0, offset))
}

/**
 * Threshold of `1000000.` followed by 8 digits, the last one non-zero, so the
 * submitted text is already in its normalised form.
 */
function createMarker(random: () => number): string {
    let digits = ""
    for (let index = 0; index < MARKER_RANDOM_DIGITS; index++) {
        digits += randomDigit(random, 0)
    }
    return `${MARKER_PREFIX}${digits}${randomDigit(random, 1)}`
}

/**
 * Fills the alert form for a target price above marker, each field through
 * the selector bind makes of it, so a field whose element bind refuses
 * throws before anything is written into it or into any later field.
 *
 * @param pageActions
 * @param bind wraps each field's selector, as an OriginBoundSelector
 * @param instrumentId the instrument option to select
 * @param marker the threshold text to enter
 */
async function fillAlertForm(
    pageActions: IPageActions,
    bind: (selector: ISelector) => ISelector,
    instrumentId: string,
    marker: string
): Promise<void> {
    await pageActions.selectOption(
        bind(selectors.portfolioInsightsPage_alertType),
        "TARGET_PRICE"
    )
    await pageActions.shortDelay()
    await pageActions.selectOption(
        bind(selectors.portfolioInsightsPage_alertInstrument),
        instrumentId
    )
    await pageActions.shortDelay()
    await pageActions.selectOption(
        bind(selectors.portfolioInsightsPage_alertDirection),
        "ABOVE"
    )
    await pageActions.shortDelay()
    await pageActions.input(
        bind(selectors.portfolioInsightsPage_alertThreshold),
        marker
    )
    await pageActions.shortDelay()
}

/**
 * The error openPageAndRunOwnedAlert and createAndDeleteOwnedAlert raise
 * first, before any other step, when the page actions' setupPage hands over
 * no page. Without it neither the page's origin nor the create response can
 * be watched, so it always propagates, with nothing filled or submitted.
 */
export const CREATE_RESPONSES_UNWATCHED =
    "Page setup handed over no page, so the create response cannot be watched; no alert submitted"

/**
 * What the alert steps throw when the page's document is not at the
 * configured origin, or has left it since the lifecycle started: before the
 * page opens, as the lifecycle starts, when the wait for the options ends
 * without them, and when an OriginBoundSelector refuses an element, before
 * it is filled or clicked. It names no part of either origin: the configured
 * URL can carry a secret, and the document's origin is untrusted.
 */
export const ALERT_DOCUMENT_OFF_ORIGIN =
    "Browser document not at the configured EasyTrade origin; nothing filled or clicked in it"

/**
 * The error carrying ALERT_DOCUMENT_OFF_ORIGIN. Only this module creates it,
 * so a check for it cannot be met by an error a page raises.
 */
class DocumentOffOriginError extends Error {
    constructor() {
        super(ALERT_DOCUMENT_OFF_ORIGIN)
    }
}

/**
 * The path of the alerts collection, to which the frontend posts a create at
 * its document's origin.
 */
const ALERTS_COLLECTION_PATH = ALERTS_API_PATH.slice(0, -1)

/** The status of the broker's answer to a create it made. */
const CREATED_STATUS = 201

/** What a request must match to be this visit's own create. */
type CreateSubmission = {
    /** the alerts collection at the configured origin, as an exact href */
    endpoint: string
    /** the threshold text the visit typed */
    marker: string
}

/** The create responses watched on the visit's page. */
type CreateWatch = {
    /** the ids the 201s of this visit's own create requests carry */
    readonly ids: ReadonlySet<string>
    /** stops watching; the ids already kept stay */
    detach(): void
}

/** The visit's page held to the configured origin, as pinOrigin arms it. */
type OriginPin = {
    /**
     * Whether the page's main frame is at the origin now and no navigation
     * of it has led anywhere else since the pin was armed.
     */
    atOrigin(): boolean
    /** Stops watching navigations. */
    detach(): void
}

/**
 * The Puppeteer page behind pageActions, through setupPage, the one member of
 * IPageActions that hands it over. Throws CREATE_RESPONSES_UNWATCHED when
 * setupPage returns without calling its setup.
 */
async function pageOf(pageActions: IPageActions): Promise<Page> {
    const handed: { page?: Page } = {}
    await pageActions.setupPage(async (page) => {
        handed.page = page
    })
    if (handed.page === undefined) {
        throw new Error(CREATE_RESPONSES_UNWATCHED)
    }
    return handed.page
}

/**
 * Holds page to origin from now until detach. The pin fails for good once a
 * navigation of the main frame commits a document anywhere else, even when a
 * later one returns to origin, and fails while the main frame's URL is
 * anywhere else. An opaque origin is never held: about:blank and data:
 * documents all share it.
 *
 * @param page the visit's page
 * @param origin the configured origin, as URL.origin gives it
 */
function pinOrigin(page: Page, origin: string): OriginPin {
    let left = false
    const listener = (frame: Frame): void => {
        if (frame === page.mainFrame() && !isAtOrigin(frame.url(), origin)) {
            left = true
        }
    }
    page.on("framenavigated", listener)
    return {
        atOrigin: () => !left && isAtOrigin(page.url(), origin),
        detach: () => {
            page.off("framenavigated", listener)
        },
    }
}

/**
 * Watches the requests and responses of page, from now until detach, and
 * keeps the id of each response that confirmedCreateId finds to be the 201
 * of this visit's own create request. A request is this visit's own only
 * when, as it is sent, it is a POST to exactly the alerts collection at url's
 * origin, not a navigation and not redirected, sent by the page's main frame
 * while pin holds; a response whose request was not seen so is never
 * counted. Neither listener throws or leaves a rejection: the request checks
 * read Puppeteer's own record of the request, and confirmedCreateId answers
 * instead of throwing.
 *
 * @param page the visit's page, watched before the submit click
 * @param pin holds page to url's origin
 * @param url EasyTrade base url
 * @param marker the threshold text the visit typed
 * @param logger receives the debug line of a response body that is unreadable
 */
function watchCreateResponses(
    page: Page,
    pin: OriginPin,
    url: URL,
    marker: string,
    logger: Logger
): CreateWatch {
    const ids = new Set<string>()
    const sent = new WeakSet<HTTPRequest>()
    const submission: CreateSubmission = {
        endpoint: new URL(ALERTS_COLLECTION_PATH, url).href,
        marker,
    }
    const onRequest = (request: HTTPRequest): void => {
        if (
            request.method() === "POST" &&
            request.url() === submission.endpoint &&
            !request.isNavigationRequest() &&
            request.redirectChain().length === 0 &&
            request.frame() === page.mainFrame() &&
            pin.atOrigin()
        ) {
            sent.add(request)
        }
    }
    const onResponse = (response: HTTPResponse): void => {
        void confirmedCreateId(response, sent, submission, logger).then(
            (id) => {
                if (id !== undefined) {
                    ids.add(id)
                }
            }
        )
    }
    page.on("request", onRequest)
    page.on("response", onResponse)
    return {
        ids,
        detach: () => {
            page.off("request", onRequest)
            page.off("response", onResponse)
        },
    }
}

/**
 * The id response carries when it answers this visit's own create, otherwise
 * undefined. It does only when its request is one of sent, the create
 * requests watchCreateResponses saw this visit send, its status is 201, the
 * request body's threshold token is the marker as typed, and its body is a
 * JSON object with a UUID `id`.
 *
 * Never throws: a read of either body that fails is logged at debug, the
 * message naming only the error's name and the entry carrying the error
 * object, and answers undefined. A body that is not JSON answers undefined
 * without a line, so no parser message quoting it reaches the log.
 */
async function confirmedCreateId(
    response: HTTPResponse,
    sent: WeakSet<HTTPRequest>,
    submission: CreateSubmission,
    logger: Logger
): Promise<string | undefined> {
    try {
        const request = response.request()
        if (
            !sent.has(request) ||
            response.status() !== CREATED_STATUS ||
            thresholdToken(await requestBody(request)) !== submission.marker
        ) {
            return undefined
        }
        const id = readProperty(parsedJson(await response.text()), "id")
        return typeof id === "string" && UUID_PATTERN.test(id) ? id : undefined
    } catch (error) {
        logger.debug(
            `Create response for threshold [${submission.marker}] unreadable, not counted: error [${errorName(error)}]`,
            { error }
        )
        return undefined
    }
}

/**
 * The request's body as the browser reported it, fetched from the browser
 * when the request only notes that it has one.
 */
async function requestBody(request: HTTPRequest): Promise<string | undefined> {
    const body = request.postData()
    if (body !== undefined || !request.hasPostData()) {
        return body
    }
    return await request.fetchPostData()
}

/**
 * The source text of the `threshold` member of the object a JSON body is, or
 * undefined when there is none: also when the body's value is not an object,
 * or holds a `threshold` member only in an object nested in it. The text is
 * compared as written, because the frontend sends the typed threshold as an
 * unquoted number token, and a parsed number would stand for every text that
 * rounds to it.
 *
 * The parser's reviver records the source text by the object holding the
 * member, and only objects are recorded, so the body's value, looked up
 * whatever it is, answers only for an object with a member of its own.
 */
function thresholdToken(body: string | undefined): string | undefined {
    if (body === undefined) {
        return undefined
    }
    const sources = new Map<unknown, string>()
    let root: unknown
    try {
        root = JSON.parse(
            body,
            function (
                this: object,
                key: string,
                value: unknown,
                context?: { source?: string }
            ): unknown {
                if (key === "threshold" && context?.source !== undefined) {
                    sources.set(this, context.source)
                }
                return value
            }
        )
    } catch {
        return undefined
    }
    return sources.get(root)
}

/** The JSON value of text, or undefined when text is not JSON. */
function parsedJson(text: string): unknown {
    try {
        return JSON.parse(text)
    } catch {
        return undefined
    }
}

/**
 * Whether location, a page or frame URL, is at origin. Never at the opaque
 * origin "null", which every about:blank and data: document shares.
 */
function isAtOrigin(location: string, origin: string): boolean {
    return origin !== "null" && URL.parse(location)?.origin === origin
}

/**
 * Polls the created-id output of this marker within the presence budget and
 * returns the id it carries once that id is confirmed: pin still holds the
 * page to the configured origin when the id is read, and the 201 of one of
 * this visit's own create requests carries exactly that id. Undefined when
 * no confirmed id shows within the budget. A read that throws, yields no UUID
 * or yields an id not confirmed yet counts as not yet confirmed; why the last
 * id read stayed unconfirmed is logged at debug once the budget ends.
 */
async function readCreatedAlertId(
    pageActions: IPageActions,
    watch: CreateWatch,
    pin: OriginPin,
    marker: string,
    logger: Logger
): Promise<string | undefined> {
    const output = selectors.portfolioInsightsPage_createdAlert(marker)
    let unconfirmed: string | undefined
    const id = await pollBounded(pageActions, async () => {
        if (!(await pageActions.isSelectorPresent(output))) {
            return undefined
        }
        let shown: string | undefined
        try {
            shown = await readAlertId(pageActions, output)
        } catch (error) {
            logger.debug(
                `Created alert output for threshold [${marker}] unreadable, retrying`,
                { error }
            )
            return undefined
        }
        if (shown === undefined) {
            return undefined
        }
        if (!pin.atOrigin()) {
            unconfirmed = "page not at the configured origin"
            return undefined
        }
        if (!watch.ids.has(shown)) {
            unconfirmed = "no create response of this visit carries its id"
            return undefined
        }
        return shown
    })
    if (id === undefined && unconfirmed !== undefined) {
        logger.debug(
            `Created alert output for threshold [${marker}] not confirmed: ${unconfirmed}`
        )
    }
    return id
}

/**
 * Reads the id from the output's value and, failing that, from its value
 * attribute.
 */
async function readAlertId(
    pageActions: IPageActions,
    output: ISelector
): Promise<string | undefined> {
    const value = await pageActions.getProperty<unknown>(output, "value")
    if (typeof value === "string" && UUID_PATTERN.test(value.trim())) {
        return value.trim()
    }
    const outerHtml = await pageActions.getProperty<unknown>(
        output,
        "outerHTML"
    )
    const attribute =
        typeof outerHtml === "string"
            ? VALUE_ATTRIBUTE_PATTERN.exec(outerHtml)?.[1]
            : undefined
    return attribute !== undefined && UUID_PATTERN.test(attribute)
        ? attribute
        : undefined
}

/**
 * Deletes the alert through its own row; true only once the deleted-id
 * output for this id confirms it. The row's delete button is clicked through
 * the selector bind makes of it, so only a button verified in a document at
 * the configured origin is clicked, and the output counts only while pin
 * still holds the page to that origin. A refused button, or a pin that has
 * failed by the end of the waits, is logged at warn and answers false, so
 * the API fallback decides; any other error of the click propagates.
 *
 * @param pageActions
 * @param bind wraps the delete button's selector, as an OriginBoundSelector
 * @param id the confirmed id of the visit's own alert
 * @param pin holds the page to the configured origin
 * @param logger
 */
async function deleteThroughUi(
    pageActions: IPageActions,
    bind: (selector: ISelector) => ISelector,
    id: string,
    pin: OriginPin,
    logger: Logger
): Promise<boolean> {
    let deleted = false
    if (
        await waitForPresence(
            pageActions,
            selectors.portfolioInsightsPage_alertRow(id)
        )
    ) {
        try {
            await pageActions.click(
                bind(selectors.portfolioInsightsPage_alertRowDelete(id))
            )
        } catch (error) {
            if (!(error instanceof DocumentOffOriginError)) {
                throw error
            }
            logger.warn(uiDeletionOffOrigin(id), { error })
            return false
        }
        deleted = await waitForPresence(
            pageActions,
            selectors.portfolioInsightsPage_deletedAlert(id)
        )
    }
    if (!pin.atOrigin()) {
        logger.warn(uiDeletionOffOrigin(id))
        return false
    }
    return deleted
}

function uiDeletionOffOrigin(id: string): string {
    return `UI deletion of alert [${id}] stopped, page not at the configured origin, using the api`
}

/**
 * Deletes the alert through broker REST. Never throws: every outcome is
 * logged and returned.
 *
 * A redirect is never followed: its 3xx is this request's own status, so the
 * alert is left in place with that status, and another target's 204 or 404
 * can never count as this alert deleted or absent.
 *
 * A request that fails before its deadline is left in place with status
 * `error`, a line that carries the error object; a second line names the
 * failure as the flag read does, by reason, error name and cause code from
 * the fixed lists only, never by message, url or body.
 */
async function deleteThroughApi(
    url: URL,
    id: string,
    logger: Logger,
    fetchFn: typeof fetch,
    timeoutMs: number
): Promise<OwnedAlertOutcome> {
    const controller = new AbortController()
    const deadline = setTimeout(() => controller.abort(), timeoutMs)
    try {
        const response = await fetchFn(
            new URL(`${ALERTS_API_PATH}${encodeURIComponent(id)}`, url),
            { method: "DELETE", signal: controller.signal, redirect: "manual" }
        )
        await releaseBody(
            response,
            controller.signal,
            logger,
            `Alert [${id}] delete`
        )
        if (response.status === 204) {
            logger.info(`Deleted alert [${id}] via api`)
            return { kind: "deleted", id, via: "api" }
        }
        if (response.status === 404) {
            logger.info(`Alert [${id}] already absent`)
            return { kind: "absent", id }
        }
        const status = String(response.status)
        logger.warn(`Alert [${id}] left in place: ${status}`)
        return { kind: "left_in_place", id, status }
    } catch (error) {
        const timedOut = controller.signal.aborted
        const status = timedOut ? "timeout" : "error"
        logger.warn(`Alert [${id}] left in place: ${status}`, { error })
        if (!timedOut) {
            // The visit log format prints no error object, so the failure's
            // classified identity follows on a line of its own.
            logger.warn(
                `Alert [${id}] delete request failed: ${unreadableReason(error, false)}`
            )
        }
        return { kind: "left_in_place", id, status }
    } finally {
        clearTimeout(deadline)
    }
}
