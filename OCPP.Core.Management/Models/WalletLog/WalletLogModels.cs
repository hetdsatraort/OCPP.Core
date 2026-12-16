using System;
using System.Collections.Generic;

namespace OCPP.Core.Management.Models.WalletLog
{
    /// <summary>
    /// Where a wallet entry came from. Not stored: WalletLogController works it out from the columns every
    /// writer already fills (see WalletLogController.SourceOf), so old rows are classified too.
    /// </summary>
    public static class WalletLogSources
    {
        /// <summary>Razorpay top-up (PaymentController): a credit whose AdditionalInfo1 is "OrderId: …"</summary>
        public const string TopUp = "TopUp";
        /// <summary>A session on our own chargers (ChargingSessionController): a debit with a ChargingSessionId</summary>
        public const string Charging = "Charging";
        /// <summary>A session on a partner network (OcpiOrphanSessionService): a debit noted "OCPI partner session …"</summary>
        public const string Roaming = "Roaming";
        /// <summary>Credits and debits made by an administrator (UserController.AddWalletCredits), and anything else</summary>
        public const string Adjustment = "Adjustment";

        public static readonly string[] All = { TopUp, Charging, Roaming, Adjustment };

        public static string Label(string source) => source switch
        {
            TopUp => "Wallet top-up",
            Charging => "Charging session",
            Roaming => "Roaming session",
            Adjustment => "Manual adjustment",
            _ => source
        };
    }

    /// <summary>One wallet credit or debit in the admin wallet log</summary>
    public class WalletLogEntryDto
    {
        public string Id { get; set; }
        public DateTime CreatedOn { get; set; }

        /// <summary>Credit | Debit</summary>
        public string Direction { get; set; }
        /// <summary>TopUp | Charging | Roaming | Adjustment (WalletLogSources)</summary>
        public string Source { get; set; }
        public string SourceLabel { get; set; }
        /// <summary>TransactionType as stored (an administrator may have typed e.g. "Refund")</summary>
        public string TransactionType { get; set; }

        /// <summary>Signed change to the balance: positive for credits, negative for debits</summary>
        public decimal Amount { get; set; }
        public decimal PreviousBalance { get; set; }
        public decimal NewBalance { get; set; }

        /// <summary>AdditionalInfo1: the reason, order id, or what was charged</summary>
        public string Note { get; set; }
        /// <summary>AdditionalInfo2: payment id, or energy × tariff</summary>
        public string Detail { get; set; }
        /// <summary>AdditionalInfo3: validation id, meter readings, partner</summary>
        public string Detail2 { get; set; }

        public string PaymentRecId { get; set; }
        public string ChargingSessionId { get; set; }
        /// <summary>Charger and hub of the charging session, when there is one</summary>
        public string ChargingPointId { get; set; }
        public string HubName { get; set; }

        public string UserId { get; set; }
        public string UserName { get; set; }
        public string UserEmail { get; set; }
        public string UserPhone { get; set; }
    }

    public class WalletLogListResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<WalletLogEntryDto> Entries { get; set; } = new List<WalletLogEntryDto>();
        /// <summary>
        /// Pass back as ?cursor= for the next (older) page; null when there is none. Keyset paging
        /// (no OFFSET, no total count), so deep pages cost the same as the first.
        /// </summary>
        public string NextCursor { get; set; }
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        /// <summary>The search matched more customers than are searched at once: narrow it down</summary>
        public bool SearchTruncated { get; set; }
        /// <summary>
        /// The search was an exact reference (Razorpay order/payment id, entry, session or customer id),
        /// so it covered every date, not just the period
        /// </summary>
        public bool AllTime { get; set; }
    }

    public class WalletLogSourceStats
    {
        public string Source { get; set; }
        public string Label { get; set; }
        public int Count { get; set; }
        public int CreditCount { get; set; }
        public decimal CreditTotal { get; set; }
        public int DebitCount { get; set; }
        /// <summary>Money taken out, as a positive number</summary>
        public decimal DebitTotal { get; set; }
    }

    public class WalletLogOption
    {
        public string Key { get; set; }
        public string Label { get; set; }
    }

    public class WalletLogStatsResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        /// <summary>The period asked for was longer than stats allow; From was moved forward</summary>
        public bool RangeClamped { get; set; }

        // ── The period ──
        public int Total { get; set; }
        public int CreditCount { get; set; }
        public decimal CreditTotal { get; set; }
        public int DebitCount { get; set; }
        /// <summary>Money taken out, as a positive number</summary>
        public decimal DebitTotal { get; set; }
        /// <summary>CreditTotal − DebitTotal</summary>
        public decimal Net { get; set; }
        /// <summary>Distinct customers with at least one entry in the period</summary>
        public int Customers { get; set; }
        public List<WalletLogSourceStats> BySource { get; set; } = new List<WalletLogSourceStats>();

        // ── Right now, whatever the period (Users.CreditBalance of active accounts) ──
        /// <summary>Sum of positive balances: money customers can still spend</summary>
        public decimal BalanceHeld { get; set; }
        public int WalletsInCredit { get; set; }
        public int NegativeWallets { get; set; }
        /// <summary>Sum of negative balances, as a positive number: what customers owe</summary>
        public decimal NegativeTotal { get; set; }

        public List<WalletLogOption> Sources { get; set; } = new List<WalletLogOption>();
    }
}
