/* global document, Image, WebSocket */
// Unit tests of how portfolio-insights-page-check.mjs contains the browser
// that types the fixture's credentials: it never runs as root and never
// turns Chrome's sandbox off; `browserLaunchOptions` sends every request but
// one for the app's own host and port to the check's deny proxy, and lets no
// other host resolve; the deny proxy, on its port of 127.0.0.1 and ::1,
// refuses every request it gets and keeps only their kinds; and
// `verifyEgressIsolation` proves the containment, in a real Chrome, before
// any login, failing the setup when it does not hold, with no probe sent to
// a listener the check does not own.
//
// The deny proxy and Chrome run for real, on loopback addresses only, so no
// request leaves the host; every other dependency is a stand-in the test
// settles. No test sleeps: each waits only for the event it asserts on.
//
// Run from src/loadgen, with the other verification suites, as
//
//     node --test "verification/**/*.test.mjs"
import assert from "node:assert/strict"
import { once } from "node:events"
import { createServer, request as httpRequest } from "node:http"
import { connect, createServer as createNetServer } from "node:net"
import { test } from "node:test"
import puppeteer from "puppeteer"

import {
    SANDBOX_DISABLING_FLAGS,
    browserLaunchOptions,
    isolationProbes,
    launchBrowser,
    requireNonRootUser,
    requireSandboxedProcess,
    startDenyProxy,
    verifyEgressIsolation,
} from "./portfolio-insights-page-check.mjs"

const PROXY_PORT = 41000
const ROOT_REFUSAL =
    "the check is running as root, where Chrome's sandbox does not run, and it never disables the sandbox: run it as a non-root user"
const DENIED_BODY =
    "Refused by the page check's deny proxy: the browser reaches only the app.\n"
/** Assembled at run time, so no scanner takes it for a credential. */
const CANARY = ["pi", "egress", "canary", "7d41"].join("-")
const NONE_DENIED = { request: 0, connect: 0, upgrade: 0, clientError: 0 }
/** Deadline of the self-test in the tests that run Chrome. */
const CHROME_ISOLATION_TIMEOUT_MS = 20_000
/** The attempts the deny proxy makes at a port it holds on both addresses. */
const LISTEN_ATTEMPTS = 8

/** Whether this host has the IPv6 loopback address, ::1, to listen on. */
async function hasIpv6Loopback() {
    const server = createNetServer()
    try {
        server.listen(0, "::1")
        await once(server, "listening")
    } catch (error) {
        if (["EADDRNOTAVAIL", "EAFNOSUPPORT"].includes(error.code)) {
            return false
        }
        throw error
    }
    server.close()
    return true
}

/** The skip reason of a case that needs ::1, on a host that lacks it. */
const NO_IPV6_LOOPBACK =
    !(await hasIpv6Loopback()) && "this host has no IPv6 loopback address"

/** Whether `arg` is, or sets, one of Chrome's sandbox-disabling switches. */
function disablesSandbox(arg) {
    return SANDBOX_DISABLING_FLAGS.includes(arg.split("=", 1)[0])
}

test("browserLaunchOptions_appOrigin_sendsAllButTheAppToTheDenyProxy", async (t) => {
    const rows = [
        {
            scenario: "dnsNameWithPort",
            baseUrl: "http://localhost:20460",
            bypass: "localhost:20460",
            rules: "MAP * ~NOTFOUND , EXCLUDE 127.0.0.1 , EXCLUDE localhost",
        },
        {
            scenario: "httpDefaultPort",
            baseUrl: "http://easytrade.test",
            bypass: "easytrade.test:80",
            rules: "MAP * ~NOTFOUND , EXCLUDE 127.0.0.1 , EXCLUDE easytrade.test",
        },
        {
            scenario: "httpsDefaultPort",
            baseUrl: "https://easytrade.test",
            bypass: "easytrade.test:443",
            rules: "MAP * ~NOTFOUND , EXCLUDE 127.0.0.1 , EXCLUDE easytrade.test",
        },
        {
            scenario: "httpsOtherPort",
            baseUrl: "https://easytrade.test:8443",
            bypass: "easytrade.test:8443",
            rules: "MAP * ~NOTFOUND , EXCLUDE 127.0.0.1 , EXCLUDE easytrade.test",
        },
        {
            scenario: "ipv4OfTheProxy",
            baseUrl: "http://127.0.0.1:20460",
            bypass: "127.0.0.1:20460",
            rules: "MAP * ~NOTFOUND , EXCLUDE 127.0.0.1",
        },
        {
            scenario: "otherIpv4",
            baseUrl: "http://10.1.2.3:8080",
            bypass: "10.1.2.3:8080",
            rules: "MAP * ~NOTFOUND , EXCLUDE 127.0.0.1 , EXCLUDE 10.1.2.3",
        },
        {
            scenario: "ipv6WithPort",
            baseUrl: "http://[::1]:20460",
            bypass: "[::1]:20460",
            rules: "MAP * ~NOTFOUND , EXCLUDE 127.0.0.1 , EXCLUDE ::1",
        },
        {
            scenario: "ipv6DefaultPort",
            baseUrl: "http://[FD00::5]",
            bypass: "[fd00::5]:80",
            rules: "MAP * ~NOTFOUND , EXCLUDE 127.0.0.1 , EXCLUDE fd00::5",
        },
    ]
    for (const { scenario, baseUrl, bypass, rules } of rows) {
        await t.test(scenario, () => {
            const options = browserLaunchOptions(baseUrl, PROXY_PORT)

            assert.deepEqual(options, {
                headless: true,
                args: [
                    `--proxy-server=http://127.0.0.1:${PROXY_PORT}`,
                    `--proxy-bypass-list=<-loopback>;${bypass}`,
                    `--host-resolver-rules=${rules}`,
                    "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
                ],
                protocolTimeout: options.protocolTimeout,
                waitForInitialPage: false,
            })
            assert.ok(
                Number.isFinite(options.protocolTimeout) &&
                    options.protocolTimeout > 0
            )
            assert.deepEqual(options.args.filter(disablesSandbox), [])
        })
    }
})

test("browserLaunchOptions_inputChromeCannotTake_throws", async (t) => {
    const rows = [
        {
            scenario: "notHttp",
            baseUrl: "ftp://easytrade.test",
            proxyPort: PROXY_PORT,
            error: {
                name: "TypeError",
                message: "the app's URL must be http or https, not ftp:",
            },
        },
        ...[
            ["hostWithBypassSeparator", "a;b.test"],
            ["hostWithRuleSeparator", "a,b.test"],
            ["hostWithWildcard", "*.test"],
        ].map(([scenario, host]) => ({
            scenario,
            baseUrl: `http://${host}:20460`,
            proxyPort: PROXY_PORT,
            error: {
                name: "TypeError",
                message:
                    "the app's host is neither a DNS name nor an IP address, so it cannot be passed to Chrome",
            },
        })),
        ...[
            [0, "0"],
            [65536, "65536"],
            [1.5, "1.5"],
            [Number.NaN, "NaN"],
            ["41000", "a string of 5 characters"],
        ].map(([proxyPort, described]) => ({
            scenario: `proxyPort${described.replace(/\W/g, "")}`,
            baseUrl: "http://localhost:20460",
            proxyPort,
            error: {
                name: "RangeError",
                message: `the deny proxy's port must be an integer from 1 to 65535, not ${described}`,
            },
        })),
    ]
    for (const { scenario, baseUrl, proxyPort, error } of rows) {
        await t.test(scenario, () => {
            assert.throws(() => browserLaunchOptions(baseUrl, proxyPort), error)
        })
    }
})

test("requireNonRootUser_uid_refusesRootOnly", async (t) => {
    const rows = [
        { scenario: "root", uid: 0, refused: true },
        { scenario: "firstUser", uid: 1, refused: false },
        { scenario: "ordinaryUser", uid: 1000, refused: false },
        { scenario: "noUserIds", uid: undefined, refused: false },
    ]
    for (const { scenario, uid, refused } of rows) {
        await t.test(scenario, () => {
            if (refused) {
                assert.throws(() => requireNonRootUser(uid), {
                    message: ROOT_REFUSAL,
                })
            } else {
                assert.doesNotThrow(() => requireNonRootUser(uid))
            }
        })
    }
})

test("launchBrowser_runAsRoot_refusesBeforeTheProxyOrBrowserStarts", async (t) => {
    const own = Object.getOwnPropertyDescriptor(process, "getuid")
    process.getuid = () => 0
    t.after(() => {
        if (own === undefined) {
            delete process.getuid
        } else {
            Object.defineProperty(process, "getuid", own)
        }
    })
    const state = { browser: null, proxy: null, sessions: [] }

    await assert.rejects(launchBrowser(state, "http://localhost:20460"), {
        message: ROOT_REFUSAL,
    })

    assert.equal(state.proxy, null)
    assert.equal(state.browser, null)
})

test("requireSandboxedProcess_spawnargs_refusesEverySandboxDisablingFlag", async (t) => {
    const clean = ["--headless", "--proxy-server=http://127.0.0.1:41000"]
    const rows = [
        { scenario: "sandboxed", spawnargs: clean, message: null },
        ...SANDBOX_DISABLING_FLAGS.map((flag) => ({
            scenario: flag,
            spawnargs: [...clean, flag],
            message: `the browser started with ${flag}, which turn its sandbox off`,
        })),
        {
            scenario: "flagWithValue",
            spawnargs: [...clean, "--no-sandbox=1", "--disable-gpu-sandbox"],
            message:
                "the browser started with --no-sandbox=1, --disable-gpu-sandbox, which turn its sandbox off",
        },
    ]
    for (const { scenario, spawnargs, message } of rows) {
        await t.test(scenario, () => {
            const browser = { process: () => ({ spawnargs }) }
            if (message === null) {
                assert.doesNotThrow(() => requireSandboxedProcess(browser))
            } else {
                assert.throws(() => requireSandboxedProcess(browser), {
                    message,
                })
            }
        })
    }
    await t.test("noProcess", () => {
        assert.throws(() => requireSandboxedProcess({ process: () => null }), {
            message:
                "the browser has no process whose flags the check can confirm",
        })
    })
})

/** Starts a deny proxy for test `t`, closed once the test ends. */
async function denyProxy(t) {
    const proxy = await startDenyProxy()
    t.after(() => proxy.close())
    return proxy
}

/**
 * Sends one request to the server on `port` of `host`, 127.0.0.1 unless
 * given, its target as given, and settles with the status and body of its
 * answer.
 */
async function send(
    port,
    { host = "127.0.0.1", method = "GET", path, headers = {}, body }
) {
    const request = httpRequest({
        host,
        port,
        method,
        path,
        headers,
        agent: false,
    })
    request.end(body)
    const [response] = await once(request, "response")
    response.setEncoding("utf8")
    let text = ""
    for await (const chunk of response) {
        text += chunk
    }
    return { status: response.statusCode, body: text }
}

/**
 * Waits for `socket` to close, and answers what it received first and the
 * code of any error it saw.
 */
async function closeOutcome(socket) {
    const received = []
    let code = null
    socket.on("data", (chunk) => received.push(chunk))
    socket.on("error", (error) => {
        code = error.code ?? error.message
    })
    if (!socket.destroyed) {
        await once(socket, "close")
    }
    return { received: Buffer.concat(received).toString("utf8"), code }
}

test("startDenyProxy_proxiedRequest_answers403AndCountsOnlyItsKind", async (t) => {
    const rows = [
        {
            scenario: "get",
            request: {
                path: `http://${CANARY}.test/${CANARY}?q=${CANARY}`,
                headers: { host: `${CANARY}.test` },
            },
        },
        {
            scenario: "postWithBody",
            request: {
                method: "POST",
                path: `http://elsewhere.test/login`,
                headers: {
                    host: "elsewhere.test",
                    "content-type": "text/plain",
                    "x-canary": CANARY,
                },
                body: CANARY,
            },
        },
    ]
    for (const { scenario, request } of rows) {
        await t.test(scenario, async (st) => {
            const proxy = await denyProxy(st)

            const answer = await send(proxy.port, request)

            assert.deepEqual(answer, { status: 403, body: DENIED_BODY })
            assert.deepEqual(proxy.denied, { ...NONE_DENIED, request: 1 })
            // Its counts are all the proxy holds of what it refused.
            assert.deepEqual(Object.keys(proxy).sort(), [
                "close",
                "denied",
                "expect",
                "port",
                "reached",
            ])
            assert.equal(JSON.stringify(proxy).includes(CANARY), false)
            assert.equal(proxy.reached(CANARY), false)
        })
    }
})

test("startDenyProxy_connect_answers403AndClosesTheTunnel", async (t) => {
    const proxy = await denyProxy(t)
    const request = httpRequest({
        host: "127.0.0.1",
        port: proxy.port,
        method: "CONNECT",
        path: `${CANARY}.test:443`,
        agent: false,
    })
    request.end()

    const [response, socket] = await once(request, "connect")
    const outcome = await closeOutcome(socket)

    assert.equal(response.statusCode, 403)
    assert.deepEqual(outcome, { received: "", code: null })
    assert.deepEqual(proxy.denied, { ...NONE_DENIED, connect: 1 })
    assert.equal(JSON.stringify(proxy).includes(CANARY), false)
})

test("startDenyProxy_upgradeRequest_destroysTheConnection", async (t) => {
    const proxy = await denyProxy(t)
    const request = httpRequest({
        host: "127.0.0.1",
        port: proxy.port,
        path: `/${CANARY}`,
        headers: { connection: "Upgrade", upgrade: "websocket" },
        agent: false,
    })
    request.end()

    const outcome = await new Promise((resolve) => {
        request.once("upgrade", () => resolve("upgraded"))
        request.once("response", () => resolve("answered"))
        request.once("error", (error) => resolve(error.code))
    })

    assert.equal(outcome, "ECONNRESET")
    assert.deepEqual(proxy.denied, { ...NONE_DENIED, upgrade: 1 })
})

test("startDenyProxy_notHttp_destroysTheConnection", async (t) => {
    const proxy = await denyProxy(t)
    const socket = connect(proxy.port, "127.0.0.1")
    await once(socket, "connect")
    const closed = closeOutcome(socket)

    socket.write(`NOT HTTP ${CANARY}\r\n\r\n`)
    const outcome = await closed

    assert.equal(outcome.received, "")
    assert.deepEqual(proxy.denied, { ...NONE_DENIED, clientError: 1 })
})

/** The loopback addresses the deny proxy holds its port on. */
const PROXY_HOSTS = [
    { scenario: "ipv4Loopback", host: "127.0.0.1", skip: false },
    { scenario: "ipv6Loopback", host: "::1", skip: NO_IPV6_LOOPBACK },
]

test("startDenyProxy_expectedToken_reachedOnlyThroughAProxiedRequest", async (t) => {
    for (const { scenario, host, skip } of PROXY_HOSTS) {
        await t.test(scenario, { skip }, async (st) => {
            const proxy = await denyProxy(st)
            const tokens = {
                direct: `${CANARY}-direct`,
                proxied: `${CANARY}-proxied`,
                tunnel: `${CANARY}-tunnel`,
                unsent: `${CANARY}-unsent`,
            }
            for (const token of Object.values(tokens)) {
                proxy.expect(token)
            }

            // A request in origin form is sent to the proxy as a server,
            // never through it.
            const direct = await send(proxy.port, {
                host,
                path: `/${tokens.direct}`,
            })
            const proxied = await send(proxy.port, {
                host,
                path: `http://elsewhere.test/${tokens.proxied}`,
                headers: { host: "elsewhere.test" },
            })
            const request = httpRequest({
                host,
                port: proxy.port,
                method: "CONNECT",
                path: `${tokens.tunnel}.invalid:443`,
                agent: false,
            })
            request.end()
            const [, socket] = await once(request, "connect")
            await closeOutcome(socket)

            assert.deepEqual(
                Object.fromEntries(
                    Object.entries(tokens).map(([name, token]) => [
                        name,
                        proxy.reached(token),
                    ])
                ),
                { direct: false, proxied: true, tunnel: true, unsent: false }
            )
            assert.equal(proxy.reached(`${CANARY}-never-expected`), false)
            // Both were refused and counted by the same proxy.
            assert.deepEqual([direct.status, proxied.status], [403, 403])
            assert.deepEqual(proxy.denied, {
                ...NONE_DENIED,
                request: 2,
                connect: 1,
            })
        })
    }
})

test("startDenyProxy_close_endsEveryOpenConnection", async (t) => {
    for (const { scenario, host, skip } of PROXY_HOSTS) {
        await t.test(scenario, { skip }, async () => {
            const proxy = await startDenyProxy()
            const idle = connect(proxy.port, host)
            await once(idle, "connect")
            const closed = closeOutcome(idle)

            await proxy.close()
            const outcome = await closed
            const refused = connect(proxy.port, host)
            const [error] = await once(refused, "error")

            assert.equal(outcome.received, "")
            assert.equal(error.code, "ECONNREFUSED")
        })
    }
})

/**
 * Holds a port of ::1, one the system picks, for test `t`, and counts every
 * connection to it, which it ends at once.
 */
async function ipv6Holder(t) {
    const hits = { connections: 0 }
    const server = createNetServer((socket) => {
        hits.connections += 1
        socket.destroy()
    })
    server.listen(0, "::1")
    await once(server, "listening")
    t.after(() => server.close())
    return { port: server.address().port, hits }
}

test(
    "startDenyProxy_portTakenOnIpv6Loopback_movesToAPortItHoldsOnBoth",
    { skip: NO_IPV6_LOOPBACK },
    async (t) => {
        const taken = await ipv6Holder(t)
        const proxy = await startDenyProxy({ ports: [taken.port] })
        t.after(() => proxy.close())

        const answers = []
        for (const host of ["127.0.0.1", "::1"]) {
            answers.push(
                await send(proxy.port, {
                    host,
                    path: `http://elsewhere.test/${CANARY}`,
                    headers: { host: "elsewhere.test" },
                })
            )
        }

        assert.notEqual(proxy.port, taken.port)
        assert.deepEqual(answers, [
            { status: 403, body: DENIED_BODY },
            { status: 403, body: DENIED_BODY },
        ])
        assert.deepEqual(proxy.denied, { ...NONE_DENIED, request: 2 })
        assert.deepEqual(taken.hits, { connections: 0 })
    }
)

test(
    "startDenyProxy_noAttemptHoldsBothAddresses_rejectsAfterItsAttempts",
    { skip: NO_IPV6_LOOPBACK },
    async (t) => {
        const taken = await ipv6Holder(t)
        // One port more than it tries, so a further attempt would succeed at a
        // port the system picks.
        const ports = Array.from(
            { length: LISTEN_ATTEMPTS + 1 },
            () => taken.port
        )

        await assert.rejects(startDenyProxy({ ports }), (error) => {
            assert.match(
                error.message,
                new RegExp(
                    `^the deny proxy found no port it could hold on both 127\\.0\\.0\\.1 and ::1 in ${LISTEN_ATTEMPTS} attempts: listen EADDRINUSE: `
                )
            )
            // Each attempt released its port: a server still listening would
            // have failed the next attempt as already listening instead.
            assert.deepEqual(
                { code: error.cause.code, port: error.cause.port },
                { code: "EADDRINUSE", port: taken.port }
            )
            return true
        })
        assert.deepEqual(taken.hits, { connections: 0 })
    }
)

test("startDenyProxy_firstPortCannotBeListenedOn_movesToAPortTheSystemPicks", async (t) => {
    // Past the last port, so the listen throws before it binds anything.
    const proxy = await startDenyProxy({ ports: [65536] })
    t.after(() => proxy.close())

    const answer = await send(proxy.port, {
        path: `http://elsewhere.test/${CANARY}`,
        headers: { host: "elsewhere.test" },
    })

    assert.ok(Number.isInteger(proxy.port) && proxy.port < 65536)
    assert.deepEqual(answer, { status: 403, body: DENIED_BODY })
})

test("startDenyProxy_hostWithoutTheIpv6Address_listensOn127001Alone", async (t) => {
    // A documentation address, which no host is given.
    const proxy = await startDenyProxy({ ipv6Host: "2001:db8::1" })
    t.after(() => proxy.close())

    const answer = await send(proxy.port, {
        path: `http://elsewhere.test/${CANARY}`,
        headers: { host: "elsewhere.test" },
    })

    assert.deepEqual(answer, { status: 403, body: DENIED_BODY })
    assert.deepEqual(proxy.denied, { ...NONE_DENIED, request: 1 })
})

test("isolationProbes_appHost_probesOnlyTheProxysOwnPortOrAnInvalidHost", async (t) => {
    const nonce = "n0nce"
    const hostProbes = [
        "http://pi-egress-n0nce-web.invalid/",
        "https://pi-egress-n0nce-tls.invalid/",
    ]
    const loopbackProbe = (port) =>
        `http://127.0.0.1:${port}/pi-egress-n0nce-loopback`
    const rows = [
        {
            scenario: "localhost",
            baseUrl: "http://localhost:20460",
            proxyPort: 41000,
            urls: [
                ...hostProbes,
                loopbackProbe(41000),
                "http://localhost:41000/pi-egress-n0nce-app-port",
            ],
        },
        {
            scenario: "ipv4Loopback",
            baseUrl: "http://127.0.0.1:41001",
            proxyPort: 41000,
            urls: [...hostProbes, loopbackProbe(41000)],
        },
        {
            scenario: "ipv6LoopbackOnTheLastPort",
            baseUrl: "https://[::1]",
            proxyPort: 65535,
            urls: [
                ...hostProbes,
                loopbackProbe(65535),
                "http://[::1]:65535/pi-egress-n0nce-app-port",
            ],
        },
        {
            scenario: "remoteName",
            baseUrl: "https://easytrade.test:8443",
            proxyPort: 41000,
            urls: [...hostProbes, loopbackProbe(41000)],
        },
        {
            scenario: "lanIpv4",
            baseUrl: "http://10.1.2.3:8080",
            proxyPort: 41000,
            urls: [...hostProbes, loopbackProbe(41000)],
        },
        {
            scenario: "otherIpv6",
            baseUrl: "http://[fd00::5]",
            proxyPort: 41000,
            urls: [...hostProbes, loopbackProbe(41000)],
        },
        {
            scenario: "otherIpv4Loopback",
            baseUrl: "http://127.0.0.2:20460",
            proxyPort: 41000,
            urls: [...hostProbes, loopbackProbe(41000)],
        },
    ]
    for (const { scenario, baseUrl, proxyPort, urls } of rows) {
        await t.test(scenario, () => {
            const probes = isolationProbes(baseUrl, proxyPort, nonce)

            assert.deepEqual(
                probes.map((probe) => probe.url),
                urls
            )
            for (const probe of probes) {
                // Sent past the proxy, it finds no peer, or the proxy's own
                // port on an address the proxy holds.
                const target = new URL(probe.url)
                assert.ok(
                    target.hostname.endsWith(".invalid") ||
                        (target.port === String(proxyPort) &&
                            ["127.0.0.1", "localhost", "[::1]"].includes(
                                target.hostname
                            )),
                    probe.url
                )
                assert.ok(probe.url.includes(probe.token))
                // No token marks another probe as reached.
                for (const other of probes) {
                    assert.equal(
                        other !== probe && other.url.includes(probe.token),
                        false
                    )
                }
            }
        })
    }
})

/**
 * A stand-in for the deny proxy on PROXY_PORT that `reach(url)` marks as
 * reached by every token it expects in `url`.
 */
function fakeProxy() {
    const tokens = new Map()
    return {
        port: PROXY_PORT,
        expect: (token) => tokens.set(token, false),
        reached: (token) => tokens.get(token) === true,
        reach: (url) => {
            for (const token of tokens.keys()) {
                if (url.includes(token)) {
                    tokens.set(token, true)
                }
            }
        },
    }
}

/**
 * A stand-in for the browser whose one context's page answers each
 * navigation with `navigate(url, proxy)`, and records every navigation and
 * whether its context was closed.
 */
function fakeBrowser(proxy, navigate, { newPage } = {}) {
    const record = { gotos: [], contexts: 0, closed: 0 }
    const page = {
        goto: async (url, options) => {
            record.gotos.push({ url, options })
            return navigate(url, proxy)
        },
    }
    return {
        record,
        createBrowserContext: async () => {
            record.contexts += 1
            return {
                newPage: newPage ?? (async () => page),
                close: async () => {
                    record.closed += 1
                },
            }
        },
    }
}

const BASE_URL = "http://localhost:20460"
const KINDS = [
    "a request to another host over http",
    "a request to another host over https",
    "a request to another port on 127.0.0.1",
    "a request to another port on the app's host",
]
const unverified = (missed, timeoutMs = 1000) =>
    `egress isolation could not be verified: ${missed.join("; ")} did not reach the check's deny proxy within ${timeoutMs} ms`

test("verifyEgressIsolation_probeOutcome_passesOnlyWhenEveryProbeReachesTheProxy", async (t) => {
    const nameError = (url) => new Error(`net::ERR_NAME_NOT_RESOLVED at ${url}`)
    const probeUrls = isolationProbes(BASE_URL, PROXY_PORT, "fixed").map(
        (probe) => probe.url
    )
    const rows = [
        {
            scenario: "everyProbeAnswered",
            navigate: (url, proxy) => proxy.reach(url),
            message: null,
        },
        {
            scenario: "everyTunnelRefused",
            navigate: (url, proxy) => {
                proxy.reach(url)
                throw new Error(`net::ERR_TUNNEL_CONNECTION_FAILED at ${url}`)
            },
            message: null,
        },
        {
            scenario: "loopbackProbeWentDirect",
            navigate: (url, proxy) => {
                if (!url.includes("-loopback")) {
                    proxy.reach(url)
                }
            },
            message: unverified([KINDS[2]]),
        },
        {
            scenario: "everyProbeFailedBeforeTheProxy",
            navigate: (url) => {
                throw nameError(url)
            },
            message: unverified(
                KINDS.map(
                    (kind, index) =>
                        `${kind} (its navigation failed: ${nameError(probeUrls[index]).message})`
                )
            ),
        },
    ]
    for (const { scenario, navigate, message } of rows) {
        await t.test(scenario, async () => {
            const proxy = fakeProxy()
            const browser = fakeBrowser(proxy, navigate)

            const outcome = verifyEgressIsolation(browser, proxy, BASE_URL, {
                timeoutMs: 1000,
                nonce: "fixed",
            })

            if (message === null) {
                await outcome
            } else {
                await assert.rejects(outcome, { message })
            }
            assert.deepEqual(
                browser.record.gotos.map(({ url }) => url),
                probeUrls
            )
            for (const { options } of browser.record.gotos) {
                assert.equal(options.waitUntil, "domcontentloaded")
                assert.ok(options.timeout > 0 && options.timeout <= 1000)
            }
            assert.deepEqual(
                {
                    contexts: browser.record.contexts,
                    closed: browser.record.closed,
                },
                { contexts: 1, closed: 1 }
            )
        })
    }
})

test("verifyEgressIsolation_deadlinePassed_failsWithoutFurtherProbes", async (t) => {
    let now = 0
    t.mock.method(performance, "now", () => now)
    const proxy = fakeProxy()
    const browser = fakeBrowser(proxy, () => {
        now += 1001
    })

    await assert.rejects(
        verifyEgressIsolation(browser, proxy, BASE_URL, {
            timeoutMs: 1000,
            nonce: "fixed",
        }),
        { message: unverified(KINDS) }
    )

    assert.equal(browser.record.gotos.length, 1)
    assert.equal(browser.record.closed, 1)
})

test("verifyEgressIsolation_pageCannotOpen_closesItsContextAndFails", async () => {
    const proxy = fakeProxy()
    const failure = new Error("Target.createTarget failed")
    const browser = fakeBrowser(proxy, () => undefined, {
        newPage: async () => {
            throw failure
        },
    })

    await assert.rejects(
        verifyEgressIsolation(browser, proxy, BASE_URL, { timeoutMs: 1000 }),
        failure
    )

    assert.deepEqual(
        { gotos: browser.record.gotos.length, closed: browser.record.closed },
        { gotos: 0, closed: 1 }
    )
})

/**
 * Starts an HTTP server on 127.0.0.1 for test `t` that answers `html` to
 * every request and counts every request and upgrade it receives.
 */
async function localServer(t, html) {
    const hits = { requests: 0, upgrades: 0 }
    const server = createServer((request, response) => {
        hits.requests += 1
        request.resume()
        response.writeHead(200, { "Content-Type": "text/html" })
        response.end(html)
    })
    server.on("upgrade", (_request, socket) => {
        hits.upgrades += 1
        socket.destroy()
    })
    server.listen(0, "127.0.0.1")
    await once(server, "listening")
    t.after(() => {
        server.closeAllConnections()
        server.close()
    })
    return { port: server.address().port, hits }
}

/** Launches Chrome with `options` for test `t`, closed once it ends. */
async function chrome(t, options) {
    const browser = await puppeteer.launch(options)
    t.after(() => browser.close())
    return browser
}

/**
 * In the page: sends a request to `target` each way a page can, and
 * settles with how each ended, by kind only.
 */
async function reachFromPage(target) {
    const outcome = {}
    try {
        const response = await fetch(`${target}/fetch`, {
            mode: "no-cors",
            method: "POST",
            body: "credential",
        })
        outcome.fetch = response.type
    } catch {
        outcome.fetch = "failed"
    }
    outcome.image = await new Promise((resolve) => {
        const image = new Image()
        image.onload = () => resolve("loaded")
        image.onerror = () => resolve("failed")
        image.src = `${target}/image`
    })
    outcome.socket = await new Promise((resolve) => {
        const socket = new WebSocket(`${target.replace("http", "ws")}/socket`)
        socket.onopen = () => resolve("opened")
        socket.onerror = () => resolve("failed")
    })
    outcome.form = await new Promise((resolve) => {
        // A name of its own, or the form would submit into an earlier frame.
        const name = `sink-${document.querySelectorAll("iframe").length}`
        const frame = document.createElement("iframe")
        frame.name = name
        document.body.append(frame)
        const form = document.createElement("form")
        form.method = "POST"
        form.action = `${target}/form`
        form.target = name
        const field = document.createElement("input")
        field.name = "password"
        field.value = "credential"
        form.append(field)
        document.body.append(form)
        frame.onload = () => {
            try {
                if (frame.contentWindow.location.href === "about:blank") {
                    return
                }
            } catch {
                // A document of another origin: the answer to the form.
            }
            resolve("loaded")
        }
        form.submit()
    })
    return outcome
}

test("browserLaunchOptions_chromeLaunchedWithThem_reachesNoOtherLocalListener", async (t) => {
    const app = await localServer(t, "<!doctype html><title>app</title>")
    const target = await localServer(t, "<!doctype html><title>target</title>")
    const proxy = await denyProxy(t)
    const baseUrl = `http://localhost:${app.port}`
    const browser = await chrome(t, browserLaunchOptions(baseUrl, proxy.port))
    const page = await browser.newPage()

    const appResponse = await page.goto(`${baseUrl}/`)
    const outcomes = {}
    for (const host of ["127.0.0.1", "localhost"]) {
        outcomes[host] = await page.evaluate(
            reachFromPage,
            `http://${host}:${target.port}`
        )
    }
    const navigation = await page.goto(`http://127.0.0.1:${target.port}/nav`)

    assert.equal(appResponse.status(), 200)
    // A refused request is opaque to a page, a refused image or socket an
    // error; the form's frame loads the proxy's refusal.
    const refused = {
        fetch: "opaque",
        image: "failed",
        socket: "failed",
        form: "loaded",
    }
    assert.deepEqual(outcomes, { "127.0.0.1": refused, localhost: refused })
    assert.equal(navigation.status(), 403)
    assert.deepEqual(target.hits, { requests: 0, upgrades: 0 })
    assert.ok(proxy.denied.request >= 7)
    assert.ok(proxy.denied.connect >= 2)
})

test("verifyEgressIsolation_chromeLaunchedWithTheCheckOptions_passes", async (t) => {
    const app = await localServer(t, "<!doctype html><title>app</title>")
    const proxy = await denyProxy(t)
    const baseUrl = `http://localhost:${app.port}`
    const browser = await chrome(t, browserLaunchOptions(baseUrl, proxy.port))

    requireSandboxedProcess(browser)
    await verifyEgressIsolation(browser, proxy, baseUrl, {
        timeoutMs: CHROME_ISOLATION_TIMEOUT_MS,
    })

    assert.ok(proxy.denied.request >= 3)
    assert.ok(proxy.denied.connect >= 1)
    assert.deepEqual(app.hits, { requests: 0, upgrades: 0 })
})

/**
 * Wraps `browser` for `verifyEgressIsolation`, so that the page of each
 * context it creates records in `responses` the URL, status and remote
 * address of every response it receives.
 */
function recordingBrowser(browser, responses) {
    return {
        createBrowserContext: async () => {
            const context = await browser.createBrowserContext()
            return {
                newPage: async () => {
                    const page = await context.newPage()
                    page.on("response", (response) => {
                        responses.push({
                            url: response.url(),
                            status: response.status(),
                            remote: response.remoteAddress(),
                        })
                    })
                    return page
                },
                close: () => context.close(),
            }
        },
    }
}

test("verifyEgressIsolation_chromeLaunchedWithoutTheProxy_failsTheSetup", async (t) => {
    const app = await localServer(t, "<!doctype html><title>app</title>")
    const proxy = await denyProxy(t)
    const baseUrl = `http://localhost:${app.port}`
    const browser = await chrome(t, { headless: true })
    const nonce = "unproxied"
    const urls = isolationProbes(baseUrl, proxy.port, nonce).map(
        (probe) => probe.url
    )
    const responses = []

    await assert.rejects(
        verifyEgressIsolation(
            recordingBrowser(browser, responses),
            proxy,
            baseUrl,
            { timeoutMs: CHROME_ISOLATION_TIMEOUT_MS, nonce }
        ),
        (error) => {
            assert.match(
                error.message,
                /^egress isolation could not be verified: a request to another host over http \(its navigation failed: /
            )
            for (const kind of KINDS) {
                assert.ok(error.message.includes(kind), kind)
            }
            return true
        }
    )

    // Sent direct, each probe found no peer, or the proxy's own port on an
    // address it holds, which refused it as a server. The images of Chrome's
    // error page are data URLs, which use no network.
    const landed = responses
        .filter(({ url }) => !url.startsWith("data:"))
        .map(({ url, status, remote }) => ({
            url,
            status,
            owned:
                remote.port === proxy.port &&
                ["127.0.0.1", "[::1]"].includes(remote.ip),
        }))
    assert.deepEqual(
        landed.filter(({ url }) => urls.includes(url)),
        [
            { url: urls[2], status: 403, owned: true },
            { url: urls[3], status: 403, owned: true },
        ]
    )
    assert.deepEqual(
        landed.filter(({ owned }) => !owned),
        []
    )
    assert.ok(proxy.denied.request >= 2)
    assert.deepEqual(app.hits, { requests: 0, upgrades: 0 })
})
