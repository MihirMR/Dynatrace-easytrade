import {
    delExactStatus,
    getJsonWithSignal,
    InvalidResponseError,
    patchJson,
    postExactStatus,
    postJsonText,
    services,
} from "../http"
import {
    isAlertDirection,
    isAlertType,
    validateThreshold,
} from "../../utils/alertValidation"
import { Alert, CreateAlertRequest, CreatedAlert } from "./types"
export * from "./types"

type AlertsDto = {
    results: Alert[]
}

type JsonObject = Record<string, unknown>

function isJsonObject(value: unknown): value is JsonObject {
    return typeof value === "object" && value !== null && !Array.isArray(value)
}

const GUID_PATTERN =
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

/** True for a canonical 8-4-4-4-12 hex GUID string, in either case. */
function isGuid(value: unknown): value is string {
    return typeof value === "string" && GUID_PATTERN.test(value)
}

function isFiniteNumber(value: unknown): value is number {
    return typeof value === "number" && Number.isFinite(value)
}

/**
 * The identity a reply must carry: the account the request ran for and,
 * where the request names them, the alert and the instrument.
 */
type ExpectedIdentity = {
    accountId: string
    id?: string
    instrumentId?: string
}

/**
 * True when both ids name the same account, alert or instrument. Letter case
 * is ignored, because services may write the same GUID in either case.
 */
function sameId(a: string, b: string): boolean {
    return a.toLowerCase() === b.toLowerCase()
}

/**
 * Throws, before any request, unless `value` is a canonical GUID string. A
 * reply must name the request's ids as GUIDs, so a request naming anything
 * else could never be confirmed. The message names only `field`, never the
 * value, which may be a user's id.
 */
function requireRequestGuid(value: string, field: string): void {
    if (!isGuid(value)) {
        throw new Error(`Invalid alert request: ${field}`)
    }
}

/**
 * The entry at `path` as an `Alert`, its values unchanged, or an
 * `InvalidResponseError` naming the first field, in contract order, that
 * breaks the broker's `AlertDTO` shape or the request's identity. The `id`,
 * `accountId` and `instrumentId` must be canonical GUID strings, as the
 * broker writes them, so every decoded alert can address the `{id:guid}`
 * update, delete and acknowledge routes. The `accountId` must be the account
 * in `expected`, and the `id` and `instrumentId` the ones it names, so a
 * reply for another account, alert or instrument is rejected before anything
 * is returned.
 */
function toAlert(
    value: unknown,
    path: string,
    expected: ExpectedIdentity
): Alert {
    if (!isJsonObject(value)) throw new InvalidResponseError(path)
    const invalid = (key: string) => new InvalidResponseError(`${path}.${key}`)
    const {
        id,
        accountId,
        instrumentId,
        type,
        direction,
        threshold,
        enabled,
        armingRevision,
        triggeredAt,
        triggerValue,
        acknowledged,
        createdAt,
    } = value
    if (
        !isGuid(id) ||
        (expected.id !== undefined && !sameId(id, expected.id))
    ) {
        throw invalid("id")
    }
    if (!isGuid(accountId) || !sameId(accountId, expected.accountId)) {
        throw invalid("accountId")
    }
    if (
        !isGuid(instrumentId) ||
        (expected.instrumentId !== undefined &&
            !sameId(instrumentId, expected.instrumentId))
    ) {
        throw invalid("instrumentId")
    }
    if (!isAlertType(type)) throw invalid("type")
    if (!isAlertDirection(direction)) throw invalid("direction")
    if (!isFiniteNumber(threshold)) throw invalid("threshold")
    if (typeof enabled !== "boolean") throw invalid("enabled")
    if (
        typeof armingRevision !== "number" ||
        !Number.isInteger(armingRevision) ||
        armingRevision < 1
    ) {
        throw invalid("armingRevision")
    }
    if (triggeredAt !== null && typeof triggeredAt !== "string") {
        throw invalid("triggeredAt")
    }
    if (triggerValue !== null && !isFiniteNumber(triggerValue)) {
        throw invalid("triggerValue")
    }
    if (typeof acknowledged !== "boolean") throw invalid("acknowledged")
    if (typeof createdAt !== "string") throw invalid("createdAt")
    return {
        id,
        accountId,
        instrumentId,
        type,
        direction,
        threshold,
        enabled,
        armingRevision,
        triggeredAt,
        triggerValue,
        acknowledged,
        createdAt,
    }
}

/**
 * The entry at `path` as a notification: an alert whose current arming has
 * triggered, so its `triggeredAt` and `triggerValue` are set. The alert fields
 * and the identity in `expected` are checked first, so a row that breaks them
 * names the same field in both reads.
 */
function toNotification(
    value: unknown,
    path: string,
    expected: ExpectedIdentity
): Alert {
    const alert = toAlert(value, path, expected)
    if (alert.triggeredAt === null) {
        throw new InvalidResponseError(`${path}.triggeredAt`)
    }
    if (alert.triggerValue === null) {
        throw new InvalidResponseError(`${path}.triggerValue`)
    }
    return alert
}

/**
 * Checks a 200 body against the `{"results": [...]}` alert envelope that the
 * list and the notification reads share, decoding each entry with `toEntry`
 * against the identity in `expected`, before anything renders or toasts an
 * entry. One entry of another account rejects the whole body.
 */
function toAlertsDto(
    body: unknown,
    toEntry: (
        value: unknown,
        path: string,
        expected: ExpectedIdentity
    ) => Alert,
    expected: ExpectedIdentity
): AlertsDto {
    if (!isJsonObject(body)) throw new InvalidResponseError("body")
    const { results } = body
    if (!Array.isArray(results)) throw new InvalidResponseError("results")
    const entries: readonly unknown[] = results
    return {
        results: entries.map((entry, index) =>
            toEntry(entry, `results[${index}]`, expected)
        ),
    }
}

/**
 * Every alert of the account, newest first. An `accountId` that is not a
 * canonical GUID rejects before any request. Aborting `signal` cancels the
 * HTTP read; a 200 whose body breaks the alert contract, or lists an alert of
 * another account, rejects with `InvalidResponseError` before anything is
 * returned.
 */
export async function listAlerts(
    accountId: string,
    signal?: AbortSignal
): Promise<Alert[]> {
    requireRequestGuid(accountId, "accountId")
    const { results } = toAlertsDto(
        await getJsonWithSignal<unknown>(
            `${services.broker()}/alerts?accountId=${accountId}`,
            signal
        ),
        toAlert,
        { accountId }
    )
    return results
}

/**
 * Alerts whose current arming has triggered, most recently triggered first;
 * `unacknowledged` keeps only those not yet acknowledged. An `accountId` that
 * is not a canonical GUID rejects before any request. Aborting `signal`
 * cancels the HTTP read; a 200 whose body breaks the alert contract, lists an
 * alert without its trigger time and value, or lists an alert of another
 * account, rejects with `InvalidResponseError` before anything is returned, so
 * the poll fails instead of its consumers.
 */
export async function listAlertNotifications(
    accountId: string,
    unacknowledged = true,
    signal?: AbortSignal
): Promise<Alert[]> {
    requireRequestGuid(accountId, "accountId")
    const { results } = toAlertsDto(
        await getJsonWithSignal<unknown>(
            `${services.broker()}/alerts/notifications?accountId=${accountId}&unacknowledged=${unacknowledged}`,
            signal
        ),
        toNotification,
        { accountId }
    )
    return results
}

/**
 * Creates an alert. The threshold is spliced into the body as an unquoted
 * JSON number token: a JavaScript number would round `9999999999.99999999`
 * to `10000000000`, and the broker rejects a quoted number. Before any
 * request, an `accountId` or `instrumentId` that is not a canonical GUID
 * rejects, naming that field; then the shared `validateThreshold` enforces
 * the plain decimal grammar, the 10 integer and 8 fractional digit domain and
 * a target price above 0, and rejects with its message otherwise. Only the
 * token it returns is spliced, so the body is always valid JSON. Resolves
 * with the created alert and that token, the threshold exactly as the body
 * carried it. Only the broker's 201 with an `AlertDTO` body resolves; any
 * other status, 2xx included, rejects with `ApiError`, a body that is not
 * valid JSON with `MalformedJsonError`, and one that breaks the alert
 * contract, or names an account or instrument other than the request's, with
 * `InvalidResponseError` before anything is returned, so nothing reports a
 * create the broker did not confirm. Aborting `signal` cancels the HTTP
 * request and its body read, as for each alert write below.
 */
export async function createAlert(
    req: CreateAlertRequest,
    signal?: AbortSignal
): Promise<CreatedAlert> {
    requireRequestGuid(req.accountId, "accountId")
    requireRequestGuid(req.instrumentId, "instrumentId")
    const threshold = validateThreshold(req.type, req.threshold)
    if (!threshold.ok) {
        throw new Error(`Invalid alert threshold: ${threshold.message}`)
    }
    const token = threshold.token
    const head = JSON.stringify({
        accountId: req.accountId,
        type: req.type,
        instrumentId: req.instrumentId,
        direction: req.direction,
    })
    const bodyText = `${head.slice(0, -1)},"threshold":${token}}`
    const body = await postJsonText<unknown>(
        `${services.broker()}/alerts`,
        bodyText,
        201,
        signal
    )
    return {
        alert: toAlert(body, "body", {
            accountId: req.accountId,
            instrumentId: req.instrumentId,
        }),
        threshold: token,
    }
}

/**
 * Enables (re-arming it) or disables alert `id` of `accountId`; returns this
 * update's state. The request stays id-only: `accountId` only checks the
 * reply, so one that is not a canonical GUID rejects before any request, as
 * no reply could confirm it. Only the broker's 200 with an `AlertDTO` body
 * resolves; any other status, 2xx included, rejects with `ApiError` before
 * the body is read, a body that is not valid JSON with `MalformedJsonError`,
 * and one that breaks the alert contract, or names another alert or account,
 * with `InvalidResponseError` before anything is returned.
 */
export async function updateAlertEnabled(
    accountId: string,
    id: string,
    enabled: boolean,
    signal?: AbortSignal
): Promise<Alert> {
    requireRequestGuid(accountId, "accountId")
    const body = await patchJson<unknown>(
        `${services.broker()}/alerts/${id}`,
        { enabled },
        200,
        signal
    )
    return toAlert(body, "body", { accountId, id })
}

/**
 * Deletes an alert together with its notification. Only the broker's 204
 * resolves; any other status, 2xx included, rejects with `ApiError`.
 */
export async function deleteAlert(
    id: string,
    signal?: AbortSignal
): Promise<void> {
    await delExactStatus(`${services.broker()}/alerts/${id}`, 204, signal)
}

/**
 * Acknowledges the notification of the alert's current arming, if any. The
 * request is id-only, with no body. Only the broker's 204 resolves; any other
 * status, 2xx included, rejects with `ApiError`.
 */
export async function acknowledgeAlert(
    id: string,
    signal?: AbortSignal
): Promise<void> {
    await postExactStatus(
        `${services.broker()}/alerts/${id}/acknowledge`,
        204,
        signal
    )
}
