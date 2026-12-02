import "@testing-library/jest-dom/vitest"
import type { ComponentProps } from "react"
import { render, screen, within } from "@testing-library/react"
import userEvent from "@testing-library/user-event"
import {
    AlertList,
    DeletedAlertOutput,
    alertFeedbackLabel,
    alertSummaryText,
} from "../../components/insights/AlertList"
import { AlertNotifications } from "../../components/insights/AlertNotifications"
import { FormatterWrapper } from "../providers"
import type { Alert } from "../../api/alerts/types"
import type { Instrument } from "../../api/instrument/types"

type AlertListProps = ComponentProps<typeof AlertList>
type AlertNotificationsProps = ComponentProps<typeof AlertNotifications>

const INSTRUMENT_ID = "c0000000-0000-4000-8000-000000000001"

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

function makeAlert(overrides: Partial<Alert>): Alert {
    return {
        id: "a1000000-0000-4000-8000-000000000001",
        accountId: "1",
        instrumentId: INSTRUMENT_ID,
        type: "TARGET_PRICE",
        direction: "ABOVE",
        threshold: 10,
        enabled: true,
        armingRevision: 1,
        triggeredAt: null,
        triggerValue: null,
        acknowledged: false,
        createdAt: "2026-01-01T09:00:00Z",
        ...overrides,
    }
}

const armed = makeAlert({ id: "a1000000-0000-4000-8000-000000000001" })
const triggered = makeAlert({
    id: "a1000000-0000-4000-8000-000000000002",
    triggeredAt: "2026-01-01T10:00:00Z",
    triggerValue: 10.5,
})
const disabled = makeAlert({
    id: "a1000000-0000-4000-8000-000000000003",
    enabled: false,
})
// A trigger survives a disable, and the row still offers only "Enable".
const disabledAfterTrigger = makeAlert({
    id: "a1000000-0000-4000-8000-000000000004",
    enabled: false,
    triggeredAt: "2026-01-01T10:00:00Z",
    triggerValue: 10.5,
})

function renderList(overrides: Partial<AlertListProps> = {}): void {
    render(
        <FormatterWrapper>
            <AlertList
                alerts={[armed, triggered, disabled, disabledAfterTrigger]}
                instruments={instruments}
                onSetEnabled={vi.fn()}
                onDelete={vi.fn()}
                pendingIds={new Set<string>()}
                rowErrors={new Map<string, readonly string[]>()}
                {...overrides}
            />
        </FormatterWrapper>
    )
}

function renderNotifications(
    overrides: Partial<AlertNotificationsProps> = {}
): HTMLElement {
    const { container } = render(
        <FormatterWrapper>
            <AlertNotifications
                notifications={[triggered]}
                instruments={instruments}
                onAcknowledge={vi.fn()}
                pendingIds={new Set<string>()}
                errors={new Map<string, string>()}
                {...overrides}
            />
        </FormatterWrapper>
    )
    return container
}

/** The loadgen row selector `//li[@data-alert-id="<id>"]`, as CSS. */
function row(id: string): HTMLElement {
    const element = document.querySelector<HTMLElement>(
        `li[data-alert-id="${id}"]`
    )
    if (element === null) throw new Error(`No alert row [${id}] rendered`)
    return element
}

afterEach(() => {
    vi.useRealTimers()
    vi.restoreAllMocks()
})

it.each<{
    state: string
    alert: Alert
    actions: { name: string; className: string }[]
}>([
    {
        state: "armed",
        alert: armed,
        actions: [
            { name: "Disable", className: "alert-toggle" },
            { name: "Delete", className: "alert-delete" },
        ],
    },
    {
        state: "triggered",
        alert: triggered,
        actions: [
            { name: "Re-arm", className: "alert-toggle" },
            { name: "Disable", className: "alert-disable" },
            { name: "Delete", className: "alert-delete" },
        ],
    },
    {
        state: "disabled",
        alert: disabled,
        actions: [
            { name: "Enable", className: "alert-toggle" },
            { name: "Delete", className: "alert-delete" },
        ],
    },
    {
        state: "disabled after trigger",
        alert: disabledAfterTrigger,
        actions: [
            { name: "Enable", className: "alert-toggle" },
            { name: "Delete", className: "alert-delete" },
        ],
    },
])("alertList_rowState_showsActions ($state)", ({ alert, actions }) => {
    renderList()
    const scope = within(row(alert.id))

    // `getByRole` throws on a missing or repeated label, so the lookups and
    // the count together pin the row to exactly these actions.
    for (const { name, className } of actions) {
        expect(scope.getByRole("button", { name })).toHaveClass(className)
    }
    expect(scope.getAllByRole("button")).toHaveLength(actions.length)
})

it.each<{ action: string; alert: Alert; name: string; enabled: boolean }>([
    { action: "armed Disable", alert: armed, name: "Disable", enabled: false },
    {
        action: "triggered Re-arm",
        alert: triggered,
        name: "Re-arm",
        enabled: true,
    },
    {
        action: "triggered Disable",
        alert: triggered,
        name: "Disable",
        enabled: false,
    },
    {
        action: "disabled Enable",
        alert: disabled,
        name: "Enable",
        enabled: true,
    },
])(
    "alertList_action_sendsEnabledValue ($action)",
    async ({ alert, name, enabled }) => {
        const user = userEvent.setup({ delay: null })
        const onSetEnabled = vi.fn<AlertListProps["onSetEnabled"]>()
        renderList({ onSetEnabled })

        await user.click(within(row(alert.id)).getByRole("button", { name }))

        expect(onSetEnabled.mock.calls).toEqual([[alert.id, enabled]])
    }
)

it("alertList_delete_callsHandler", async () => {
    const user = userEvent.setup({ delay: null })
    const onDelete = vi.fn<AlertListProps["onDelete"]>()
    renderList({ onDelete })

    await user.click(
        within(row(triggered.id)).getByRole("button", { name: "Delete" })
    )

    expect(onDelete.mock.calls).toEqual([[triggered.id]])
})

it("alertList_deleted_rendersDeletedIdOutput", () => {
    render(<DeletedAlertOutput deletedId={armed.id} />)

    // Loadgen's `//output[@id="alert-deleted-id"][@value="<id>"]` reads the
    // attribute, not the element's text; exactly one such output exists.
    const outputs = Array.from(
        document.querySelectorAll("output#alert-deleted-id")
    )
    expect(
        outputs.map((output) => ({
            value: output.getAttribute("value"),
            text: output.textContent,
        }))
    ).toEqual([{ value: armed.id, text: armed.id }])
})

it("deletedAlertOutput_deleted_rendersLabelledReceipt", () => {
    const { container } = render(<DeletedAlertOutput deletedId={armed.id} />)

    // Worded and styled like the "Created alert <id>" receipt: a labelled
    // `p.form-hint` around the output loadgen binds, which keeps the id as
    // its value and text.
    const receipt = container.firstElementChild
    const output = receipt?.querySelector("output#alert-deleted-id")
    expect({
        tag: receipt?.tagName,
        className: receipt?.className,
        text: receipt?.textContent,
        output: {
            value: output?.getAttribute("value"),
            text: output?.textContent,
        },
    }).toEqual({
        tag: "P",
        className: "form-hint",
        text: `Deleted alert ${armed.id}`,
        output: { value: armed.id, text: armed.id },
    })
})

it("deletedAlertOutput_noDelete_rendersNothing", () => {
    const { container } = render(<DeletedAlertOutput deletedId={null} />)

    expect(container).toBeEmptyDOMElement()
})

it("alertList_rowErrors_showsEachMessageBesideItsRow", () => {
    renderList({
        rowErrors: new Map([
            [armed.id, ["This alert no longer exists."]],
            [triggered.id, ["Something went wrong. Please try again later."]],
        ]),
    })

    const messagesOf = (id: string) =>
        within(row(id))
            .queryAllByRole("alert")
            .map((message) => message.textContent)
    expect({
        armed: messagesOf(armed.id),
        triggered: messagesOf(triggered.id),
        disabled: messagesOf(disabled.id),
    }).toEqual({
        armed: ["This alert no longer exists."],
        triggered: ["Something went wrong. Please try again later."],
        disabled: [],
    })
})

it.each<{ scenario: string; messages: string[]; shown: string[] }>([
    {
        scenario: "two messages",
        messages: [
            "Something went wrong. Please try again later.",
            "This alert no longer exists.",
        ],
        shown: [
            "Something went wrong. Please try again later.",
            "This alert no longer exists.",
        ],
    },
    {
        scenario: "two messages, other order",
        messages: [
            "This alert no longer exists.",
            "Something went wrong. Please try again later.",
        ],
        shown: [
            "This alert no longer exists.",
            "Something went wrong. Please try again later.",
        ],
    },
    {
        scenario: "one message twice",
        messages: [
            "Something went wrong. Please try again later.",
            "Something went wrong. Please try again later.",
        ],
        shown: ["Something went wrong. Please try again later."],
    },
])(
    "alertList_rowWithSeveralErrors_showsEachDistinctMessageInOrder ($scenario)",
    ({ messages, shown }) => {
        renderList({ rowErrors: new Map([[armed.id, messages]]) })

        expect(
            Array.from(
                row(armed.id).querySelectorAll(
                    'span.field-error[role="alert"]'
                ),
                (message) => message.textContent
            )
        ).toEqual(shown)
    }
)

it("alertSummaryText_alert_matchesRowWording", () => {
    expect([
        alertSummaryText(armed, instruments),
        alertSummaryText(
            makeAlert({
                type: "PROFIT_LOSS",
                direction: "BELOW",
                threshold: 2.5,
                instrumentId: "9f3c2b1a-0000-4000-8000-000000000009",
            }),
            instruments
        ),
        // The instrument is isolated between FSI U+2068 and PDI U+2069.
    ]).toEqual([
        "\u2068EasyTravel\u2069 Price Above 10",
        "\u20689f3c2b1a\u2069 P/L % Below 2.5",
    ])
})

const CAPTURED_LABEL = "\u2068EasyTravel\u2069 Price Above 10"

// A full UUID, so its first 8 characters differ from the whole id.
const UNLABELLED_ID = "d4e5f6a7-0000-4000-8000-000000000008"

it.each<{
    scenario: string
    labels: ReadonlyMap<string, string>
    id: string
    label: string
}>([
    {
        scenario: "label captured",
        labels: new Map([[armed.id, CAPTURED_LABEL]]),
        id: armed.id,
        label: CAPTURED_LABEL,
    },
    {
        scenario: "nothing captured",
        labels: new Map<string, string>(),
        id: UNLABELLED_ID,
        label: "Alert d4e5f6a7",
    },
    {
        scenario: "only another alert's label captured",
        labels: new Map([[armed.id, CAPTURED_LABEL]]),
        id: UNLABELLED_ID,
        label: "Alert d4e5f6a7",
    },
])(
    "alertFeedbackLabel_labels_returnsCapturedLabelOrShortId ($scenario)",
    ({ labels, id, label }) => {
        expect(alertFeedbackLabel(labels, id)).toBe(label)
    }
)

it("alertList_noAlerts_showsEmpty", () => {
    renderList({ alerts: [] })

    expect(document.querySelector("p#alerts-empty")).toHaveTextContent(
        /^No alerts yet\.$/
    )
})

// Ten minutes after `triggered`, the age `formatDate` would print as
// "10 minutes ago".
const STATUS_CLOCK = "2026-01-01T10:10:00Z"

// en-US short time of the trigger, never a relative phrase or a date; the
// hour depends on the host time zone.
const TRIGGERED_AT_CLOCK_TIME = /^Triggered at \d{1,2}:\d{2} [AP]M \(10\.5\)$/

it.each<{ state: string; alert: Alert; status: string | RegExp }>([
    { state: "armed", alert: armed, status: "Armed" },
    {
        state: "triggered minutes ago",
        alert: triggered,
        status: TRIGGERED_AT_CLOCK_TIME,
    },
    {
        state: "triggered on an earlier day",
        alert: makeAlert({
            id: "a1000000-0000-4000-8000-000000000007",
            triggeredAt: "2025-12-29T10:00:00Z",
            triggerValue: 10.5,
        }),
        status: TRIGGERED_AT_CLOCK_TIME,
    },
    {
        state: "triggered, unparsable time",
        alert: makeAlert({
            id: "a1000000-0000-4000-8000-000000000005",
            triggeredAt: "not-a-date",
            triggerValue: 10.5,
        }),
        status: "Triggered at not-a-date (10.5)",
    },
    { state: "disabled", alert: disabled, status: "Disabled" },
    {
        state: "disabled after trigger",
        alert: disabledAfterTrigger,
        status: "Disabled",
    },
])("alertList_rowState_showsStatus ($state)", ({ alert, status }) => {
    // Mocks only `Date`, so each row's age is fixed whatever the host clock.
    vi.setSystemTime(STATUS_CLOCK)
    renderList({ alerts: [alert] })

    expect(within(row(alert.id)).getByText(status)).toBeInTheDocument()
})

it.each<{ scenario: string; alert: Alert; name: string }>([
    { scenario: "listed instrument", alert: armed, name: "EasyTravel" },
    {
        scenario: "unlisted instrument",
        alert: makeAlert({
            id: "a1000000-0000-4000-8000-000000000006",
            instrumentId: "9f3c2b1a-0000-4000-8000-000000000009",
        }),
        name: "9f3c2b1a",
    },
])("alertList_row_showsInstrumentName ($scenario)", ({ alert, name }) => {
    renderList({ alerts: [alert] })

    expect(within(row(alert.id)).getByText(name)).toBeInTheDocument()
})

// An override (RLO U+202E) after a stray PDI (U+2069): that PDI would end a
// bare isolate early and let the override reverse the text after the name.
const HOSTILE_NAME = "Acme\u2069 \u202eCorp"
const hostileInstruments: Instrument[] = [
    { ...instruments[0], name: HOSTILE_NAME },
]

function renderRowOf(catalog: Instrument[]): void {
    renderList({ alerts: [armed], instruments: catalog })
}

function renderNotificationOf(catalog: Instrument[]): void {
    renderNotifications({ instruments: catalog })
}

// A plain name keeps its exact text; a hostile one gains the FSI (U+2068)
// that closes its stray PDI inside the isolate.
it.each<{
    sink: string
    name: string
    renderSink: (catalog: Instrument[]) => void
    catalog: Instrument[]
    textId: string
    expected: { isolates: string[]; text: string }
}>([
    {
        sink: "alert row",
        name: "plain",
        renderSink: renderRowOf,
        catalog: instruments,
        textId: `alert-summary-${armed.id}`,
        expected: {
            isolates: ["EasyTravel"],
            text: "EasyTravel Price Above 10",
        },
    },
    {
        sink: "alert row",
        name: "hostile",
        renderSink: renderRowOf,
        catalog: hostileInstruments,
        textId: `alert-summary-${armed.id}`,
        expected: {
            isolates: [`\u2068${HOSTILE_NAME}`],
            text: `\u2068${HOSTILE_NAME} Price Above 10`,
        },
    },
    {
        sink: "notification",
        name: "plain",
        renderSink: renderNotificationOf,
        catalog: instruments,
        textId: `alert-notification-text-${triggered.id}`,
        expected: {
            isolates: ["EasyTravel"],
            text: "EasyTravel Price above 10 (now 10.5)",
        },
    },
    {
        sink: "notification",
        name: "hostile",
        renderSink: renderNotificationOf,
        catalog: hostileInstruments,
        textId: `alert-notification-text-${triggered.id}`,
        expected: {
            isolates: [`\u2068${HOSTILE_NAME}`],
            text: `\u2068${HOSTILE_NAME} Price above 10 (now 10.5)`,
        },
    },
])(
    "alertInstrumentName_rendered_isolatedInBdi ($sink, $name name)",
    ({ renderSink, catalog, textId, expected }) => {
        renderSink(catalog)

        const text = document.getElementById(textId)
        expect({
            isolates: Array.from(
                text?.querySelectorAll("bdi.insights-instrument-name") ?? [],
                (isolate) => isolate.textContent
            ),
            text: text?.textContent,
        }).toEqual(expected)
    }
)

it("alertNotifications_acknowledge_callsHandler", async () => {
    const user = userEvent.setup({ delay: null })
    const onAcknowledge = vi.fn<AlertNotificationsProps["onAcknowledge"]>()
    renderNotifications({ onAcknowledge })

    await user.click(screen.getByRole("button", { name: "Acknowledge" }))

    expect(onAcknowledge.mock.calls).toEqual([[triggered.id]])
})

// The trigger value differs from the threshold, so the item shows which one
// it prints where.
it.each<{ type: string; notification: Alert; text: RegExp }>([
    {
        type: "TARGET_PRICE",
        notification: triggered,
        text: /^EasyTravel Price above 10 \(now 10\.5\)$/,
    },
    {
        type: "PROFIT_LOSS",
        notification: makeAlert({
            id: "a1000000-0000-4000-8000-000000000008",
            type: "PROFIT_LOSS",
            direction: "BELOW",
            threshold: -2.5,
            triggeredAt: "2026-01-01T10:00:00Z",
            triggerValue: -3.75,
        }),
        text: /^EasyTravel P\/L below -2\.5 \(now -3\.75\)$/,
    },
])(
    "alertNotifications_item_showsTypeDirectionThresholdAndTriggerValue ($type)",
    ({ notification, text }) => {
        renderNotifications({ notifications: [notification] })

        expect(
            document.getElementById(
                `alert-notification-text-${notification.id}`
            )
        ).toHaveTextContent(text)
    }
)

it("alertNotifications_error_showsMessageInsideItem", () => {
    renderNotifications({
        errors: new Map([[triggered.id, "This alert no longer exists."]]),
    })

    const item = document.querySelector<HTMLElement>(
        `li.alert-notification[data-notification-id="${triggered.id}"]`
    )
    if (item === null) throw new Error("No notification item rendered")
    expect(within(item).getByRole("alert")).toHaveTextContent(
        /^This alert no longer exists\.$/
    )
})

it("alertNotifications_item_hasNoAlertRowAttribute", () => {
    renderNotifications()

    // Loadgen's row selectors match `data-alert-id`; a notification for the
    // same alert must never be taken for its row.
    const items = Array.from(
        document.querySelectorAll(
            "ul#alert-notifications > li.alert-notification"
        )
    )
    expect(
        items.map((item) => ({
            alertRow: item.hasAttribute("data-alert-id"),
            acknowledge:
                item.querySelector("button.alert-acknowledge") !== null,
        }))
    ).toEqual([{ alertRow: false, acknowledge: true }])
})

it("alertNotifications_none_rendersNothing", () => {
    const container = renderNotifications({ notifications: [] })

    expect(container).toBeEmptyDOMElement()
})
