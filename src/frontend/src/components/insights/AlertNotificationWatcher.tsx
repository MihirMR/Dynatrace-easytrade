import { useEffect, useRef } from "react"
import { flushSync } from "react-dom"
import { useQueryClient } from "@tanstack/react-query"
import type { Alert } from "../../api/alerts/types"
import { loggableError } from "../../api/http"
import type { Instrument } from "../../api/instrument/types"
import { useToast } from "../../contexts/ToastContext/context"
import { useAuthUser } from "../../contexts/UserContext/context"
import { useAlertNotificationsQuery } from "../../hooks/useAlerts"
import { usePortfolioInsightsFlag } from "../../hooks/useFeatureFlags"
import {
    hasBeenShown,
    markShown,
    notificationKey,
} from "../../utils/alertNotificationTracker"
import {
    findInstrumentName,
    formatAlertNumber,
    isolateText,
} from "../../utils/alertValidation"
import {
    type FeatureContext,
    featureResultContext,
    isCurrentFeatureContext,
    isFeatureDisabledError,
} from "../../utils/portfolioInsightsFeature"
import { featureFlagKeys, instrumentKeys } from "../../utils/queryKeys"

function toastMessage(
    notification: Alert,
    instruments: Instrument[] | undefined
): string {
    const instrument =
        findInstrumentName(instruments, notification.instrumentId) ??
        `instrument ${notification.instrumentId.slice(0, 8)}`
    const kind = notification.type === "TARGET_PRICE" ? "Price" : "P/L"
    const direction = notification.direction === "ABOVE" ? "above" : "below"
    const threshold = formatAlertNumber(notification.threshold)
    const now = formatAlertNumber(notification.triggerValue ?? 0)
    // The Toast shows one plain string, so the instrument is isolated inside
    // it: no name reorders the condition and values after it.
    return `Alert triggered: ${isolateText(instrument)} ${kind} ${direction} ${threshold} (now ${now})`
}

/**
 * The scope a poll's Toasts belong to: the account, session and activation
 * of the request that produced the poll.
 */
function toastScope(produced: FeatureContext): string {
    return JSON.stringify([
        produced.userId,
        produced.session,
        produced.activation,
    ])
}

/**
 * Dismisses every visible Toast whose text is one of `messages`, each through
 * its own Dismiss button, and leaves every other Toast alone. The shared
 * Toast provider is used as is, and it offers only `showToast` and that
 * button, so the button is the only way to end a delivered Toast before its
 * 4 s timer. Every copy of a message toasted twice is dismissed, and a
 * message whose Toast has already dismissed itself matches nothing.
 */
function dismissToasts(messages: ReadonlySet<string>): void {
    if (messages.size === 0) return
    document.querySelectorAll(".toast-container .toast").forEach((toast) => {
        const text = toast.querySelector(".toast-message")?.textContent ?? null
        if (text === null || !messages.has(text)) return
        const close = toast.querySelector(".toast-close")
        if (close instanceof HTMLElement) close.click()
    })
}

/**
 * The Dismiss button of `node` while it is an alert Toast on screen, `null`
 * for any other node. Only this watcher shows info Toasts, so the variant
 * class tells its Toasts from those of every other component.
 */
function alertToastDismiss(node: Node): HTMLElement | null {
    if (!(node instanceof Element) || !node.isConnected) return null
    if (!node.matches(".toast-info")) return null
    const close = node.querySelector(".toast-close")
    return close instanceof HTMLElement ? close : null
}

/**
 * The Dismiss button of the nearest alert Toast still on screen, walking the
 * siblings from `start` in the `step` direction. A sibling removed in the
 * same batch, as when two Toasts time out together, has no neighbours left,
 * so the walk continues from those its removal record kept.
 */
function nearestAlertToastDismiss(
    start: Node | null,
    step: "nextSibling" | "previousSibling",
    removals: ReadonlyMap<Node, MutationRecord>
): HTMLElement | null {
    let node: Node | null = start
    while (node !== null) {
        if (node.isConnected) {
            const close = alertToastDismiss(node)
            if (close !== null) return close
            node = node[step]
        } else {
            node = removals.get(node)?.[step] ?? null
        }
    }
    return null
}

/**
 * Keeps keyboard focus in place when an alert Toast that holds it goes,
 * whether its Dismiss was pressed or its 4 s ran out. The shared Toast
 * provider removes the Toast's element, and the browser then drops focus to
 * the page body, which leaves a keyboard user with no control in focus.
 * Focus moves instead to the Dismiss of the nearest alert Toast still on
 * screen, the next one first, else back to the element it came from when
 * it entered the Toasts, if that is still on the page and enabled, else it
 * stays on the body. It moves only when the removed Toast held focus and
 * focus is still on the body, so it is never taken from where the user put
 * it, and the Toasts of other components keep the provider's behaviour.
 * Returns the cleanup that stops it.
 */
function keepFocusOnAlertToasts(container: Element): () => void {
    // The element inside the Toasts that last took focus, `null` while focus
    // is anywhere else.
    let focused: Element | null = null
    // The element focus came from when it entered the Toasts.
    let returnTarget: HTMLElement | null = null

    const onFocusIn = (event: FocusEvent): void => {
        const target = event.target
        if (!(target instanceof Element) || !container.contains(target)) {
            focused = null
            returnTarget = null
            return
        }
        // Only an entry from outside sets where to return; a move between
        // Toasts, or to the next one after a Toast went, keeps it.
        if (focused === null) {
            const origin = event.relatedTarget
            returnTarget =
                origin instanceof HTMLElement && !container.contains(origin)
                    ? origin
                    : null
        }
        focused = target
    }

    // Focus that leaves for nothing, as when the user clicks the page or the
    // window loses focus, no longer belongs to the Toast, so its later
    // timeout moves nothing. The browser reports the removal of a focused
    // element the same way, before it is detached, so whether the element
    // is still on the page is checked one microtask later, which runs before
    // the observer below sees the removal.
    const onFocusOut = (event: FocusEvent): void => {
        const target = event.target
        if (event.relatedTarget !== null || !(target instanceof Element)) return
        if (target !== focused) return
        queueMicrotask(() => {
            if (focused !== target || !target.isConnected) return
            focused = null
            returnTarget = null
        })
    }

    const observer = new MutationObserver((records: MutationRecord[]) => {
        const removals = new Map<Node, MutationRecord>()
        for (const record of records) {
            record.removedNodes.forEach((node) => removals.set(node, record))
        }
        for (const [removed, record] of removals) {
            if (focused === null || !removed.contains(focused)) continue
            // The removed Toast held focus, so nothing in it can hold it now.
            const origin = returnTarget
            focused = null
            returnTarget = null
            // Other components' Toasts leave focus where the browser puts it,
            // as they always have, and focus the browser or another handler
            // already moved off the body stays where it is.
            if (!(removed instanceof Element)) return
            if (!removed.matches(".toast-info")) return
            const active = document.activeElement
            if (active !== null && active !== document.body) return
            const next =
                nearestAlertToastDismiss(
                    record.nextSibling,
                    "nextSibling",
                    removals
                ) ??
                nearestAlertToastDismiss(
                    record.previousSibling,
                    "previousSibling",
                    removals
                )
            if (next !== null) {
                // Recorded first, so the focus event reads as a move between
                // Toasts and keeps the element to return to after the last.
                focused = next
                returnTarget = origin
                next.focus()
                return
            }
            // The origin was outside the Toasts when focus left it, and
            // `focus` passes over it if it has since left the page or been
            // disabled, so focus then stays on the body.
            origin?.focus()
            return
        }
    })

    // Listened to in the capture phase, so no handler of the page that stops
    // a focus event on its way up hides that move from the watcher.
    document.addEventListener("focusin", onFocusIn, true)
    document.addEventListener("focusout", onFocusOut, true)
    observer.observe(container, { childList: true })
    return () => {
        observer.disconnect()
        document.removeEventListener("focusin", onFocusIn, true)
        document.removeEventListener("focusout", onFocusOut, true)
    }
}

/**
 * Polls the account's unacknowledged notifications while Portfolio Insights
 * is on and shows one info Toast per triggered arming. Renders no markup.
 *
 * Results that arrive after a logout, an account switch or a shutdown never
 * reach `data`: the shared notifications query discards them. A poll it did
 * publish carries the account, session and activation of the request that
 * produced it, and the Toast effect delivers it only while those still hold.
 * That covers a change landing after a render commits a poll and before
 * React runs its effects, and a poll still cached from an earlier session,
 * shown again after a switch away and back, which is never toasted under the
 * later one. A current 403 is shut down by the shared feature request guard;
 * any other poll failure is logged and the next poll retries.
 *
 * A delivered Toast lasts only as long as the scope of the poll it came
 * from: that poll's account, session and activation, while the flag is on.
 * The Toast effect collects the armings not yet shown and requests their
 * Toasts one microtask after it runs, only if that scope is still live and
 * the poll's request and the flag state still hold, and through `flushSync`,
 * so the provider commits each one before the scope can end. An arming is
 * recorded as shown only there, as its Toast is requested: one whose scope
 * ends first is not recorded, so it toasts once after a re-login as the same
 * account or a resume of the feature. When the scope ends, because
 * the watcher unmounts (as at logout), the account, session or activation
 * changes, or the flag turns off, the watcher dismisses the Toasts it
 * delivered in that scope that are still visible, so none of an earlier
 * account's figures stays on screen for the rest of its 4 s. Toasts of
 * other components are never touched.
 *
 * Keyboard focus on an alert Toast survives that Toast going, by its
 * Dismiss or its 4 s: from mount to unmount the watcher observes the
 * provider's Toast container and moves focus to the nearest alert Toast
 * still on screen, else back to where focus came from, as
 * `keepFocusOnAlertToasts` describes. Focus elsewhere, and focus on the
 * Toasts of other components, is left to the browser as before.
 */
export function AlertNotificationWatcher(): null {
    const { userId } = useAuthUser()
    const flag = usePortfolioInsightsFlag()
    const queryClient = useQueryClient()
    const { showToast } = useToast()
    const { data, dataUpdatedAt, error } = useAlertNotificationsQuery(
        userId,
        flag && userId !== ""
    )
    // The scope the shown poll's Toasts belong to, `null` while the flag is
    // off or no poll produced for this account is shown. Polls of one scope
    // share its key, so an ordinary re-poll keeps the scope.
    const shownContext =
        flag && data !== undefined ? featureResultContext(data) : undefined
    const scope =
        shownContext !== undefined && shownContext.userId === userId
            ? toastScope(shownContext)
            : null
    // The messages toasted in each scope that has not ended yet.
    const delivered = useRef(new Map<string, Set<string>>())
    // The scope whose effect below is mounted, `null` once it has ended.
    const liveScope = useRef<string | null>(null)

    // Runs once per mount: the Toast provider above the watcher renders its
    // container and keeps it for the watcher's whole life. Without that
    // provider no Toast is ever shown, so there is no focus to keep.
    useEffect(() => {
        const container = document.querySelector(".toast-container")
        if (container === null) return
        return keepFocusOnAlertToasts(container)
    }, [])

    // Ends every scope other than the one now shown, and on unmount every
    // scope, by dismissing its Toasts that are still visible. The end waits
    // one microtask: StrictMode re-runs this effect at once for the same
    // scope, which makes it live again first and so keeps its Toasts.
    useEffect(() => {
        const records = delivered.current
        liveScope.current = scope
        return () => {
            liveScope.current = null
            queueMicrotask(() => {
                const ended = new Set<string>()
                for (const [key, messages] of records) {
                    if (key === liveScope.current) continue
                    records.delete(key)
                    messages.forEach((message) => ended.add(message))
                }
                dismissToasts(ended)
            })
        }
    }, [scope])

    // `dataUpdatedAt` re-runs delivery when a poll returns equal
    // notifications, which keep their reference but carry the context of the
    // poll that just returned them.
    useEffect(() => {
        if (!flag || data === undefined) return
        // Checked against the poll's own request, through the shared
        // activation owner, and against the shared flag state, so a poll
        // that is no longer current for the account shown is neither toasted
        // nor recorded as shown.
        const produced = featureResultContext(data)
        if (
            produced === undefined ||
            produced.userId !== userId ||
            !isCurrentFeatureContext(produced) ||
            queryClient.getQueryData<boolean>(
                featureFlagKeys.portfolioInsights
            ) !== true
        ) {
            return
        }
        // Names come from the instruments query the pages already fill; the
        // watcher never requests them itself.
        const instruments = queryClient.getQueryData<Instrument[]>(
            instrumentKeys.byUser(userId)
        )
        const deliveredIn = toastScope(produced)
        // Only collected here; each arming is recorded as shown below, as its
        // Toast is requested, so one whose scope ends first stays unrecorded.
        const candidates: { key: string; message: string }[] = []
        for (const notification of data) {
            if (notification.triggeredAt === null) continue
            const key = notificationKey(notification)
            if (hasBeenShown(key)) continue
            candidates.push({
                key,
                message: toastMessage(notification, instruments),
            })
        }
        if (candidates.length === 0) return
        // Requested one microtask later, because React commits nothing
        // synchronously from inside an effect, and only while their scope is
        // still live and the poll's request and the flag state still hold:
        // a logout, account switch or shutdown can land in between, before
        // the watcher re-renders. Under `flushSync` the provider commits them
        // at once, so each is on screen before its scope can end.
        queueMicrotask(() => {
            if (
                liveScope.current !== deliveredIn ||
                !isCurrentFeatureContext(produced) ||
                queryClient.getQueryData<boolean>(
                    featureFlagKeys.portfolioInsights
                ) !== true
            ) {
                return
            }
            // Each arming is checked again, because another run may have
            // requested it since this one collected it: a StrictMode repeat
            // run, a re-render with the same poll, or the same arming spelled
            // in other letters within one poll. It is then recorded as shown
            // and its Toast requested together, inside `flushSync`, so the
            // first request wins and no arming is recorded without its Toast.
            const messages: string[] = []
            flushSync(() => {
                for (const { key, message } of candidates) {
                    if (hasBeenShown(key)) continue
                    markShown(key)
                    showToast(message, "info")
                    messages.push(message)
                }
            })
            if (messages.length === 0) return
            // Remembered under their scope, so the end of that scope
            // dismisses them.
            const shown =
                delivered.current.get(deliveredIn) ?? new Set<string>()
            for (const message of messages) shown.add(message)
            delivered.current.set(deliveredIn, shown)
        })
    }, [data, dataUpdatedAt, flag, userId, queryClient, showToast])

    // A 403 ends in the feature shutdown that the notifications query runs
    // itself, so only other poll failures are logged here.
    useEffect(() => {
        if (error && !isFeatureDisabledError(error)) {
            console.error(
                "[AlertNotificationWatcher] notification poll failed",
                loggableError(error, userId)
            )
        }
    }, [error])

    return null
}
