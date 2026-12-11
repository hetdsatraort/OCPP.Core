using System;
using System.Collections.Generic;

namespace OCPP.Core.Management.Services.Notifications
{
    /// <summary>One transactional email in the admin email log (a UserNotification row that carries an email)</summary>
    public class EmailLogEntryDto
    {
        public string Id { get; set; }
        public string Template { get; set; }
        public string TemplateLabel { get; set; }
        /// <summary>Pending | Sending | Sent | Failed | Skipped</summary>
        public string Status { get; set; }
        /// <summary>The address it was sent/attempted to; null when it was skipped before sending</summary>
        public string EmailTo { get; set; }
        public int Attempts { get; set; }
        /// <summary>Last error, or why it was skipped</summary>
        public string Detail { get; set; }
        public DateTime CreatedOn { get; set; }
        public DateTime? SentOn { get; set; }
        public DateTime UpdatedOn { get; set; }

        /// <summary>The notification's own title, e.g. "Charging complete at Hub X"</summary>
        public string Subject { get; set; }
        public string ReferenceType { get; set; }
        public string ReferenceId { get; set; }

        public string UserId { get; set; }
        public string UserName { get; set; }
        /// <summary>The account's current address (may differ from EmailTo if it changed since)</summary>
        public string UserEmail { get; set; }
        public string UserPhone { get; set; }
    }

    public class EmailLogListResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<EmailLogEntryDto> Entries { get; set; } = new List<EmailLogEntryDto>();
        /// <summary>
        /// Pass back as ?cursor= for the next (older) page; null when there is none. Keyset paging
        /// (no OFFSET, no total count), so page 500 is as cheap as page 1 on a large table.
        /// </summary>
        public string NextCursor { get; set; }
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        /// <summary>The search matched more customers than are searched at once: narrow it down</summary>
        public bool SearchTruncated { get; set; }
    }

    public class EmailLogOption
    {
        public string Key { get; set; }
        public string Label { get; set; }
    }

    public class EmailLogTemplateStats
    {
        public string Template { get; set; }
        public string Label { get; set; }
        public int Total { get; set; }
        public int Sent { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        /// <summary>Pending + Sending</summary>
        public int Queued { get; set; }
    }

    public class EmailLogOptOutStats
    {
        public string Key { get; set; }
        public string Label { get; set; }
        /// <summary>Customers who switched this kind of email off</summary>
        public int Customers { get; set; }
    }

    public class EmailLogStatsResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        /// <summary>The range asked for was longer than the stats allow and was shortened</summary>
        public bool RangeClamped { get; set; }

        public int Total { get; set; }
        public int Sent { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public int Queued { get; set; }
        public List<EmailLogTemplateStats> ByTemplate { get; set; } = new List<EmailLogTemplateStats>();

        /// <summary>Right now (not limited to the range): emails waiting to go out</summary>
        public int QueueNow { get; set; }
        public DateTime? OldestQueuedOn { get; set; }
        /// <summary>How fast the dispatcher sends (Notifications:EmailDelayMs), to judge the backlog</summary>
        public double SendRatePerMinute { get; set; }
        /// <summary>QueueNow at SendRatePerMinute</summary>
        public int EstimatedMinutesToClear { get; set; }

        public List<EmailLogOptOutStats> OptOuts { get; set; } = new List<EmailLogOptOutStats>();

        /// <summary>For the log's filters</summary>
        public List<EmailLogOption> Templates { get; set; } = new List<EmailLogOption>();
        public List<string> Statuses { get; set; } = new List<string>();
    }
}
