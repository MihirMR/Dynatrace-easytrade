# EasyTrade Frontend

The EasyTrade web UI: a React single-page app built with Vite and served by nginx in the
container image. It talks to the backend through the reverse proxy, so every request goes to
the same origin the page was loaded from.

## Technologies

- React 18 + TypeScript (strict)
- Vite
- React Router 7 (data router: route loaders + `lazy` components)
- TanStack Query v5 (server-state cache)
- Plain CSS
- lightweight-charts (price charts)
- Docker (nginx runtime image)
- Vitest + Testing Library

## Local development

```bash
npm install
npm run dev        # dev server on :3000
npm run build      # production build to dist/
npm run build-test # tsc && vitest --run
npm run lint       # eslint
npm test        # Vitest
npm run format     # prettier
```

`eslint.config.js` and the package manifests (`package.json`, `package-lock.json`) are upstream's.
On a clean `npm ci`, plain `npm run lint` stops with `TypeError: expand is not a function`, because the `brace-expansion` 5.0.9 override in `package.json` gives ESLint's minimatch 3 an object where it expects a function, and the config matches files with the brace glob `**/*.{js,mjs,cjs,ts,jsx,tsx}`.
Lint therefore needs `brace-expansion` made callable when ESLint is invoked: a `--require` preload in `NODE_OPTIONS`, kept outside the repository, that wraps the module's `expand` export; with it, `npm run lint` reports 0 errors and only the existing `@typescript-eslint/no-deprecated` warnings on `ensureQueryData` and `prefetchQuery`.

The dev server only serves the frontend. For anything that talks to a backend run the full stack from the repo root:

```bash
make start
```

Run `make help` for every target.
The app is then at `http://localhost`

```bash
make build services=frontend      # build the image from local source
make redeploy services=frontend   # rebuild and recreate it in the running stack
```

## Features

- dark UI theme
- Buy and sell instruments at the current price, or place a long buy/sell
  disposition at a chosen price and duration
- Portfolio value chart and transaction history
- Credit card ordering, status tracking and revocation
- Problem-pattern feature flags (`/feature-flags`) and service versions
  (`/version`)
- **Portfolio Insights (simulated demo, not financial advice)** at `/insights`:
  portfolio totals, unrealized P/L, allocations, largest position and a risk
  badge, plus price and profit/loss alerts with in-app notifications
  - Gated by the feature flag `portfolio-insights-enabled` (tag `feature`,
    default off). The "Portfolio Insights" sidebar link
    (`#nav-portfolio-insights`) and the page appear only while the flag reads
    `true`. The flag is not listed on `/feature-flags`, which shows only
    `problem_pattern` flags; toggle it through the flag service API (see the
    link below).
  - The flag is revalidated every 15 s while the tab is visible (no polling
    while it is hidden). A focus gain (the tab becoming visible, or its
    window regaining focus, a still-visible window included) or a reconnect
    starts a read at once. A tab switch reports both a visibility change and
    a window focus; the second report shares the read the first one started
    while that read is still in flight. Every read's result is subject to a
    2 s deadline. An unreachable flag service or any invalid answer counts as
    off.
  - When the flag turns off (a `false` read, or a
    `403 {"error":"feature_disabled"}` from any insights or alert request), the
    frontend shuts the feature down: the link disappears, cached insights and
    alert data are removed, in-flight requests are cancelled and late results
    discarded, and an open `/insights` page leaves for `/home`. A direct visit
    to `/insights` while the flag is off redirects to `/home`. When the flag
    turns on again, the data is loaded afresh.
  - Triggered alerts raise at most one Toast per alert arming per browser tab,
    and a tab toasts only an arming that its notifications poll returns while
    the arming is still unacknowledged. The deduplication key
    `${accountId}:${id}:${armingRevision}` is kept in `sessionStorage` under
    `portfolio-insights.notified`, so a reload does not repeat a Toast, an
    independently opened tab shows it once more if its poll still finds the
    arming unacknowledged, and a re-armed alert that triggers again toasts
    again. When `sessionStorage` rejects the write (quota exceeded or storage
    disabled), the open page still remembers the key, so it toasts once there,
    but a reload can show it once more. The server's `acknowledged` flag is the
    state of record. The notifications list shows only unacknowledged
    triggers, and "Acknowledge" removes the item from it; a tab whose poll
    reads the arming after that never toasts it.
  - Endpoints, the startup variable `ENABLE_PORTFOLIO_INSIGHTS`, the database-recreate note and a demo walkthrough: see [Portfolio insights (demo feature)](../../README.md#portfolio-insights-demo-feature).

---

## ⚠ The loadgen contract

`src/loadgen/src/selectors.ts` drives the synthetic traffic generator with
**XPath selectors bound to specific DOM ids and element tags**, for example:

```
//h5[@id="instrumentPrice"]      //p[@id="order-id"]
//button[@id="submitButton"]     //input[@id="amount"]
```

It also matches the `instrument-card` and `owned-instrument` **class names**.

Changing or removing one of those ids, changing the element's tag, or renaming
those classes **breaks load generation**. The frontend tests cover only part of
that contract: `src/frontend/src/test/navigation/Navigation.test.tsx` checks
the ids, hrefs, text and `nav-link` class of the five existing sidebar links
(`nav-home`, `nav-instruments`, `nav-deposit`, `nav-withdraw` and
`nav-credit-card`), and no frontend test checks the other existing ids or
classes in `selectors.ts`, so passing tests are no substitute for reading it.
Check `selectors.ts` before touching markup, and keep ids unique.

### Portfolio Insights ids and classes

The ids and classes below are one contract shared by three consumers: the
`portfolio_insights_alert` visit, through the selectors it binds in
`src/loadgen/src/selectors.ts`; the browser check
`src/loadgen/verification/portfolio-insights-page-check.mjs`; and the frontend
tests under `src/frontend/src/test/`. Each list below names the consumers that
read it. Changing or removing one of them, changing an element's tag, or
renaming one of the classes **breaks load generation, the browser check or the
frontend tests**. Check `selectors.ts` and the browser check before touching
this markup.

Bound by `selectors.ts`, so the element tag matters. The frontend tests query
them too, and the browser check opens the page through the link and the root
and reads the rows:

- `a#nav-portfolio-insights`: the sidebar `NavLink`, rendered only while the
  flag is on
- `div#portfolio-insights`: the page root
- `select#alert-type`, `select#alert-instrument` and `select#alert-direction`;
  an `option[@value!=""]` of `select#alert-instrument` signals that the
  instruments have loaded
- `input#alert-threshold` (`type="text"`, `inputMode="decimal"`)
- `button#alert-submit`
- `output#alert-created-id`, rendered after each 201: `value` is the new alert
  id and `data-threshold` the normalised threshold token the create request sent
- `output#alert-deleted-id`, rendered after each DELETE 204: `value` is the
  deleted id
- `li[data-alert-id="<id>"]` alert rows, and their `button.alert-delete`

Other ids, read by the browser check and the frontend tests:
`insights-total-value`, `insights-total-invested`, `insights-unrealized-pnl`,
`insights-unrealized-pnl-percent`, `insights-largest-position`,
`insights-risk-badge`, `insights-allocations` (the allocation table),
`insights-empty-state`, `alerts-panel` and `alert-notifications`.

Other ids, queried by the frontend tests; the browser check reads them only
through the id form described next: `insights-loading` (rendered inside the
persistent `role="status"` region `insights-status`), `insights-error`,
`insights-disclaimer`, `alert-form`, `alert-form-error`, `alerts-list` and
`alerts-empty`.

Whenever the flag is off, the browser check visits `/insights` directly and
fails if the page shows, even for a moment, any element whose id has the
feature's form: `nav-portfolio-insights`, `portfolio-insights`, or `insights-`,
`alert-` or `alerts-` followed by 1 to 64 lowercase letters, digits or
hyphens. Keep every feature id, new ones included, in that form, or that check
cannot see it.

Classes: `alert-item`, `alert-toggle`, `alert-notification` (on items that
also carry the `data-notification-id` the browser check reads) and
`alert-acknowledge` are read by the browser check and the frontend tests;
`alert-disable` by the frontend tests; `alert-delete` is the class
`selectors.ts` binds (above), and the frontend tests query it too. The browser
check also observes the existing `.toast-container` / `.toast` elements of
`ToastContext`.

The page avoids the ids `submitButton`, `amount`, `price` and `time` that
existing selectors use, and no existing id, class or `/feature-flags`
behaviour changed.

## data-dt-\* attributes

NOTE: data-dt-\* attributes (e.g. data-dt-name, data-dt-children-name, data-dt-features)
are Dynatrace RUM instrumentation tags used for tracking user interactions in analytics.
They are likely not strictly required for the application to function.
