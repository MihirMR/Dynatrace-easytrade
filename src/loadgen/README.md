# Easytrade load generator

## About

Load generator for the EasyTrade app based on the implementation using Puppeteer.

## Visits:

| Name                                                | Description                                                                                                                                                                                                                                                                 |
| --------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| depositAndBuy                                       | Deposit generated value and buys random instrument                                                                                                                                                                                                                          |
| depositAndLongBuy                                   | Deposit generated value and long buys random instrument with a generated duration                                                                                                                                                                                           |
| longSell                                            | Long sells held instrument with a generated duration                                                                                                                                                                                                                        |
| orderCreditCard                                     | Orders card for the user                                                                                                                                                                                                                                                    |
| sellAndWithdraw                                     | Sells and withdraw generated amount of assets                                                                                                                                                                                                                               |
| portfolioInsightsAlert (`portfolio_insights_alert`) | Opt-in (weight 0 by default); skips, as a success, while flag `portfolio-insights-enabled` is off or unreadable, otherwise logs in, opens Portfolio Insights, creates one target-price alert and deletes it by its own id, failing unless it ends deleted or already absent |

At visit start `portfolioInsightsAlert` first requires `EASYTRADE_URL` to be an http or https origin without credentials, path, query or fragment; any other value fails the visit, before any request or page action, with an error that names no part of the URL.

It then reads `GET <EASYTRADE_URL>/feature-flag-service/v1/flags/portfolio-insights-enabled` with a 2 s deadline.
Anything other than a 200 whose body is this flag with `enabled: true` counts as off, and the visit logs `Flag [portfolio-insights-enabled] is off, skipping portfolio insights visit` before opening any page.
Before that skip line a read that does not count logs why, at warn:

- `Flag [portfolio-insights-enabled] read returned status [<status>], treating as disabled` for any other status, a redirect's included, since a redirect is never followed;
- `Flag [portfolio-insights-enabled] response invalid, treating as disabled: reason [<reason>] status [200]`, where `<reason>` is `invalid_json`, `not_object`, `id_mismatch`, `enabled_not_boolean` or `body_too_large`, the last for a body over 16 KiB, which is cancelled once it passes that limit;
- `Flag [portfolio-insights-enabled] unreadable, treating as disabled: reason [timeout]` when the deadline ends the read;
- `Flag [portfolio-insights-enabled] unreadable, treating as disabled: reason [transport] error [<name>] cause [<code>]` for a connection or body-read failure, where `<name>` is the error's name when it is on a fixed list of built-in and undici error names, such as `TypeError` or `AbortError`, and `unknown` otherwise, and `cause` appears only for a code on a fixed list of network codes, such as `ECONNREFUSED` or `UND_ERR_SOCKET`.

A 200 with `enabled: false` logs `Flag [portfolio-insights-enabled] is disabled` at debug.
These lines never carry the response body, a parser message, or any error message, name or code off fixed lists.
The printed unreadable warning, and the debug line `... response body not cancelled: error [<name>]` of a body cancel that fails, end with `details <json>`: the JSON of a copy of the error, which their entry also carries in its `error` field.
The copy holds the error's name, message and code and each cause's, each kept only from fixed lists, a name off them replaced by `unknown`, a message by `[redacted]`, a system error's message shortened to its call and code (such as `connect ECONNREFUSED`), and a code off them left out, so it is safe to print; a refused connection, for example, ends its line with `details {"name":"TypeError","message":"fetch failed","cause":{"name":"Error","message":"connect ECONNREFUSED","code":"ECONNREFUSED"}}`.

With the flag on, the visit logs in.
The username is part of its normal info lines: `Setting up page for user [<username>|<ip4>]`, `Logging in as user [<username>]` and `Logging out user [<username>]`.

The password is never logged, at `LOG_LEVEL=debug` included: the visit writes each credential into its field in one write in the page, never through a loadgen-core input action, which logs at debug the value it types and the value it clears.
It writes each credential only into a field of a document at the `EASYTRADE_URL` origin: the page checks the document (as `document.location.origin`) in the same synchronous step as the write, so no redirect or focus change can come between them.
A document anywhere else, for example after a redirect, gets nothing written and fails the visit, before any later credential is written, with `Browser document not verified at the configured EasyTrade origin; credentials not entered`, an error that names no URL.

Before any navigation, the visit's setup holds its page to the `EASYTRADE_URL` origin for the rest of the visit: the hold confines the page's HTTP requests, its frames' and dedicated workers' included, but not a WebSocket handshake, a speculation-rules prefetch or prerender, a service worker's own requests, WebRTC traffic or a DNS lookup.
Each request off that origin, `data:` URLs aside, is aborted and logged at warn as `Blocked [<METHOD>] [<type>] request off the EasyTrade origin`, never by its URL; a method or resource type of another form is logged as `non-standard` or `other`.
A tab, page or shared worker opened beside it in the visit's browser context is closed and logged at warn as `Closing a [<type>] target opened beside the portfolio insights page`, and service workers are bypassed.

A failure to close such a target, or to abort such a request, breaks the hold: it closes the visit's browser context, which fails the visit, and is logged once at warn as `Portfolio insights page hold broken; closing its browser context`, a line that names no URL or origin; a context that then fails to close is logged at debug.

A page that cannot be held fails the setup before any navigation; the run checks the hold after the flag read and, on a page it does not hold, fails before it opens the page or logs in with `Browser page not held to the configured EasyTrade origin; portfolio insights visit not run`, an error that names no part of either origin.
No credential is written into a page whose hold broke: the login checks the hold right before each credential write and, on a page it no longer holds, writes nothing and fails with that same error.
After the logout and the session end the run checks the hold once more, so a hold that broke late in the visit still fails it with that same error.

It then opens Portfolio Insights and waits for the instrument options; when they never load it logs `Alert instrument options did not load, no alert created`.

From the moment the page has opened until the alert is deleted, the visit holds the page to the `EASYTRADE_URL` origin: the page must show a document at that origin, and no navigation since then may have led anywhere else, even one that came back.
It fills each form field and clicks the submit button only once the element itself is verified in the page's main document at that origin, in one synchronous step in the page.
A document anywhere else, before the page is opened, while the options are awaited or at any of these steps, fails the visit with `Browser document not at the configured EasyTrade origin; nothing filled or clicked in it`, an error that names no URL, and nothing more is filled or clicked; it is never taken for the feature loss described below.

The alert it creates carries a marker threshold, `1000000.` followed by 8 random digits.

After the submit click the visit checks up to 20 times for the created-id receipt of that marker; a receipt read that fails logs `Created alert output for threshold [<marker>] unreadable, retrying` at debug and is retried within those 20 checks.
An id counts only when the receipt shows it while the page is still held to the origin and this visit's own create request, a POST, neither a navigation nor redirected, that the page's main document at that origin sent to `<origin>/broker-service/v1/alerts` with the marker as its threshold, got a 201 whose body carries that id.
Once a check yields such an id the visit logs `Created alert [<id>] threshold [<marker>]`; when none does, it logs `Create unconfirmed threshold [<marker>], outcome unknown` and deletes nothing, with outcome `unconfirmed`.

It deletes only that id:

- through the UI, clicking only a delete button verified in the page's main document at the origin, as the form's elements are, and logging `Deleted alert [<id>] via ui` once the deleted-id receipt confirms the deletion while the page is still held to the origin;
- otherwise, as a fallback, through `DELETE /broker-service/v1/alerts/{id}` with a 5 s deadline, logging `Deleted alert [<id>] via api`, `Alert [<id>] already absent`, or `Alert [<id>] left in place: <status>`, where `<status>` is the HTTP status, a redirect's included, since a redirect is never followed, `timeout` or `error`; an `error` line is followed by `Alert [<id>] delete request failed: reason [transport] error [<name>] cause [<code>]`, with the name and the code taken from the same fixed lists as the flag read's.

The API fallback decides the outcome whenever the UI deletion is not confirmed:

- a UI deletion that throws, for example because its delete click fails, first logs `UI deletion of alert [<id>] failed, using the api`;
- a UI deletion whose delete button is not verified at the origin, or whose page is no longer held to the origin once its waits for the row and the receipt end, first logs `UI deletion of alert [<id>] stopped, page not at the configured origin, using the api`;
- a UI deletion that ends unconfirmed, because the alert's row does not appear within 20 checks or the deleted-id receipt does not appear within 20 checks after the click, falls back without either line.

Once logged in it always logs out (`Logging out user [<username>]`) and ends the Dynatrace session (`Attempting to end dynatrace session`) before it settles.
The session end is attempted even when logging out failed; if it then fails as well, it logs `Ending the dynatrace session failed after the logout failed: error [<name>]` at warn, where `<name>` comes from the same fixed list as the flag lines, and the first error is still the one kept.

It then counts as failed unless the create was confirmed and its alert deleted or already absent, failing with `Owned alert outcome [<kind>]: ...`, where `<kind>` is `not_submitted`, `unconfirmed` or `left_in_place`; the flag-off skip counts as a success.
A page error after the login fails it as well, after the same logout.
When the visit has already failed either way and its logout or its session end then fails too, it logs `Closing the session after a failed visit failed` at warn and keeps the first error.

Each click, input (the two credential writes included), option selection and navigation through an element has a 30 s deadline that starts once the element has been found.
Finding it, before the deadline starts, is Puppeteer's wait for a visible element, bounded by Puppeteer's own 30 s default timeout.
The deadline covers the wait for the element to scroll into view, a click's clickable point and the dispatch, and for a navigation also the navigation its click causes.
An action still waiting at its deadline, for example for a control that never scrolls into view, fails as a page error named `TimeoutError`, and how the stage it abandoned ends is logged at debug.
No click, option selection or input is dispatched once its deadline has passed, so an abandoned action cannot run late; browser work dispatched before the deadline is not undone.
The initial load of `EASYTRADE_URL` has no such deadline: only Puppeteer's 30 s default navigation timeout bounds it.

When the flag turns off mid-visit the frontend removes the Portfolio Insights link from the navigation.
A page step that fails while the page is still held to the origin and one DOM query finds the navigation still shown without that link ends with its owned-id outcome:

- `Portfolio insights page unavailable, no alert created` when opening the page;
- `Portfolio insights feature lost before submit, no alert created` while waiting for the instrument options or filling the form;
- the unconfirmed line from the submit click on.

From the submit click on, an error of the click or of the receipt wait logs the unconfirmed line before that DOM query runs, so the line is logged whatever the query finds; only the refusal of a submit button not verified at the origin, which submits nothing, fails the visit without it.
That entry carries the error only as metadata, which the visit's console format does not print; unless the query finds the feature lost, the error then propagates and fails the visit, and the worker's `Worker had error when running visit` line shows it.
Before the id is read, any other page error that the steps above do not handle themselves propagates and fails the visit, including one on a page that shows no navigation at all, such as an error page that replaced the layout, and one once the page has left the origin, since a document elsewhere can show any navigation.
So does the step's error when the DOM query itself fails, which logs `Portfolio insights feature check failed, loss not verified: error [<name>]` at debug.

It never touches another alert, so concurrent visits sharing a preset user are safe.

Endpoints, the database recreate note and the demo walkthrough: see [Portfolio insights (demo feature)](../../README.md#portfolio-insights-demo-feature).

## Environment variables

This is an overview and may be out of date, check [`src/config/getConfig.ts`](src/config/getConfig.ts) for the current setup of env vars

- **EASYTRADE_URL**
  - > REQUIRED
  - the url to easytrade frontend, this must be a valid url (it must contain the protocol)
- **CONCURRENCY**
  - _default:_ 5
  - the number of visits running at the same time
- **BROWSERS**
  - _default:_ 1
  - the number of browsers running at the same time, this doesn't affect the **CONCURRENCY** and should generally be left at 1
- **BROWSER_TTL_MINUTES**
  - _default:_ 60
  - the time to live for browsers, since they tend to cause memory leaks when running for long periods of time restating the browsers is necessary, the time is given in minutes for convenience (to not have to do it in millis)
- **LOG_LEVEL**
  - _default:_ info
  - the log level used in the application
- **RARE_VISITS_INTERVAL_MINUTES**
  - _default:_ 60
  - how often should rare visits be run
- **HEADLESS_MODE**
  - _default:_ headless
  - one of `headless` | `headfull`
- visit data config
  - **DEPOSIT_MIN_VALUE** | **DEPOSIT_MAX_VALUE**
    - _default:_ 500 | 1500
    - when depositing money the amount will be randomly chosen from this range
  - **TRANSACTION_MIN_DURATION** | **TRANSACTION_MAX_DURATION**
    - _default:_ 1 | 24
    - when scheduling transactions the duration will be randomly chosen from this range
  - **WITHDRAW_MIN_VALUE**
    - _default:_ 500
    - the minimum amount of money that will be withdrawn
- load shape config
  - **LOAD_TYPE**
    - _default:_ NYSE
    - one of `constant` | `NYSE`
  - **NYSE_OFF_HOURS_LOAD_FACTOR**:
    - _default:_ 0.7
    - what fraction of load should be generated outside of 14:30-21:00 UTC
  - **RATE_LIMIT_TIMEFRAME_MINUTES**
    - _default:_ 5
    - the timeframe in minutes for which the generated visits are counted, too long time may cause long pauses between visits when the limit of vists in a timeframe has been reached, too short time may lead to visits lasting longer than the timeframe effectively ignoring the limit
  - **RATE_LIMIT_LEARN_TIME_FACTOR**
    - _default:_ 2
    - how many initial timeframes will the loadgen work at it's full capacity and count how many visits it can produce, after that time it will apply the defined limits (e.g. with timeframe set to 5 minuts and lear time factor set to 2 that will take 10 minutes)
- visit weights
  - the weights determine how often each visit will be run in each cycle, this is not random and each visit will be run the same amount of times each cycle, the cycle length depends on the weights and number of visits, if the weights are the same the cycle will run each visit once and repeat
  - **DEPOSIT_AND_BUY_SUCCESS_WEIGHT**
    - _default:_ 1
  - **DEPOSIT_AND_LONG_BUY_ERROR_WEIGHT**
    - _default:_ 1
  - **DEPOSIT_AND_LONG_BUY_SUCCESS_WEIGHT**
    - _default:_ 1
  - **DEPOSIT_AND_LONG_BUY_TIMEOUT_WEIGHT**
    - _default:_ 1
  - **LONG_SELL_ERROR_WEIGHT**
    - _default:_ 1
  - **LONG_SELL_SUCCESS_WEIGHT**
    - _default:_ 1
  - **LONG_SELL_TIMEOUT_WEIGHT**
    - _default:_ 1
  - **SELL_AND_WITHDRAW_SUCCESS_WEIGHT**
    - _default:_ 1
  - **PORTFOLIO_INSIGHTS_ALERT_WEIGHT**
    - _default:_ 0
    - opt-in weight of the `portfolio_insights_alert` visit: a weight of 0 or less drops the visit from the weighted provider, so the default workload is unchanged
    - set it above 0 only together with the `portfolio-insights-enabled` flag on, otherwise every run of the visit only logs its skip line
    - a value that is not a finite number is rejected at startup, and so is a positive value too large or too small relative to the other weights: the weighted provider draws each visit `Math.round(weight / smallest weight above 0)` times per weighted cycle, and a value that gives any visit a count above `Number.MAX_SAFE_INTEGER` that the visit would not have without it cannot be scheduled; with the other weights at their default 1, `1e16` and `1e-16` are rejected, while `9007199254740991` and `1e-15` are accepted

To run the visit in a demo, start the stack with the flag on and the visit weighted, with no file edit (from the repository root):

```bash
# Compose: set both values for this start, or put the same two lines in .env, which Compose interpolates
ENABLE_PORTFOLIO_INSIGHTS=true PORTFOLIO_INSIGHTS_ALERT_WEIGHT=1 make start

# Helm
helm upgrade --install easytrade helm/easytrade --namespace easytrade --create-namespace \
--set feature-flag-service.env.ENABLE_PORTFOLIO_INSIGHTS="true" \
--set loadgen.env.PORTFOLIO_INSIGHTS_ALERT_WEIGHT="1"
```

On a running stack the flag can also be switched with `PUT /feature-flag-service/v1/flags/portfolio-insights-enabled` and `{"enabled": true}`; the visit reads it again at every visit start.

`PORTFOLIO_INSIGHTS_ALERT_WEIGHT` is declared in `compose.yaml` and `compose.dev.yaml` as `${PORTFOLIO_INSIGHTS_ALERT_WEIGHT:-0}`, and in `helm/easytrade/values.yaml` under `loadgen.env` as `"0"`.

## Local usage

```bash
make build services=loadgen      # build the image from local source
make redeploy services=loadgen   # rebuild and recreate it in the running stack
```

Run `make help` for every target.

Host installs in `src/loadgen` skip Puppeteer's browser download: run each `npm ci` below as `PUPPETEER_SKIP_DOWNLOAD=true npm ci`.
Puppeteer's default install downloads Chrome for Testing and unpacks it with `extract-zip` 2.0.1, which has unpatched archive-extraction advisories.
The unit tests and lint use no browser.

In `src/loadgen`, `npm ci && npm test` runs the `node:test` unit suites: `tsc` builds into `build/`, then `node --test "build/**/*.test.js"` runs every compiled test file.

`eslint.config.mjs` and the package manifests (`package.json`, `package-lock.json`) are upstream's; `package.json` adds only the `test` script.
On a clean `npm ci`, plain `npm run lint` stops with `TypeError: expand is not a function`, because the `brace-expansion` 5.0.9 override in `package.json` gives ESLint's minimatch 3 an object where it expects a function, and the config matches files with the brace glob `**/*.{js,mjs,cjs,ts}`.
Lint therefore needs `brace-expansion` made callable when ESLint is invoked: a `--require` preload in `NODE_OPTIONS`, kept outside the repository, that wraps the module's `expand` export; with it, `npm run lint` lints `src/` with `eslint.config.mjs` and reports 0 errors and 0 warnings.
The full local check is `npm ci && npm test && npm run lint`, with that preload in `NODE_OPTIONS` for the `npm run lint` step.

[`verification/portfolio-insights-page-check.mjs`](verification/portfolio-insights-page-check.mjs) is the browser check of the Portfolio Insights page; [`scripts/portfolio-insights/e2e.sh`](../../scripts/portfolio-insights/e2e.sh) runs it. It sits outside `src/`, so neither the build nor the image includes it.
The browser check, and `e2e.sh`, which runs it, use a vetted, preinstalled Chrome named by `PUPPETEER_EXECUTABLE_PATH`.

## Health endpoints

- `GET /livez`
  - returns `200 OK` with body `OK`
- `GET /readyz`
  - returns `503 Service Unavailable` until startup is complete
  - returns `200 OK` with body `OK` after startup

The health server listens on port `8080`.

## Technology

- Puppeteer
- Typescript
