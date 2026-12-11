using System;

namespace OCPP.Core.Database.EVCDTO
{
    /// <summary>
    /// One notification for one user: an item in the in-app notification tray and, when it has an
    /// email, the outbox row the email dispatcher sends from. Written by the Management API right
    /// after the action it describes is saved (session billed, wallet credited, ticket changed, ...).
    /// </summary>
    public class UserNotification
    {
        public string RecId { get; set; }

        /// <summary>FK → Users.RecId (the recipient)</summary>
        public string UserId { get; set; }

        /// <summary>What happened, e.g. SessionCompleted, WalletCredited (see NotificationTypes)</summary>
        public string Type { get; set; }

        /// <summary>Tray grouping: charging | wallet | support | account | admin</summary>
        public string Category { get; set; }

        /// <summary>info | success | warning | error</summary>
        public string Severity { get; set; }

        public string Title { get; set; }

        public string Message { get; set; }

        /// <summary>Material icon name shown in the tray</summary>
        public string Icon { get; set; }

        /// <summary>JSON array of call-to-action buttons: [{ label, route, queryParams, style, icon }]</summary>
        public string ActionsJson { get; set; }

        /// <summary>ChargingSession | WalletTransaction | ServiceTicket | User</summary>
        public string ReferenceType { get; set; }

        public string ReferenceId { get; set; }

        /// <summary>
        /// Unique per event and recipient (e.g. "SessionCompleted:{sessionId}:{userId}"), so an event
        /// reported twice (retry, two code paths) creates one notification and one email.
        /// </summary>
        public string DedupeKey { get; set; }

        public bool IsRead { get; set; }

        public DateTime? ReadOn { get; set; }

        /// <summary>None | Pending | Sending | Sent | Failed | Skipped</summary>
        public string EmailStatus { get; set; }

        /// <summary>Which email to send (see NotificationEmailTemplates); null when there is no email</summary>
        public string EmailTemplate { get; set; }

        /// <summary>The email's data (JSON), captured when the event happened</summary>
        public string EmailPayloadJson { get; set; }

        public int EmailAttempts { get; set; }

        public string EmailLastError { get; set; }

        public DateTime? EmailSentOn { get; set; }

        /// <summary>
        /// The address the email was actually sent (or attempted) to, recorded by the dispatcher at
        /// send time, for the admin email log. The account's address can change later.
        /// </summary>
        public string EmailTo { get; set; }

        /// <summary>0 = dismissed by the user</summary>
        public int Active { get; set; }

        public DateTime CreatedOn { get; set; }

        public DateTime UpdatedOn { get; set; }
    }
}
