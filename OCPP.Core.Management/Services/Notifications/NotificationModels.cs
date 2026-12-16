using System;
using System.Collections.Generic;
using System.Linq;

namespace OCPP.Core.Management.Services.Notifications
{
    /// <summary>What happened. Stored in UserNotification.Type; the tray uses it for icons/filters.</summary>
    public static class NotificationTypes
    {
        // Customer
        public const string Welcome = "Welcome";
        public const string WalletCredited = "WalletCredited";
        public const string SessionCompleted = "SessionCompleted";
        public const string SessionNoEnergy = "SessionNoEnergy";
        public const string TicketCreated = "TicketCreated";
        public const string TicketInProgress = "TicketInProgress";
        public const string TicketResolved = "TicketResolved";
        public const string TicketClosed = "TicketClosed";
        public const string TicketReopened = "TicketReopened";
        public const string AutochargeMoved = "AutochargeMoved";

        // Admin / support desk
        public const string AdminTicketCreated = "AdminTicketCreated";
    }

    public static class NotificationCategories
    {
        public const string Charging = "charging";
        public const string Wallet = "wallet";
        public const string Support = "support";
        public const string Account = "account";
        public const string Admin = "admin";
    }

    public static class NotificationSeverities
    {
        public const string Info = "info";
        public const string Success = "success";
        public const string Warning = "warning";
        public const string Error = "error";
    }

    public static class NotificationEmailStatus
    {
        /// <summary>No email for this notification</summary>
        public const string None = "None";
        public const string Pending = "Pending";
        /// <summary>Claimed by a dispatcher and being sent</summary>
        public const string Sending = "Sending";
        public const string Sent = "Sent";
        public const string Failed = "Failed";
        /// <summary>Not sent on purpose: no valid address, account deleted, too old, emails switched off</summary>
        public const string Skipped = "Skipped";
    }

    /// <summary>The emails a notification can carry (UserNotification.EmailTemplate)</summary>
    public static class NotificationEmailTemplates
    {
        public const string SignUp = "SignUp";
        public const string WalletRecharge = "WalletRecharge";
        public const string ChargingSessionSummary = "ChargingSessionSummary";
        public const string IssueTicketCreated = "IssueTicketCreated";
        public const string IssueResolved = "IssueResolved";

        public static readonly string[] All =
        {
            SignUp, WalletRecharge, ChargingSessionSummary, IssueTicketCreated, IssueResolved
        };

        /// <summary>Human name for the admin email log</summary>
        public static string Label(string template) => template switch
        {
            SignUp => "Welcome",
            WalletRecharge => "Wallet top-up receipt",
            ChargingSessionSummary => "Charging session receipt",
            IssueTicketCreated => "Support ticket received",
            IssueResolved => "Support ticket resolved",
            _ => template
        };
    }

    /// <summary>
    /// The kinds of email a customer can switch off (UserEmailPreference.Category). Only the email is
    /// affected: the tray notification is still recorded. Account emails (welcome, password reset,
    /// login alerts) are shown as locked and always go out.
    /// No stored row = on, so only customers who change something take any space.
    /// </summary>
    public static class EmailPreferenceCategories
    {
        public const string ChargingReceipts = "ChargingReceipts";
        public const string WalletReceipts = "WalletReceipts";
        public const string SupportUpdates = "SupportUpdates";
        /// <summary>Bulk service announcements (maintenance, upgrades) sent by admins</summary>
        public const string ServiceUpdates = "ServiceUpdates";
        /// <summary>Locked: always sent</summary>
        public const string Account = "Account";

        /// <summary>EmailLastError for an email not sent because the customer switched it off</summary>
        public const string OptedOutReason = "Not sent: the customer has turned these emails off.";

        public sealed class Definition
        {
            public string Key { get; init; }
            public string Label { get; init; }
            public string Description { get; init; }
            public string Icon { get; init; }
            public bool Locked { get; init; }
        }

        /// <summary>In the order the settings screen shows them</summary>
        public static readonly IReadOnlyList<Definition> All = new[]
        {
            new Definition
            {
                Key = ChargingReceipts, Label = "Charging receipts", Icon = "ev_station",
                Description = "A summary of energy, time and cost after each charging session."
            },
            new Definition
            {
                Key = WalletReceipts, Label = "Wallet top-ups", Icon = "account_balance_wallet",
                Description = "A receipt whenever money is added to your wallet."
            },
            new Definition
            {
                Key = SupportUpdates, Label = "Support tickets", Icon = "support_agent",
                Description = "When we receive your ticket and when it's resolved."
            },
            new Definition
            {
                Key = ServiceUpdates, Label = "Service announcements", Icon = "campaign",
                Description = "Planned maintenance and upgrades that may affect charging."
            },
            new Definition
            {
                Key = Account, Label = "Account & security", Icon = "lock", Locked = true,
                Description = "Welcome, password reset and sign-in alerts. These are always sent."
            },
        };

        public static Definition Find(string key) =>
            All.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));

        /// <summary>Which setting governs a transactional email; null = always sent.</summary>
        public static string ForTemplate(string template) => template switch
        {
            NotificationEmailTemplates.ChargingSessionSummary => ChargingReceipts,
            NotificationEmailTemplates.WalletRecharge => WalletReceipts,
            NotificationEmailTemplates.IssueTicketCreated => SupportUpdates,
            NotificationEmailTemplates.IssueResolved => SupportUpdates,
            _ => null
        };
    }

    // ── Email preferences (the signed-in customer's own) ────────────────────────

    public class EmailPreferenceDto
    {
        public string Key { get; set; }
        public string Label { get; set; }
        public string Description { get; set; }
        public string Icon { get; set; }
        public bool Enabled { get; set; }
        /// <summary>Always on; can't be changed</summary>
        public bool Locked { get; set; }
    }

    public class EmailPreferencesResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        /// <summary>Where emails go: the account's current address</summary>
        public string Email { get; set; }
        /// <summary>False when the account has no usable address (nothing is emailed at all)</summary>
        public bool HasValidEmail { get; set; }
        public List<EmailPreferenceDto> Preferences { get; set; } = new List<EmailPreferenceDto>();
    }

    public class UpdateEmailPreferencesRequest
    {
        /// <summary>Category key → on/off. Only the keys sent are changed; locked ones are ignored.</summary>
        public Dictionary<string, bool> Preferences { get; set; } = new Dictionary<string, bool>();
    }

    /// <summary>
    /// A call-to-action button on a notification. Route + QueryParams are Angular router targets
    /// (the tray navigates with them); the same target is used for the email's button.
    /// </summary>
    public class NotificationAction
    {
        public string Label { get; set; }
        public string Route { get; set; }
        public Dictionary<string, string> QueryParams { get; set; }
        /// <summary>primary | secondary</summary>
        public string Style { get; set; } = "secondary";
        /// <summary>Material icon name</summary>
        public string Icon { get; set; }

        public static NotificationAction Primary(string label, string route, string icon = null, Dictionary<string, string> query = null) =>
            new NotificationAction { Label = label, Route = route, Icon = icon, QueryParams = query, Style = "primary" };

        public static NotificationAction Secondary(string label, string route, string icon = null, Dictionary<string, string> query = null) =>
            new NotificationAction { Label = label, Route = route, Icon = icon, QueryParams = query, Style = "secondary" };
    }

    public class NotificationDto
    {
        public string Id { get; set; }
        public string Type { get; set; }
        public string Category { get; set; }
        public string Severity { get; set; }
        public string Title { get; set; }
        public string Message { get; set; }
        public string Icon { get; set; }
        public List<NotificationAction> Actions { get; set; } = new List<NotificationAction>();
        public string ReferenceType { get; set; }
        public string ReferenceId { get; set; }
        public bool IsRead { get; set; }
        public DateTime CreatedOn { get; set; }
    }

    public class NotificationListResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<NotificationDto> Notifications { get; set; } = new List<NotificationDto>();
        public int TotalCount { get; set; }
        public int UnreadCount { get; set; }
        public int PageNumber { get; set; }
        public int PageSize { get; set; }
    }

    public class NotificationSummaryResponse
    {
        public bool Success { get; set; }
        public int UnreadCount { get; set; }
        /// <summary>Newest active notification, so the client can tell when something new arrived</summary>
        public string LatestId { get; set; }
        public DateTime? LatestCreatedOn { get; set; }
    }

    public class NotificationActionResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public int UnreadCount { get; set; }
        public int Affected { get; set; }
    }
}
