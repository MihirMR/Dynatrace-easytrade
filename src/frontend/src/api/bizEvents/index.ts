import type { DepositRequest, WithdrawRequest } from "../creditCard"
import type { QuickTransactionRequest } from "../transaction"
import type { RiskLevel } from "../portfolioInsights/types"
import type { AlertType, AlertDirection } from "../alerts/types"

export class BizEvents {
    private static sendBizEvent(type: string, body: unknown): void {
        const dynatrace = window.dynatrace
        const dtrum = window.dtrum
        if (dynatrace === undefined) {
            console.log(
                `Dynatrace OneAgent not injected, bizevent [${type}] will not be sent.`
            )
            return
        }
        try {
            dynatrace.sendBizEvent(type, body)
        } catch (err) {
            console.error(`Error when sending bizevent [${type}]`, err)
            dtrum?.reportError(err)
        }
    }

    static depositStart(body: DepositRequest): void {
        this.sendBizEvent("com.easytrade.deposit.start", body)
    }

    static depositFinish(): void {
        this.sendBizEvent("com.easytrade.deposit.finish", {
            status: "finished",
        })
    }

    static depositError(message: string): void {
        this.sendBizEvent("com.easytrade.deposit.error", {
            status: "error",
            message,
        })
    }

    static withdrawStart(body: WithdrawRequest): void {
        this.sendBizEvent("com.easytrade.withdraw.start", body)
    }

    static withdrawFinish(): void {
        this.sendBizEvent("com.easytrade.withdraw.finish", {
            status: "finished",
        })
    }

    static withdrawError(message: string): void {
        this.sendBizEvent("com.easytrade.withdraw.error", {
            status: "error",
            message,
        })
    }

    static sellStart(body: QuickTransactionRequest): void {
        this.sendBizEvent("com.easytrade.sell.start", body)
    }

    static sellFinish(): void {
        this.sendBizEvent("com.easytrade.sell.finish", { status: "finished" })
    }

    static sellError(message: string): void {
        this.sendBizEvent("com.easytrade.sell.error", {
            status: "error",
            message,
        })
    }

    static buyStart(body: QuickTransactionRequest): void {
        this.sendBizEvent("com.easytrade.buy.start", body)
    }

    static buyFinish(): void {
        this.sendBizEvent("com.easytrade.buy.finish", { status: "finished" })
    }

    static buyError(message: string): void {
        this.sendBizEvent("com.easytrade.buy.error", {
            status: "error",
            message,
        })
    }

    static portfolioInsightsView(body: {
        accountId: string
        holdingCount: number
        riskLevel: RiskLevel | null
    }): void {
        this.sendBizEvent("com.easytrade.portfolio-insights.view", body)
    }

    static alertCreate(body: {
        accountId: string
        alertId: string
        type: AlertType
        instrumentId: string
        direction: AlertDirection
        /**
         * The exact normalised decimal text the create request carried, so
         * the event is lossless: a Number would turn `9999999999.99999999`
         * into `10000000000`.
         */
        threshold: string
    }): void {
        this.sendBizEvent("com.easytrade.alert.create", body)
    }
}
