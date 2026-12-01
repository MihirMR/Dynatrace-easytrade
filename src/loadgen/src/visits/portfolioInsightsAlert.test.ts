import assert from "node:assert/strict"
import { afterEach, beforeEach, describe, it, mock, test } from "node:test"
import { IHandleWrapper } from "@demoability/loadgen-core/lib/handles"
import { IPageActions } from "@demoability/loadgen-core/lib/pageActions"
import { ISelector } from "@demoability/loadgen-core/lib/selectors"
import type { ElementHandle, HTTPResponse, Page } from "puppeteer"
import { Logger, createLogger, format, transports } from "winston"
import { Config } from "../config"
import {
    DOCUMENT_ORIGIN_UNVERIFIED,
    PAGE_ACTION_TIMEOUT_MS,
    PAGE_NOT_HELD_TO_ORIGIN,
    featureLossPresence,
    holdPageToOrigin,
} from "../helpers/portfolioInsights"
import { getRegularProviderFunction } from "../provider/regularVisits"
import { selectors } from "../selectors"
import { User, getRandomUser } from "../user"
import { PortfolioInsightsAlertVisit } from "./portfolioInsightsAlert"

const BASE_URL = new URL("http://easytrade.test/")
const OWN_ID = "6f1c2b8e-3d4a-4b5c-9d6e-7f8091a2b3c4"
const MARKER = "1000000.55555555"
const INSTRUMENT_ID = "3d0c7c9a-0f6e-4b8e-a7a1-2b6f1c9d8e70"
const FLAG_REQUEST =
    "GET http://easytrade.test/feature-flag-service/v1/flags/portfolio-insights-enabled"

const USER: User = {
    first_name: "Test",
    last_name: "Visitor",
    username: "test_visitor",
    email: "test.visitor@example.test",
    password: "test-visitor-password",
    user_agent: "loadgen-test",
    ip4: "192.0.2.10",
    address: "1 Test Street",
    credit_card_number: "test-card",
    credit_card_cvv: "000",
    credit_card_provider: "visaDebit",
    visitor_id: "test-visitor-id",
}

function unexpected(action: string): never {
    throw new Error(`Unexpected page action [${action}]`)
}

/**
 * Records a selector with its XPath: every alert row's selectors share one
 * label, so only the XPath shows which alert an action targeted.
 */
function key(selector: ISelector): string {
    return selector.toString()
}

type PageListener = (value: unknown) => void

/** The page's document, as the fake page actions navigate it. */
type VisitDocument = {
    url(): string
    mainFrame(): { url(): string }
}

/**
 * The one page of the fake page actions: it records the calls pageSetup
 * makes and the CDP session, interception and service worker settings
 * holdPageToOrigin makes, through record, and answers what the hold and its
 * check read. A setRequestInterception(true) fails with interceptionFailure
 * when set. It answers what the alert lifecycle's origin pin and create
 * watch read, the URL of its document and its main frame, from document.
 * Its listeners, of the hold, the origin pin and the create watch alike,
 * hear the events it emits, and closing its browser context, recorded as
 * `browserContext.close`, closes the page, as in the browser. Its mouse
 * clicks the element getHandle placed at the point.
 */
class FakeVisitPage {
    closed = false
    interceptionFailure: Error | undefined
    private readonly ownTarget = { type: (): string => "page" }
    private readonly context = {
        id: "visit-context",
        targets: (): unknown[] => [this.ownTarget],
        close: async (): Promise<void> => {
            this.record("browserContext.close")
            this.closed = true
            this.emit("close")
        },
    }
    private readonly connection = {
        on: (): void => undefined,
        off: (): void => undefined,
    }
    private readonly listeners: {
        event: string
        listener: PageListener
        once: boolean
    }[] = []
    /** The click of each element placed on the page, by its x coordinate. */
    private readonly placed: (() => Promise<void>)[] = []
    readonly mouse = {
        click: async (x: number): Promise<void> => {
            const click = this.placed[x]
            if (click === undefined) {
                return unexpected(`mouse.click ${x}`)
            }
            await click()
        },
    }

    constructor(
        private readonly record: (call: string) => void,
        private readonly document: VisitDocument
    ) {}

    url(): string {
        return this.document.url()
    }

    mainFrame(): { url(): string } {
        return this.document.mainFrame()
    }

    /** How many listeners are attached, of every event. */
    listening(): number {
        return this.listeners.length
    }

    /** Places an element's click on the page, at the point it answers. */
    place(click: () => Promise<void>): { x: number; y: number } {
        this.placed.push(click)
        return { x: this.placed.length - 1, y: 0 }
    }

    /**
     * Sends a request off the origin whose abort throws, as one the hold
     * cannot abort, which breaks the hold.
     */
    sendUnabortableRequest(): void {
        this.emit("request", {
            isInterceptResolutionHandled: (): boolean => false,
            url: (): string => "http://elsewhere.test/collect",
            abort: (): Promise<void> => {
                throw new Error("Request Interception is not enabled!")
            },
            method: (): string => "POST",
            resourceType: (): string => "fetch",
        })
    }

    async createCDPSession(): Promise<{
        connection(): FakeVisitPage["connection"]
        send(): Promise<{ targetInfo: { targetId: string } }>
        detach(): Promise<void>
    }> {
        this.record("createCDPSession")
        return {
            connection: () => this.connection,
            send: async () => ({ targetInfo: { targetId: "visit-page" } }),
            detach: async () => undefined,
        }
    }

    async setUserAgent(userAgent: string): Promise<void> {
        this.record(`setUserAgent ${userAgent}`)
    }

    async setExtraHTTPHeaders(headers: Record<string, string>): Promise<void> {
        this.record(`setExtraHTTPHeaders ${JSON.stringify(headers)}`)
    }

    async setCookie(...cookies: unknown[]): Promise<void> {
        this.record(`setCookie ${JSON.stringify(cookies)}`)
    }

    async setBypassServiceWorker(bypass: boolean): Promise<void> {
        this.record(`setBypassServiceWorker ${bypass}`)
    }

    async setRequestInterception(enabled: boolean): Promise<void> {
        this.record(`setRequestInterception ${enabled}`)
        if (enabled && this.interceptionFailure !== undefined) {
            throw this.interceptionFailure
        }
    }

    on(event: string, listener: PageListener): this {
        this.listeners.push({ event, listener, once: false })
        return this
    }

    once(event: string, listener: PageListener): this {
        this.listeners.push({ event, listener, once: true })
        return this
    }

    off(event: string, listener: PageListener): this {
        const index = this.listeners.findIndex(
            (entry) => entry.event === event && entry.listener === listener
        )
        if (index >= 0) {
            this.listeners.splice(index, 1)
        }
        return this
    }

    browserContext(): FakeVisitPage["context"] {
        return this.context
    }

    target(): FakeVisitPage["ownTarget"] {
        return this.ownTarget
    }

    isClosed(): boolean {
        return this.closed
    }

    /** Emits event with value to each listener of it, as the browser does. */
    emit(event: string, value?: unknown): void {
        for (const entry of this.listeners.filter((e) => e.event === event)) {
            if (entry.once) {
                this.off(event, entry.listener)
            }
            entry.listener(value)
        }
    }
}

const THRESHOLD_KEY = key(selectors.portfolioInsightsPage_alertThreshold)

/**
 * An instrument option as getAllHandles wraps it. Its Puppeteer element
 * answers the value property through a JSHandle, as a real option does, and
 * both accept the dispose the helper releases them with.
 */
class FakeOptionHandle implements IHandleWrapper {
    readonly value: string

    constructor(value: string) {
        this.value = value
    }

    getHandle(): ElementHandle {
        const element = {
            getProperty: async (propertyName: string) => {
                if (propertyName !== "value") {
                    return unexpected(
                        `getProperty ${propertyName} of an option`
                    )
                }
                return {
                    jsonValue: async () => this.value,
                    dispose: async () => undefined,
                }
            },
            dispose: async () => undefined,
        }
        return element as unknown as ElementHandle
    }

    toString(): string {
        return `option[${this.value}]`
    }
}

/**
 * A form control acquired through getHandle. Its Puppeteer element is in the
 * viewport at once, belongs to the visit's one page and dispatches through
 * it: a mouse click at its point as `click <key>`, or as `navigate <key>`
 * once a navigation wait has started, which the click then ends; a selection
 * as `selectOption <key>=<option>`; a write as `input <key>=<text>`, or, for
 * a credential, as `credential <key>=<text>` when the page's document is at
 * the origin the write requires, and as nothing when it is not.
 */
class FakeFieldHandle implements IHandleWrapper {
    private readonly target: string
    private readonly page: RecordingPageActions

    constructor(target: string, page: RecordingPageActions) {
        this.target = target
        this.page = page
    }

    getHandle(): ElementHandle {
        let navigating = false
        let navigated: () => void = () => undefined
        const click = async (): Promise<void> => {
            this.page.dispatched(
                `${navigating ? "navigate" : "click"} ${this.target}`
            )
            navigated()
        }
        const point = this.page.page.place(click)
        const element = {
            focus: async () => undefined,
            isIntersectingViewport: async () => true,
            clickablePoint: async () => point,
            select: async (option: string) => {
                this.page.dispatched(`selectOption ${this.target}=${option}`)
                return [option]
            },
            evaluate: async (
                _write: unknown,
                text: string,
                origin: string | null
            ) => {
                if (origin === null) {
                    this.page.dispatched(`input ${this.target}=${text}`)
                    return true
                }
                if (origin !== this.page.documentOrigin) {
                    return false
                }
                this.page.dispatched(`credential ${this.target}=${text}`)
                return true
            },
            frame: {
                waitForNavigation: () => {
                    navigating = true
                    return new Promise((resolve) => {
                        navigated = () => resolve(null)
                    })
                },
                page: () => this.page.page,
            },
            dispose: async () => undefined,
        }
        return element as unknown as ElementHandle
    }

    toString(): string {
        return this.target
    }
}

/**
 * Records every page action in order. The instrument options, the own
 * created output, the own row and its deleted-id output are present at once.
 * The visit bounds its element actions, so each one arrives as getHandle,
 * then as what the handle's element dispatches, recorded by the handle's
 * selector key; the selector and handle forms are never called. getHandle
 * hands out the field without calling the selector's select, so the element
 * check of an OriginBoundSelector does not run here; the helper's tests run
 * it on their fake page. Its document is at the origin of the last gotoPage
 * URL, or at landingOrigin once a redirect led there instead, and each
 * gotoPage reports the navigation of the main frame. The submit click sends
 * the frontend's create for the threshold last written from the main frame
 * at the document's origin, which a hold on the page continues, and then
 * brings the broker's 201 for it, carrying OWN_ID.
 */
class RecordingPageActions implements IPageActions {
    readonly calls: string[] = []
    readonly page = new FakeVisitPage((call) => this.calls.push(call), {
        url: () => this.documentUrl(),
        mainFrame: () => this.mainFrame,
    })
    /** The opaque origin of the blank page a new page starts on, at first. */
    documentOrigin = "null"
    private readonly mainFrame = { url: (): string => this.documentUrl() }
    /** the threshold text last written into the alert form */
    private threshold = ""
    private readonly present = new Set([
        selectors.portfolioInsightsPage_alertInstrumentOption.toString(),
        selectors.portfolioInsightsPage_createdAlert(MARKER).toString(),
        selectors.portfolioInsightsPage_alertRow(OWN_ID).toString(),
        selectors.portfolioInsightsPage_deletedAlert(OWN_ID).toString(),
    ])
    private readonly landingOrigin: string | undefined

    /** @param landingOrigin where every gotoPage ends, when not at its URL */
    constructor(landingOrigin?: string) {
        this.landingOrigin = landingOrigin
    }

    async isSelectorPresent(selector: ISelector): Promise<boolean> {
        this.calls.push(`isSelectorPresent ${key(selector)}`)
        return this.present.has(selector.toString())
    }

    async getAllHandles(selector: ISelector): Promise<IHandleWrapper[]> {
        this.calls.push(`getAllHandles ${key(selector)}`)
        return selector ===
            selectors.portfolioInsightsPage_alertInstrumentOption
            ? [new FakeOptionHandle(INSTRUMENT_ID)]
            : []
    }

    /** Leaves its property handle undisposed, so the visit never calls it. */
    async getPropertyHandle<Type = unknown>(): Promise<Type> {
        return unexpected("getPropertyHandle")
    }

    async getProperty<Type = unknown>(
        selector: ISelector,
        propertyName: string
    ): Promise<Type> {
        this.calls.push(`getProperty ${key(selector)} ${propertyName}`)
        if (
            selector.toString() !==
                selectors
                    .portfolioInsightsPage_createdAlert(MARKER)
                    .toString() ||
            propertyName !== "value"
        ) {
            return unexpected(`getProperty ${propertyName}`)
        }
        const value: unknown = OWN_ID
        return value as Type
    }

    async gotoPage(url: string): Promise<void> {
        this.calls.push(`gotoPage ${url}`)
        this.documentOrigin = this.landingOrigin ?? new URL(url).origin
        this.emit("framenavigated", this.mainFrame)
    }

    /** How many listeners are attached to the page, of every event. */
    listening(): number {
        return this.page.listening()
    }

    async input(): Promise<void> {
        return unexpected("input")
    }

    async selectOption(): Promise<void> {
        return unexpected("selectOption")
    }

    async click(): Promise<void> {
        return unexpected("click")
    }

    async navigate(): Promise<void> {
        return unexpected("navigate")
    }

    async endDtSession(): Promise<void> {
        this.calls.push("endDtSession")
    }

    async standardDelay(): Promise<void> {
        this.calls.push("standardDelay")
    }

    async shortDelay(): Promise<void> {
        this.calls.push("shortDelay")
    }

    async longDelay(): Promise<void> {
        this.calls.push("longDelay")
    }

    async setupPage(setup: (page: Page) => Promise<void>): Promise<void> {
        this.calls.push("setupPage")
        // pageSetup, the hold, the origin pin and the create watch call no
        // other page method, so this page serves them all, the same page
        // each time, as a visit's page is.
        await setup(this.page as unknown as Page)
    }

    async getHandle(selector: ISelector): Promise<IHandleWrapper> {
        this.calls.push(`getHandle ${key(selector)}`)
        return new FakeFieldHandle(key(selector), this)
    }

    /**
     * Records step, a click, selection or write an element dispatched. A
     * threshold write is kept for the create, and the submit click sends the
     * create's request and then emits its response, each to every listener
     * of its event.
     */
    dispatched(step: string): void {
        this.calls.push(step)
        const thresholdWrite = `input ${THRESHOLD_KEY}=`
        if (step.startsWith(thresholdWrite)) {
            this.threshold = step.slice(thresholdWrite.length)
        } else if (step === `click ${SUBMIT_KEY}`) {
            const response = this.createResponse()
            this.emit("request", response.request())
            this.emit("response", response)
        }
    }

    private emit(event: string, subject: unknown): void {
        this.page.emit(event, subject)
    }

    /** The URL of the page's document, about:blank before any gotoPage. */
    private documentUrl(): string {
        return this.documentOrigin === "null"
            ? "about:blank"
            : `${this.documentOrigin}/`
    }

    /**
     * The broker's 201 for the create the frontend posts from the main frame
     * at the document's origin, its body splicing in the threshold as an
     * unquoted token. Its request waits to be resolved, as an intercepted
     * one does, and a hold continues it.
     */
    private createResponse(): HTTPResponse {
        const head = JSON.stringify({
            type: "TARGET_PRICE",
            instrumentId: INSTRUMENT_ID,
            direction: "ABOVE",
        })
        const body = `${head.slice(0, -1)},"threshold":${this.threshold}}`
        const request = {
            isInterceptResolutionHandled: () => false,
            continue: async () => undefined,
            method: () => "POST",
            url: () => `${this.documentOrigin}/broker-service/v1/alerts`,
            isNavigationRequest: () => false,
            frame: () => this.mainFrame,
            postData: () => body,
            hasPostData: () => true,
            redirectChain: () => [],
        }
        const response = {
            url: () => `${this.documentOrigin}/broker-service/v1/alerts`,
            status: () => 201,
            request: () => request,
            text: async () => JSON.stringify({ id: OWN_ID }),
        }
        return response as unknown as HTTPResponse
    }

    async scrollIntoView(): Promise<void> {
        return unexpected("scrollIntoView")
    }

    async clickHandle(): Promise<void> {
        return unexpected("clickHandle")
    }

    async inputHandle(): Promise<void> {
        return unexpected("inputHandle")
    }

    async clearInput(): Promise<void> {
        return unexpected("clearInput")
    }

    async navigateHandle(): Promise<void> {
        return unexpected("navigateHandle")
    }

    async selectOptionHandle(): Promise<void> {
        return unexpected("selectOptionHandle")
    }

    async sleep(): Promise<void> {
        return unexpected("sleep")
    }

    async evaluate(): Promise<unknown> {
        return unexpected("evaluate")
    }

    async getInnerText(): Promise<string> {
        return unexpected("getInnerText")
    }
}

/**
 * A winston logger whose format records every entry as it is written, and
 * the error object of each entry that carries one.
 */
function recordingLogger(): {
    logger: Logger
    messages: string[]
    errors: unknown[]
} {
    const messages: string[] = []
    const errors: unknown[] = []
    const record = format((info) => {
        messages.push(`${info.level}: ${String(info.message)}`)
        if (info.error !== undefined) {
            errors.push(info.error)
        }
        return info
    })
    const logger = createLogger({
        level: "debug",
        format: record(),
        transports: [new transports.Console({ silent: true })],
    })
    return { logger, messages, errors }
}

/**
 * Holds the page of actions to origin, as the visit's setup does, logging
 * through logger as the hold would through the visit's, then forgets the
 * calls the hold recorded, so a test of run sees run's own only.
 */
async function heldToOrigin<T extends RecordingPageActions>(
    actions: T,
    origin: string = BASE_URL.origin,
    logger: Logger = recordingLogger().logger
): Promise<T> {
    await actions.setupPage((page) => holdPageToOrigin(page, origin, logger))
    actions.calls.length = 0
    return actions
}

/** Answers the flag read with the given state and fails any other request. */
function flagFetch(
    enabled: boolean,
    flagRequest: string = FLAG_REQUEST
): {
    fetchFn: typeof fetch
    requests: string[]
} {
    const requests: string[] = []
    const fetchFn: typeof fetch = async (input, init) => {
        const url = input instanceof Request ? input.url : String(input)
        const method = init?.method ?? "GET"
        requests.push(`${method} ${url}`)
        if (`${method} ${url}` !== flagRequest) {
            throw new Error(`Unexpected request [${method} ${url}]`)
        }
        return new Response(
            JSON.stringify({ id: "portfolio-insights-enabled", enabled }),
            { status: 200 }
        )
    }
    return { fetchFn, requests }
}

beforeEach(() => {
    mock.timers.enable({ apis: ["setTimeout"] })
})

afterEach(() => {
    mock.timers.reset()
})

test("run_flagOff_skipsBeforeGotoPage", async () => {
    const page = new RecordingPageActions()
    const { fetchFn, requests } = flagFetch(false)
    const { logger, messages } = recordingLogger()
    const visit = new PortfolioInsightsAlertVisit(
        "portfolio_insights_alert",
        BASE_URL,
        USER,
        { fetchFn }
    )

    await visit.run(page, logger)

    assert.deepEqual(
        { pageCalls: page.calls, requests, messages },
        {
            pageCalls: [],
            requests: [FLAG_REQUEST],
            messages: [
                "debug: Flag [portfolio-insights-enabled] is disabled",
                "info: Flag [portfolio-insights-enabled] is off, skipping portfolio insights visit",
            ],
        }
    )
})

test("run_flagOn_runsLoginLifecycleLogoutInOrder", async () => {
    const page = await heldToOrigin(new RecordingPageActions())
    // The hold's own listeners stay for the page's life, as setup left them.
    const holdListeners = page.listening()
    const { fetchFn, requests } = flagFetch(true)
    const { logger, messages } = recordingLogger()
    const visit = new PortfolioInsightsAlertVisit(
        "portfolio_insights_alert",
        BASE_URL,
        USER,
        { fetchFn, random: () => 0.5 }
    )

    await visit.run(page, logger)

    // The steps leave out presence checks, delays, and handle and property
    // lookups, among them the getHandle each bounded action acquires its
    // element with, and keep the user-visible actions and the session end in
    // order.
    const steps = page.calls.filter(
        (call) =>
            !call.startsWith("isSelectorPresent") &&
            !call.startsWith("getAllHandles") &&
            !call.startsWith("getProperty") &&
            !call.startsWith("getHandle") &&
            !call.endsWith("Delay")
    )
    // Both credentials are written on their elements, each only into a
    // document at the visit's origin, never through a logging page action,
    // and only once the page is confirmed held to that origin. The page is
    // handed over once to check its origin before the insights page opens
    // and once more for the alert's lifecycle, which pins it to the origin
    // and watches its create; once the visit ends, no listener but the
    // hold's is left.
    assert.deepEqual(
        {
            steps,
            requests,
            messages,
            listeners: page.listening() - holdListeners,
        },
        {
            steps: [
                "setupPage",
                "gotoPage http://easytrade.test/",
                `credential ${key(selectors.loginPage_username)}=test_visitor`,
                `credential ${key(selectors.loginPage_password)}=test-visitor-password`,
                `navigate ${key(selectors.loginPage_loginButton)}`,
                "setupPage",
                `navigate ${key(selectors.navigation_portfolioInsightsPage)}`,
                "setupPage",
                `selectOption ${key(selectors.portfolioInsightsPage_alertType)}=TARGET_PRICE`,
                `selectOption ${key(selectors.portfolioInsightsPage_alertInstrument)}=${INSTRUMENT_ID}`,
                `selectOption ${key(selectors.portfolioInsightsPage_alertDirection)}=ABOVE`,
                `input ${key(selectors.portfolioInsightsPage_alertThreshold)}=${MARKER}`,
                `click ${key(selectors.portfolioInsightsPage_alertSubmit)}`,
                `click ${key(selectors.portfolioInsightsPage_alertRowDelete(OWN_ID))}`,
                `click ${key(selectors.navigation_dropdownToggler)}`,
                `navigate ${key(selectors.navigation_logout)}`,
                "endDtSession",
                // The hold is checked once more after the session end.
                "setupPage",
            ],
            requests: [FLAG_REQUEST],
            messages: [
                "info: Going to EasyTrade frontend at [http://easytrade.test]",
                "info: Logging in as user [test_visitor]",
                "info: Opening portfolio insights page",
                `info: Created alert [${OWN_ID}] threshold [${MARKER}]`,
                `info: Deleted alert [${OWN_ID}] via ui`,
                "info: Logging out user [test_visitor]",
                "info: Attempting to end dynatrace session",
            ],
            listeners: 0,
        }
    )
})

// A redirect at the configured origin left the browser elsewhere: the visit
// fails with no credential written, with no session to close, and neither the
// error nor any line names where the browser ended up.
test("run_gotoPageLandsElsewhere_rejectsBeforeWritingCredentials", async () => {
    const elsewhere = "http://elsewhere.test"
    const page = await heldToOrigin(new RecordingPageActions(elsewhere))
    const { fetchFn, requests } = flagFetch(true)
    const { logger, messages } = recordingLogger()
    const visit = new PortfolioInsightsAlertVisit(
        "portfolio_insights_alert",
        BASE_URL,
        USER,
        { fetchFn, random: () => 0.5 }
    )

    const settled = await visit.run(page, logger).then(
        () => "resolved",
        (error: unknown) =>
            error instanceof Error
                ? `${error.name}: ${error.message}`
                : `not an error object: ${String(error)}`
    )

    assert.deepEqual(
        {
            settled,
            pageCalls: page.calls,
            requests,
            messages,
            exposed: [...messages, settled].filter((text) =>
                text.includes("elsewhere.test")
            ),
            urlInError: settled.includes(BASE_URL.hostname),
        },
        {
            settled: `Error: ${DOCUMENT_ORIGIN_UNVERIFIED}`,
            pageCalls: [
                "setupPage",
                "gotoPage http://easytrade.test/",
                `getHandle ${key(selectors.loginPage_username)}`,
            ],
            requests: [FLAG_REQUEST],
            messages: [
                "info: Going to EasyTrade frontend at [http://easytrade.test]",
                "info: Logging in as user [test_visitor]",
            ],
            exposed: [],
            urlInError: false,
        }
    )
})

// Each row puts a secret where a misconfigured EASYTRADE_URL could carry one,
// or breaks the origin shape the visit relies on.
const URL_SECRET = "s3cret-token-value"
const NOT_ORIGIN_URLS = [
    ["userAndPassword", `http://visitor:${URL_SECRET}@easytrade.test/`],
    ["usernameOnly", `http://${URL_SECRET}@easytrade.test/`],
    ["query", `http://easytrade.test/?token=${URL_SECRET}`],
    ["fragment", `http://easytrade.test/#${URL_SECRET}`],
    ["emptyQuery", "http://easytrade.test/?"],
    ["emptyFragment", "http://easytrade.test/#"],
    ["path", "http://easytrade.test/app"],
    ["nonHttpScheme", "ftp://easytrade.test/"],
] as const

/**
 * Calls one visit step with a URL it must refuse. Returns what it threw,
 * the page actions and requests it made, what it logged, and each of those
 * texts that shows the secret or any part of the URL.
 */
async function refuse(
    rawUrl: string,
    step: (
        visit: PortfolioInsightsAlertVisit,
        page: IPageActions,
        logger: Logger
    ) => Promise<void>
): Promise<Record<string, unknown>> {
    const page = new RecordingPageActions()
    const { fetchFn, requests } = flagFetch(true)
    const { logger, messages } = recordingLogger()
    const url = new URL(rawUrl)
    const visit = new PortfolioInsightsAlertVisit(
        "portfolio_insights_alert",
        url,
        USER,
        { fetchFn }
    )

    const outcome: unknown = await step(visit, page, logger).then(
        () => "resolved",
        (error: unknown) => error
    )

    const thrown = outcome instanceof Error ? outcome.message : outcome
    const exposed = [...messages, String(thrown)].filter(
        (text) =>
            text.includes(URL_SECRET) ||
            text.includes(rawUrl) ||
            text.includes(url.href) ||
            text.includes("easytrade.test")
    )
    return { thrown, pageCalls: page.calls, requests, messages, exposed }
}

const REFUSED = {
    thrown: "EASYTRADE_URL must be an http or https origin without credentials, path, query or fragment; portfolio insights visit not run",
    pageCalls: [],
    requests: [],
    messages: [],
    exposed: [],
}

for (const [scenario, rawUrl] of NOT_ORIGIN_URLS) {
    test(`run_urlNotCredentialFreeOrigin_throwsBeforeAnyRequest (${scenario})`, async () => {
        const refused = await refuse(rawUrl, (visit, page, logger) =>
            visit.run(page, logger)
        )

        assert.deepEqual(refused, REFUSED)
    })

    // The worker calls setup before run, so setup refuses the URL before the
    // page cookie takes its host and before setup logs anything.
    test(`setup_urlNotCredentialFreeOrigin_throwsBeforePageSetup (${scenario})`, async () => {
        const refused = await refuse(rawUrl, (visit, page, logger) =>
            visit.setup(page, logger)
        )

        assert.deepEqual(refused, REFUSED)
    })
}

// The EASYTRADE_URL values Compose and the Helm chart ship (the chart's with
// a port), and the https origin of a TLS-terminated EASYTRADE_URL the visit
// also accepts, are origins: setup holds the page to the origin, then sets
// the page cookie for their host, and run logs them exactly as configured
// and keeps them in every request.
const SHIPPED_ORIGINS = [
    ["compose", "http://reverse-proxy", "reverse-proxy"],
    [
        "helmWithPort",
        "http://easytrade-reverse-proxy:8080",
        "easytrade-reverse-proxy",
    ],
    ["https", "https://easytrade.example", "easytrade.example"],
] as const

for (const [scenario, origin, host] of SHIPPED_ORIGINS) {
    test(`setup_shippedOrigin_holdsPageToOriginThenSetsCookieForHost (${scenario})`, async () => {
        const page = new RecordingPageActions()
        const { logger, messages } = recordingLogger()
        const visit = new PortfolioInsightsAlertVisit(
            "portfolio_insights_alert",
            new URL(origin),
            USER
        )

        await visit.setup(page, logger)

        assert.deepEqual(
            { pageCalls: page.calls, messages },
            {
                pageCalls: [
                    "setupPage",
                    "createCDPSession",
                    "setBypassServiceWorker true",
                    "setRequestInterception true",
                    "setUserAgent loadgen-test",
                    'setExtraHTTPHeaders {"x-forwarded-for":"192.0.2.10"}',
                    `setCookie [{"name":"rxVisitor","value":"test-visitor-id","domain":"${host}","path":"/"}]`,
                ],
                messages: [
                    "info: Setting up page for user [test_visitor|192.0.2.10]",
                ],
            }
        )
    })

    test(`run_shippedOrigin_logsOriginAndOpensIt (${scenario})`, async () => {
        const page = await heldToOrigin(new RecordingPageActions(), origin)
        const flagRequest = `GET ${origin}/feature-flag-service/v1/flags/portfolio-insights-enabled`
        const { fetchFn, requests } = flagFetch(true, flagRequest)
        const { logger, messages } = recordingLogger()
        const visit = new PortfolioInsightsAlertVisit(
            "portfolio_insights_alert",
            new URL(origin),
            USER,
            { fetchFn, random: () => 0.5 }
        )

        await visit.run(page, logger)

        assert.deepEqual(
            {
                requests,
                firstMessage: messages[0],
                gotoCalls: page.calls.filter((call) =>
                    call.startsWith("gotoPage")
                ),
            },
            {
                requests: [flagRequest],
                firstMessage: `info: Going to EasyTrade frontend at [${origin}]`,
                gotoCalls: [`gotoPage ${origin}/`],
            }
        )
    })
}

// The page cannot be held to the origin: setup fails the visit with the
// hold's error, interception turned off again, before pageSetup touches the
// page and before run could navigate.
test("setup_pageCannotBeHeld_failsTheVisitBeforePageSetup", async () => {
    const failure = new Error("Protocol error (Fetch.enable): Target closed")
    const page = new RecordingPageActions()
    page.page.interceptionFailure = failure
    const { logger, messages } = recordingLogger()
    const visit = new PortfolioInsightsAlertVisit(
        "portfolio_insights_alert",
        BASE_URL,
        USER
    )

    await assert.rejects(visit.setup(page, logger), failure)

    assert.deepEqual(
        { pageCalls: page.calls, messages },
        {
            pageCalls: [
                "setupPage",
                "createCDPSession",
                "setBypassServiceWorker true",
                "setRequestInterception true",
                "setRequestInterception false",
            ],
            messages: [
                "info: Setting up page for user [test_visitor|192.0.2.10]",
            ],
        }
    )
})

// Without the hold on this page, for this origin, run neither opens the page
// nor logs in, and its error names no part of either origin. A suite rather
// than subtests, so the file's beforeEach mocks the clock once per row.
describe("run_pageNotHeldToOrigin_refusesBeforeGotoPage", () => {
    const rows: {
        scenario: string
        page: () => Promise<RecordingPageActions>
    }[] = [
        {
            scenario: "setupNeverRan",
            page: async () => new RecordingPageActions(),
        },
        {
            scenario: "heldToAnotherOrigin",
            page: () =>
                heldToOrigin(
                    new RecordingPageActions(),
                    "http://elsewhere.test"
                ),
        },
        {
            scenario: "pageClosedAfterTheHold",
            page: async () => {
                const actions = await heldToOrigin(new RecordingPageActions())
                actions.page.closed = true
                return actions
            },
        },
    ]
    for (const { scenario, page: open } of rows) {
        it(scenario, async () => {
            const page = await open()
            const { fetchFn, requests } = flagFetch(true)
            const { logger, messages } = recordingLogger()
            const visit = new PortfolioInsightsAlertVisit(
                "portfolio_insights_alert",
                BASE_URL,
                USER,
                { fetchFn, random: () => 0.5 }
            )

            const thrown = await visit.run(page, logger).then(
                () => "resolved",
                (error: unknown) =>
                    error instanceof Error ? error.message : String(error)
            )

            assert.deepEqual(
                { thrown, pageCalls: page.calls, requests, messages },
                {
                    thrown: PAGE_NOT_HELD_TO_ORIGIN,
                    pageCalls: ["setupPage"],
                    requests: [FLAG_REQUEST],
                    messages: [],
                }
            )
        })
    }
})

// The worker's order, setup then run on one page: the hold is in place, and
// confirmed, before the first navigation.
test("setupThenRun_workerOrder_holdsThePageBeforeGotoPage", async () => {
    const page = new RecordingPageActions()
    const { fetchFn } = flagFetch(true)
    const { logger } = recordingLogger()
    const visit = new PortfolioInsightsAlertVisit(
        "portfolio_insights_alert",
        BASE_URL,
        USER,
        { fetchFn, random: () => 0.5 }
    )

    await visit.setup(page, logger)
    await visit.run(page, logger)

    assert.deepEqual(
        page.calls.slice(
            0,
            page.calls.indexOf("gotoPage http://easytrade.test/") + 1
        ),
        [
            "setupPage",
            "createCDPSession",
            "setBypassServiceWorker true",
            "setRequestInterception true",
            "setUserAgent loadgen-test",
            'setExtraHTTPHeaders {"x-forwarded-for":"192.0.2.10"}',
            `setCookie [{"name":"rxVisitor","value":"test-visitor-id","domain":"easytrade.test","path":"/"}]`,
            "setupPage",
            "gotoPage http://easytrade.test/",
        ]
    )
})

const NAV_KEY = key(selectors.navigation_portfolioInsightsPage)
/** The home link, present while the navigation of a protected page is shown. */
const HOME_NAV_KEY = key(selectors.navigation_homePage)
/** The feature check's one DOM query of both links. */
const FEATURE_LOSS_KEY = key(featureLossPresence)
const SUBMIT_KEY = key(selectors.portfolioInsightsPage_alertSubmit)
const DROPDOWN_KEY = key(selectors.navigation_dropdownToggler)
const LOGOUT_KEY = key(selectors.navigation_logout)
const DELETE_OWN = `DELETE http://easytrade.test/broker-service/v1/alerts/${OWN_ID}`
const pageError = new Error("Execution context was destroyed")
const logoutError = new Error("Node is not clickable")
/** A TypeError, so the line naming its class differs from a plain Error's. */
const sessionEndError = new TypeError(
    "Cannot read properties of null (reading 'evaluate')"
)
const knownErrors = new Map<unknown, string>([
    [pageError, "pageError"],
    [logoutError, "logoutError"],
    [sessionEndError, "sessionEndError"],
])

/** Names a known error object, or another error by its message. */
function describeError(error: unknown): string {
    return (
        knownErrors.get(error) ??
        (error instanceof Error
            ? `Error: ${error.message}`
            : `not an error object: ${String(error)}`)
    )
}

type VisitScenario = {
    /**
     * selector keys present beyond RecordingPageActions' own; the feature-loss
     * query reads the home and Portfolio Insights link keys
     */
    present?: string[]
    /** selector keys never present */
    absent?: string[]
    /** `click <key>`, `navigate <key>` or `endDtSession` actions that throw */
    failing?: Map<string, Error>
    /** status of the API DELETE of the own alert; unset fails the request */
    deleteStatus?: number
}

/** RecordingPageActions with the presence and failures of one scenario. */
class ScenarioPageActions extends RecordingPageActions {
    private readonly scenario: VisitScenario

    constructor(scenario: VisitScenario) {
        super()
        this.scenario = scenario
    }

    override async isSelectorPresent(selector: ISelector): Promise<boolean> {
        const present = await super.isSelectorPresent(selector)
        const target = key(selector)
        if (target === FEATURE_LOSS_KEY) {
            // One query reads both links from the scenario's one page state.
            const shown = this.scenario.present ?? []
            return shown.includes(HOME_NAV_KEY) && !shown.includes(NAV_KEY)
        }
        if (this.scenario.absent?.includes(target)) {
            return false
        }
        return present || (this.scenario.present?.includes(target) ?? false)
    }

    /** Records step, then fails as the scenario has it fail. */
    override dispatched(step: string): void {
        super.dispatched(step)
        this.fail(step)
    }

    override async endDtSession(): Promise<void> {
        await super.endDtSession()
        this.fail("endDtSession")
    }

    private fail(action: string): void {
        const error = this.scenario.failing?.get(action)
        if (error !== undefined) {
            throw error
        }
    }
}

/** Answers the flag read with true and the own alert's DELETE with status. */
function enabledFetch(deleteStatus?: number): {
    fetchFn: typeof fetch
    requests: string[]
} {
    const requests: string[] = []
    const fetchFn: typeof fetch = async (input, init) => {
        const url = input instanceof Request ? input.url : String(input)
        const request = `${init?.method ?? "GET"} ${url}`
        requests.push(request)
        if (request === FLAG_REQUEST) {
            return new Response(
                JSON.stringify({
                    id: "portfolio-insights-enabled",
                    enabled: true,
                }),
                { status: 200 }
            )
        }
        if (request === DELETE_OWN && deleteStatus !== undefined) {
            return new Response(null, { status: deleteStatus })
        }
        throw new Error(`Unexpected request [${request}]`)
    }
    return { fetchFn, requests }
}

const OPENING = [
    "info: Going to EasyTrade frontend at [http://easytrade.test]",
    "info: Logging in as user [test_visitor]",
    "info: Opening portfolio insights page",
]
const CREATED = `info: Created alert [${OWN_ID}] threshold [${MARKER}]`
const UNCONFIRMED = `warn: Create unconfirmed threshold [${MARKER}], outcome unknown`
const CLOSING = [
    "info: Logging out user [test_visitor]",
    "info: Attempting to end dynatrace session",
]
const CLOSED = [
    `click ${DROPDOWN_KEY}`,
    `navigate ${LOGOUT_KEY}`,
    "endDtSession",
]
/** Names sessionEndError by its class only, never by its message. */
const SESSION_END_FAILED =
    "warn: Ending the dynatrace session failed after the logout failed: error [TypeError]"

const visitRows: {
    name: string
    scenario: VisitScenario
    expected: {
        /** "resolved", or the rejection as describeError names it */
        settled: string
        requests: string[]
        messages: string[]
        errors: string[]
        /** the logout and session-end actions, in order */
        closed: string[]
    }
}[] = [
    {
        name: "deletedViaApi_resolves",
        scenario: {
            absent: [key(selectors.portfolioInsightsPage_deletedAlert(OWN_ID))],
            deleteStatus: 204,
        },
        expected: {
            settled: "resolved",
            requests: [FLAG_REQUEST, DELETE_OWN],
            messages: [
                ...OPENING,
                CREATED,
                `info: Deleted alert [${OWN_ID}] via api`,
                ...CLOSING,
            ],
            errors: [],
            closed: CLOSED,
        },
    },
    {
        name: "alreadyAbsent_resolves",
        scenario: {
            absent: [key(selectors.portfolioInsightsPage_deletedAlert(OWN_ID))],
            deleteStatus: 404,
        },
        expected: {
            settled: "resolved",
            requests: [FLAG_REQUEST, DELETE_OWN],
            messages: [
                ...OPENING,
                CREATED,
                `info: Alert [${OWN_ID}] already absent`,
                ...CLOSING,
            ],
            errors: [],
            closed: CLOSED,
        },
    },
    {
        name: "leftInPlace_rejectsAfterClosingSession",
        scenario: {
            absent: [key(selectors.portfolioInsightsPage_deletedAlert(OWN_ID))],
            deleteStatus: 500,
        },
        expected: {
            settled: `Error: Owned alert outcome [left_in_place]: alert [${OWN_ID}] not deleted, status [500]`,
            requests: [FLAG_REQUEST, DELETE_OWN],
            messages: [
                ...OPENING,
                CREATED,
                `warn: Alert [${OWN_ID}] left in place: 500`,
                ...CLOSING,
            ],
            errors: [],
            closed: CLOSED,
        },
    },
    {
        name: "createUnconfirmed_rejectsAfterClosingSession",
        scenario: {
            absent: [key(selectors.portfolioInsightsPage_createdAlert(MARKER))],
        },
        expected: {
            settled: `Error: Owned alert outcome [unconfirmed]: create of threshold [${MARKER}] not confirmed`,
            requests: [FLAG_REQUEST],
            messages: [...OPENING, UNCONFIRMED, ...CLOSING],
            errors: [],
            closed: CLOSED,
        },
    },
    {
        name: "featureLostAtNavigation_notSubmittedRejectsAfterClosingSession",
        scenario: {
            present: [HOME_NAV_KEY],
            failing: new Map([[`navigate ${NAV_KEY}`, pageError]]),
        },
        expected: {
            settled:
                "Error: Owned alert outcome [not_submitted]: no alert was submitted",
            requests: [FLAG_REQUEST],
            messages: [
                ...OPENING,
                "warn: Portfolio insights page unavailable, no alert created",
                ...CLOSING,
            ],
            errors: ["pageError"],
            closed: CLOSED,
        },
    },
    // An error page replaced the whole layout, the flag still on: the
    // navigation's own error fails the visit, and no line claims the feature
    // was lost.
    {
        name: "navigationGoneAtNavigation_rejectsWithPageErrorAfterClosingSession",
        scenario: { failing: new Map([[`navigate ${NAV_KEY}`, pageError]]) },
        expected: {
            settled: "pageError",
            requests: [FLAG_REQUEST],
            messages: [...OPENING, ...CLOSING],
            errors: [],
            closed: CLOSED,
        },
    },
    {
        name: "featureLostAtSubmit_unconfirmedRejectsAfterClosingSession",
        scenario: {
            present: [HOME_NAV_KEY],
            failing: new Map([[`click ${SUBMIT_KEY}`, pageError]]),
        },
        expected: {
            settled: `Error: Owned alert outcome [unconfirmed]: create of threshold [${MARKER}] not confirmed`,
            requests: [FLAG_REQUEST],
            messages: [...OPENING, UNCONFIRMED, ...CLOSING],
            errors: ["pageError"],
            closed: CLOSED,
        },
    },
    {
        name: "unrelatedLifecycleError_rejectsWithItAfterClosingSession",
        scenario: {
            present: [HOME_NAV_KEY, NAV_KEY],
            failing: new Map([[`click ${SUBMIT_KEY}`, pageError]]),
        },
        expected: {
            settled: "pageError",
            requests: [FLAG_REQUEST],
            messages: [...OPENING, UNCONFIRMED, ...CLOSING],
            errors: ["pageError"],
            closed: CLOSED,
        },
    },
    {
        name: "logoutThrowsAfterLifecycleError_keepsLifecycleError",
        scenario: {
            present: [HOME_NAV_KEY, NAV_KEY],
            failing: new Map([
                [`click ${SUBMIT_KEY}`, pageError],
                [`click ${DROPDOWN_KEY}`, logoutError],
            ]),
        },
        expected: {
            settled: "pageError",
            requests: [FLAG_REQUEST],
            messages: [
                ...OPENING,
                UNCONFIRMED,
                ...CLOSING,
                "warn: Closing the session after a failed visit failed",
            ],
            errors: ["pageError", "logoutError"],
            closed: [`click ${DROPDOWN_KEY}`, "endDtSession"],
        },
    },
    {
        name: "logoutThrowsAfterCleanLifecycle_rejectsWithLogoutError",
        scenario: {
            failing: new Map([[`click ${DROPDOWN_KEY}`, logoutError]]),
        },
        expected: {
            settled: "logoutError",
            requests: [FLAG_REQUEST],
            messages: [
                ...OPENING,
                CREATED,
                `info: Deleted alert [${OWN_ID}] via ui`,
                ...CLOSING,
            ],
            errors: [],
            closed: [`click ${DROPDOWN_KEY}`, "endDtSession"],
        },
    },
    // The session end still runs after the failed logout, and its own failure
    // is logged by its class while the logout's error fails the visit.
    {
        name: "logoutAndSessionEndThrowAfterCleanLifecycle_rejectsWithLogoutError",
        scenario: {
            failing: new Map<string, Error>([
                [`click ${DROPDOWN_KEY}`, logoutError],
                ["endDtSession", sessionEndError],
            ]),
        },
        expected: {
            settled: "logoutError",
            requests: [FLAG_REQUEST],
            messages: [
                ...OPENING,
                CREATED,
                `info: Deleted alert [${OWN_ID}] via ui`,
                ...CLOSING,
                SESSION_END_FAILED,
            ],
            errors: ["sessionEndError"],
            closed: [`click ${DROPDOWN_KEY}`, "endDtSession"],
        },
    },
    {
        name: "logoutAndSessionEndThrowAfterLifecycleError_keepsLifecycleError",
        scenario: {
            present: [HOME_NAV_KEY, NAV_KEY],
            failing: new Map<string, Error>([
                [`click ${SUBMIT_KEY}`, pageError],
                [`click ${DROPDOWN_KEY}`, logoutError],
                ["endDtSession", sessionEndError],
            ]),
        },
        expected: {
            settled: "pageError",
            requests: [FLAG_REQUEST],
            messages: [
                ...OPENING,
                UNCONFIRMED,
                ...CLOSING,
                SESSION_END_FAILED,
                "warn: Closing the session after a failed visit failed",
            ],
            errors: ["pageError", "sessionEndError", "logoutError"],
            closed: [`click ${DROPDOWN_KEY}`, "endDtSession"],
        },
    },
    {
        name: "sessionEndThrowsAfterCleanLifecycle_rejectsWithSessionEndError",
        scenario: {
            failing: new Map([["endDtSession", sessionEndError]]),
        },
        expected: {
            settled: "sessionEndError",
            requests: [FLAG_REQUEST],
            messages: [
                ...OPENING,
                CREATED,
                `info: Deleted alert [${OWN_ID}] via ui`,
                ...CLOSING,
            ],
            errors: [],
            closed: CLOSED,
        },
    },
]

// A suite rather than subtests, so the file's beforeEach mocks the clock
// once per row.
describe("run_lifecycleScenario_closesSessionThenSettles", () => {
    for (const row of visitRows) {
        it(row.name, async () => {
            const page = await heldToOrigin(
                new ScenarioPageActions(row.scenario)
            )
            const { fetchFn, requests } = enabledFetch(
                row.scenario.deleteStatus
            )
            const { logger, messages, errors } = recordingLogger()
            const visit = new PortfolioInsightsAlertVisit(
                "portfolio_insights_alert",
                BASE_URL,
                USER,
                { fetchFn, random: () => 0.5 }
            )

            const settled = await visit.run(page, logger).then(
                () => "resolved",
                (error: unknown) => describeError(error)
            )

            assert.deepEqual(
                {
                    settled,
                    requests,
                    messages,
                    errors: errors.map(describeError),
                    closed: page.calls.filter(
                        (call) =>
                            call === `click ${DROPDOWN_KEY}` ||
                            call === `navigate ${LOGOUT_KEY}` ||
                            call === "endDtSession"
                    ),
                },
                row.expected
            )
        })
    }
})

/** The one line the hold writes when it breaks, naming no URL or origin. */
const HOLD_BROKEN =
    "warn: Portfolio insights page hold broken; closing its browser context"
const ABORT_ERROR = "Error: Request Interception is not enabled!"
const DELETE_KEY = key(selectors.portfolioInsightsPage_alertRowDelete(OWN_ID))

/**
 * RecordingPageActions whose page, at one step, sends a request off the
 * origin that the hold cannot abort, so the hold breaks there. Its page
 * actions keep working after the break closed the page's browser context,
 * as no real page's do.
 */
class HoldBreakingPageActions extends RecordingPageActions {
    private readonly breakAt: string

    /** @param breakAt `gotoPage`, `endDtSession`, or a step an element dispatches */
    constructor(breakAt: string) {
        super()
        this.breakAt = breakAt
    }

    override async gotoPage(url: string): Promise<void> {
        await super.gotoPage(url)
        this.reach("gotoPage")
    }

    override dispatched(step: string): void {
        super.dispatched(step)
        this.reach(step)
    }

    override async endDtSession(): Promise<void> {
        await super.endDtSession()
        this.reach("endDtSession")
    }

    private reach(step: string): void {
        if (step === this.breakAt) {
            this.page.sendUnabortableRequest()
        }
    }
}

// Wherever the hold breaks, the visit fails with PAGE_NOT_HELD_TO_ORIGIN and
// writes no credential after the break: before the login, the login refuses
// the first write; later, the check after the session end fails the visit,
// which the session end's own swallowed errors could not. The break closes
// the visit's browser context once and logs one line. A suite rather than
// subtests, so the file's beforeEach mocks the clock once per row.
describe("run_holdBreaks_failsTheVisitWithPageNotHeld", () => {
    const rows: {
        scenario: string
        breakAt: string
        written: string[]
        afterBreak: string[]
        messages: string[]
    }[] = [
        {
            scenario: "beforeTheLogin",
            breakAt: "gotoPage",
            written: [],
            afterBreak: [],
            messages: [OPENING[0], HOLD_BROKEN, OPENING[1]],
        },
        {
            scenario: "duringTheLifecycle",
            breakAt: `click ${SUBMIT_KEY}`,
            written: [
                `credential ${key(selectors.loginPage_username)}=test_visitor`,
                `credential ${key(selectors.loginPage_password)}=test-visitor-password`,
            ],
            afterBreak: [`click ${DELETE_KEY}`, ...CLOSED, "setupPage"],
            messages: [
                ...OPENING,
                HOLD_BROKEN,
                CREATED,
                `info: Deleted alert [${OWN_ID}] via ui`,
                ...CLOSING,
            ],
        },
        {
            scenario: "afterTheLogout",
            breakAt: "endDtSession",
            written: [
                `credential ${key(selectors.loginPage_username)}=test_visitor`,
                `credential ${key(selectors.loginPage_password)}=test-visitor-password`,
            ],
            afterBreak: ["setupPage"],
            messages: [
                ...OPENING,
                CREATED,
                `info: Deleted alert [${OWN_ID}] via ui`,
                ...CLOSING,
                HOLD_BROKEN,
            ],
        },
    ]
    for (const row of rows) {
        it(row.scenario, async () => {
            const { logger, messages, errors } = recordingLogger()
            const page = await heldToOrigin(
                new HoldBreakingPageActions(row.breakAt),
                BASE_URL.origin,
                logger
            )
            const { fetchFn } = flagFetch(true)
            const visit = new PortfolioInsightsAlertVisit(
                "portfolio_insights_alert",
                BASE_URL,
                USER,
                { fetchFn, random: () => 0.5 }
            )

            const settled = await visit.run(page, logger).then(
                () => "resolved",
                (error: unknown) => describeError(error)
            )

            const broke = page.calls.indexOf("browserContext.close")
            assert.deepEqual(
                {
                    settled,
                    written: page.calls.filter((call) =>
                        call.startsWith("credential ")
                    ),
                    contextCloses: page.calls.filter(
                        (call) => call === "browserContext.close"
                    ).length,
                    afterBreak: page.calls
                        .slice(broke + 1)
                        .filter(
                            (call) =>
                                !call.startsWith("isSelectorPresent") &&
                                !call.startsWith("getAllHandles") &&
                                !call.startsWith("getProperty") &&
                                !call.startsWith("getHandle") &&
                                !call.endsWith("Delay")
                        ),
                    messages,
                    errors: errors.map(describeError),
                },
                {
                    settled: `Error: ${PAGE_NOT_HELD_TO_ORIGIN}`,
                    written: row.written,
                    contextCloses: 1,
                    afterBreak: row.afterBreak,
                    messages: row.messages,
                    errors: [ABORT_ERROR],
                }
            )
        })
    }
})

/**
 * The submit button as a Puppeteer element that never intersects the
 * viewport. Like Puppeteer's element handle it refuses every call once
 * disposed.
 */
class OffscreenElement {
    /** resolves once the element is focused, as an action on it starts */
    readonly focused: Promise<void>
    private disposed = false
    private markFocused: () => void = () => undefined

    constructor() {
        this.focused = new Promise((resolve) => {
            this.markFocused = resolve
        })
    }

    async focus(): Promise<void> {
        this.use()
        this.markFocused()
    }

    async isIntersectingViewport(): Promise<boolean> {
        this.use()
        return false
    }

    async dispose(): Promise<void> {
        this.disposed = true
    }

    private use(): void {
        if (this.disposed) {
            throw new Error("Attempted to use disposed CdpElementHandle.")
        }
    }
}

/** The handle of the offscreen submit button. */
class OffscreenHandle implements IHandleWrapper {
    readonly element = new OffscreenElement()

    getHandle(): ElementHandle {
        return this.element as unknown as ElementHandle
    }

    toString(): string {
        return SUBMIT_KEY
    }
}

/**
 * ScenarioPageActions whose submit button never scrolls into view, so the
 * bounded click on it waits for it until its deadline.
 */
class OffscreenSubmitPageActions extends ScenarioPageActions {
    readonly submit = new OffscreenHandle()

    override async getHandle(selector: ISelector): Promise<IHandleWrapper> {
        const handle = await super.getHandle(selector)
        return key(selector) === SUBMIT_KEY ? this.submit : handle
    }
}

test("run_submitNeverInViewport_failsAtDeadlineAfterClosingSession", async () => {
    // The navigation is shown with the Portfolio Insights link, so the stall
    // is no loss of the feature.
    const page = await heldToOrigin(
        new OffscreenSubmitPageActions({
            present: [HOME_NAV_KEY, NAV_KEY],
        })
    )
    const { fetchFn } = enabledFetch()
    const { logger, messages, errors } = recordingLogger()
    const visit = new PortfolioInsightsAlertVisit(
        "portfolio_insights_alert",
        BASE_URL,
        USER,
        { fetchFn, random: () => 0.5 }
    )
    const describeSettled = (error: unknown): string =>
        error instanceof Error
            ? `${error.name}: ${error.message}`
            : `not an error object: ${String(error)}`
    let settled = "pending"
    const run = visit.run(page, logger).then(
        () => {
            settled = "resolved"
        },
        (error: unknown) => {
            settled = describeSettled(error)
        }
    )

    await Promise.race([page.submit.element.focused, run])
    mock.timers.tick(PAGE_ACTION_TIMEOUT_MS - 1)
    await new Promise((resolve) => setImmediate(resolve))
    const beforeDeadline = settled
    mock.timers.tick(1)
    await run

    const timeout = `TimeoutError: Page action [click] on [${SUBMIT_KEY}] did not finish within [${PAGE_ACTION_TIMEOUT_MS}] ms`
    assert.deepEqual(
        {
            beforeDeadline,
            settled,
            messages,
            errors: errors.map(describeSettled),
            submitted: page.calls.includes(`click ${SUBMIT_KEY}`),
            closed: page.calls.filter(
                (call) =>
                    call === `click ${DROPDOWN_KEY}` ||
                    call === `navigate ${LOGOUT_KEY}` ||
                    call === "endDtSession"
            ),
        },
        {
            beforeDeadline: "pending",
            settled: timeout,
            messages: [...OPENING, UNCONFIRMED, ...CLOSING],
            errors: [timeout],
            submitted: false,
            closed: CLOSED,
        }
    )
})

// The provider constructs the visit with three arguments, so the run must
// fall back to the global fetch and Math.random captured at construction.
test("constructor_depsOmitted_usesGlobalFetchAndMathRandom", async (t) => {
    const page = await heldToOrigin(new RecordingPageActions())
    const { fetchFn, requests } = flagFetch(true)
    t.mock.method(globalThis, "fetch", fetchFn)
    t.mock.method(Math, "random", () => 0.5)
    const { logger } = recordingLogger()
    const visit = new PortfolioInsightsAlertVisit(
        "portfolio_insights_alert",
        BASE_URL,
        USER
    )

    await visit.run(page, logger)

    const thresholdInput = `input ${key(selectors.portfolioInsightsPage_alertThreshold)}=`
    assert.deepEqual(
        {
            requests,
            threshold: page.calls.filter((call) =>
                call.startsWith(thresholdInput)
            ),
        },
        {
            requests: [FLAG_REQUEST],
            threshold: [`${thresholdInput}${MARKER}`],
        }
    )
})

// The provider's dispatch to this visit is tested here, with the visit it
// builds, because provider/ has no test file of its own.
test("getRegularProviderFunction_portfolioInsightsAlert_buildsVisitWithConfigUrlAndUser", (t) => {
    t.mock.method(Math, "random", () => 0)
    const config: Config = {
        concurrent_visits: 1,
        concurrent_browsers: 1,
        browserTimeToLiveMinutes: 60,
        logLevel: "info",
        rareVisitsIntervalMinutes: 30,
        headlessMode: "headless",
        visitsConfig: {
            depositMinValue: 500,
            depositMaxValue: 1500,
            assetSellRatio: 0.1,
            withdrawMinValue: 500,
            transactionMinDuration: 1,
            transactionMaxDuration: 24,
            easytradeUrl: BASE_URL,
        },
        providerConfig: { type: "constant" },
        regularVisitsWeights: {
            deposit_and_buy_success: 1,
            deposit_and_long_buy_error: 1,
            deposit_and_long_buy_success: 1,
            deposit_and_long_buy_timeout: 1,
            long_sell_error: 1,
            long_sell_success: 1,
            long_sell_timeout: 1,
            sell_and_withdraw_success: 1,
            portfolio_insights_alert: 1,
        },
    }

    const visit = getRegularProviderFunction(config)("portfolio_insights_alert")

    assert.ok(visit instanceof PortfolioInsightsAlertVisit)
    assert.deepEqual(
        { name: visit.getName(), url: visit.url, user: visit.user },
        {
            name: "portfolio_insights_alert",
            url: BASE_URL,
            user: getRandomUser(),
        }
    )
})
