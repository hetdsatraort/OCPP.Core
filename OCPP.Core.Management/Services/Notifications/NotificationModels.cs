using System;
using System.Collections.Generic;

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
