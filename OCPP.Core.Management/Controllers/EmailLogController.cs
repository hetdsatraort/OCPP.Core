using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Management.Services.Notifications;
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Controllers
{
    /// <summary>
    /// Admin log of transactional email deliveries (welcome, receipts, support updates): every
    /// UserNotification row that carries an email, with its status, recipient and last error.
    ///
    /// Built for a large table:
    /// - Always bounded by a date range (default: last 7 days).
    /// - Keyset paging on (CreatedOn, RecId) via an opaque cursor: no OFFSET and no COUNT(*), so
    ///   deep pages cost the same as the first one.
    /// - Reads IX_UserNotification_EmailLog (filtered to email rows, covering status/template/user)
    ///   and projects only the columns shown, never the email payload.
    /// - Stats are limited to MaxStatsDays and are a single GROUP BY over the same index.
    ///
    /// Bulk announcement emails are not here: they go out as BCC batches with their own job status
    /// (EmailNotificationController).
    /// </summary>
    [Authorize(Roles = "Administrator,Admin")]
    [Route("api/[controller]")]
    [ApiController]
    public class EmailLogController : ControllerBase
    {
        private const int DefaultDays = 7;
        private const int MaxStatsDays = 92;
        private const int MaxPageSize = 100;
        /// <summary>A search matching more customers than this asks the admin to narrow it down</summary>
        private const int MaxSearchUsers = 200;

        private static readonly string[] LogStatuses =
        {
            NotificationEmailStatus.Pending,
            NotificationEmailStatus.Sending,
            NotificationEmailStatus.Sent,
            NotificationEmailStatus.Failed,
            NotificationEmailStatus.Skipped
        };

        private readonly OCPPCoreContext _dbContext;
        private readonly IConfiguration _configuration;
        private readonly ILogger<EmailLogController> _logger;

        public EmailLogController(OCPPCoreContext dbContext, IConfiguration configuration, ILogger<EmailLogController> logger)
        {
            _dbContext = dbContext;
            _configuration = configuration;
            _logger = logger;
        }

        /// <summary>
        /// Emails, newest first.
        /// GET /api/EmailLog?from=&amp;to=&amp;status=Failed&amp;template=ChargingSessionSummary&amp;search=&amp;userId=&amp;cursor=&amp;pageSize=50
        /// from/to: ISO timestamps (default: the last 7 days). search: customer email, phone or name
        /// (at least 3 characters). cursor: NextCursor from the previous page.
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> GetLog(
            [FromQuery] DateTimeOffset? from = null,
            [FromQuery] DateTimeOffset? to = null,
            [FromQuery] string status = null,
            [FromQuery] string template = null,
            [FromQuery] string search = null,
            [FromQuery] string userId = null,
            [FromQuery] string cursor = null,
            [FromQuery] int pageSize = 50)
        {
            var (fromUtc, toUtc) = ResolveRange(from, to);
            if (fromUtc >= toUtc)
                return BadRequest(new EmailLogListResponse { Success = false, Message = "'from' must be before 'to'." });

            if (!string.IsNullOrWhiteSpace(status) && !LogStatuses.Contains(status))
                return BadRequest(new EmailLogListResponse { Success = false, Message = $"Unknown status '{status}'." });

            if (!string.IsNullOrWhiteSpace(template) && !NotificationEmailTemplates.All.Contains(template))
                return BadRequest(new EmailLogListResponse { Success = false, Message = $"Unknown email template '{template}'." });

            DateTime? afterCreatedOn = null;
            string afterRecId = null;
            if (!string.IsNullOrWhiteSpace(cursor))
            {
                if (!TryParseCursor(cursor, out var cursorCreatedOn, out afterRecId))
                    return BadRequest(new EmailLogListResponse { Success = false, Message = "Invalid cursor." });
                afterCreatedOn = cursorCreatedOn;
            }

            search = search?.Trim();
            if (!string.IsNullOrEmpty(search) && search.Length < 3)
                return BadRequest(new EmailLogListResponse { Success = false, Message = "Search needs at least 3 characters." });

            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

            try
            {
                var response = new EmailLogListResponse { Success = true, From = fromUtc, To = toUtc };

                var query = _dbContext.UserNotifications.AsNoTracking()
                    .Where(n => n.EmailTemplate != null && n.CreatedOn >= fromUtc && n.CreatedOn < toUtc);

                if (!string.IsNullOrWhiteSpace(status))
                    query = query.Where(n => n.EmailStatus == status);
                if (!string.IsNullOrWhiteSpace(template))
                    query = query.Where(n => n.EmailTemplate == template);
                if (!string.IsNullOrWhiteSpace(userId))
                    query = query.Where(n => n.UserId == userId);

                if (!string.IsNullOrEmpty(search))
                {
                    // Resolve customers first, then filter the log by their ids (an indexed column on
                    // the log side) instead of joining Users across the whole date range
                    var userIds = await FindUserIdsAsync(search);
                    if (userIds.Count == 0)
                    {
                        response.Message = "No customer matches that search.";
                        return Ok(response);
                    }
                    response.SearchTruncated = userIds.Count > MaxSearchUsers;
                    var ids = userIds.Take(MaxSearchUsers).ToList();
                    query = query.Where(n => ids.Contains(n.UserId));
                }

                if (afterCreatedOn.HasValue)
                {
                    var c = afterCreatedOn.Value;
                    var rid = afterRecId;
                    query = query.Where(n => n.CreatedOn < c || (n.CreatedOn == c && string.Compare(n.RecId, rid) < 0));
                }

                var rows = await query
                    .OrderByDescending(n => n.CreatedOn)
                    .ThenByDescending(n => n.RecId)
                    .Take(pageSize + 1)
                    .Select(n => new
                    {
                        n.RecId,
                        n.UserId,
                        n.Title,
                        n.EmailTemplate,
                        n.EmailStatus,
                        n.EmailTo,
                        n.EmailAttempts,
                        n.EmailLastError,
                        n.EmailSentOn,
                        n.ReferenceType,
                        n.ReferenceId,
                        n.CreatedOn,
                        n.UpdatedOn
                    })
                    .ToListAsync();

                var hasMore = rows.Count > pageSize;
                if (hasMore)
                    rows.RemoveAt(rows.Count - 1);

                // Names for this page only (at most pageSize customers)
                var pageUserIds = rows.Select(r => r.UserId).Distinct().ToList();
                var users = await _dbContext.Users.AsNoTracking()
                    .Where(u => pageUserIds.Contains(u.RecId))
                    .Select(u => new { u.RecId, u.FirstName, u.LastName, u.EMailID, u.PhoneNumber })
                    .ToDictionaryAsync(u => u.RecId);

                response.Entries = rows.Select(r =>
                {
                    users.TryGetValue(r.UserId, out var u);
                    var name = u == null ? null : $"{u.FirstName} {u.LastName}".Trim();
                    return new EmailLogEntryDto
                    {
                        Id = r.RecId,
                        Template = r.EmailTemplate,
                        TemplateLabel = NotificationEmailTemplates.Label(r.EmailTemplate),
                        Status = r.EmailStatus,
                        EmailTo = r.EmailTo,
                        Attempts = r.EmailAttempts,
                        Detail = r.EmailLastError,
                        CreatedOn = Utc(r.CreatedOn),
                        SentOn = r.EmailSentOn.HasValue ? Utc(r.EmailSentOn.Value) : null,
                        UpdatedOn = Utc(r.UpdatedOn),
                        Subject = r.Title,
                        ReferenceType = r.ReferenceType,
                        ReferenceId = r.ReferenceId,
                        UserId = r.UserId,
                        UserName = string.IsNullOrEmpty(name) ? null : name,
                        UserEmail = u?.EMailID,
                        UserPhone = u?.PhoneNumber
                    };
                }).ToList();

                if (hasMore)
                {
                    var last = rows[^1];
                    response.NextCursor = FormatCursor(last.CreatedOn, last.RecId);
                }

                response.Message = response.SearchTruncated
                    ? $"Showing emails for the first {MaxSearchUsers} matching customers. Narrow the search to see others."
                    : "Email log retrieved.";
                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reading the email log");
                return StatusCode(500, new EmailLogListResponse { Success = false, Message = "Internal server error." });
            }
        }

        /// <summary>
        /// Totals by status and template for a period (at most MaxStatsDays), the live queue, and how many
        /// customers switched each kind of email off.
        /// GET /api/EmailLog/stats?from=&amp;to=
        /// </summary>
        [HttpGet("stats")]
        public async Task<IActionResult> GetStats([FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null)
        {
            var (fromUtc, toUtc) = ResolveRange(from, to);
            if (fromUtc >= toUtc)
                return BadRequest(new EmailLogStatsResponse { Success = false, Message = "'from' must be before 'to'." });

            var clamped = false;
            if (toUtc - fromUtc > TimeSpan.FromDays(MaxStatsDays))
            {
                fromUtc = toUtc.AddDays(-MaxStatsDays);
                clamped = true;
            }

            try
            {
                var grouped = await _dbContext.UserNotifications.AsNoTracking()
                    .Where(n => n.EmailTemplate != null && n.CreatedOn >= fromUtc && n.CreatedOn < toUtc)
                    .GroupBy(n => new { n.EmailTemplate, n.EmailStatus })
                    .Select(g => new { g.Key.EmailTemplate, g.Key.EmailStatus, Count = g.Count() })
                    .ToListAsync();

                // The live queue, whatever the period (IX_UserNotification_EmailStatus)
                var queueNow = await _dbContext.UserNotifications.AsNoTracking()
                    .CountAsync(n => n.EmailStatus == NotificationEmailStatus.Pending || n.EmailStatus == NotificationEmailStatus.Sending);
                var oldestQueued = queueNow == 0
                    ? null
                    : await _dbContext.UserNotifications.AsNoTracking()
                        .Where(n => n.EmailStatus == NotificationEmailStatus.Pending)
                        .OrderBy(n => n.CreatedOn)
                        .Select(n => (DateTime?)n.CreatedOn)
                        .FirstOrDefaultAsync();

                // Opt-out rows only exist for customers who changed a setting, so this stays small
                var optOuts = await _dbContext.UserEmailPreferences.AsNoTracking()
                    .Where(p => !p.Enabled)
                    .GroupBy(p => p.Category)
                    .Select(g => new { Category = g.Key, Count = g.Count() })
                    .ToListAsync();

                var delayMs = Math.Max(0, _configuration.GetValue("Notifications:EmailDelayMs", 2100));
                // Each send takes some time on top of the delay; assume at least ~1 s per email
                var perMinute = 60_000.0 / Math.Max(delayMs, 1000);

                int CountWhere(Func<string, bool> statusMatch) => grouped.Where(g => statusMatch(g.EmailStatus)).Sum(g => g.Count);
                static bool IsQueued(string s) => s == NotificationEmailStatus.Pending || s == NotificationEmailStatus.Sending;

                var response = new EmailLogStatsResponse
                {
                    Success = true,
                    Message = clamped ? $"Stats cover at most {MaxStatsDays} days; showing the last {MaxStatsDays}." : "Email stats retrieved.",
                    From = fromUtc,
                    To = toUtc,
                    RangeClamped = clamped,
                    Total = grouped.Sum(g => g.Count),
                    Sent = CountWhere(s => s == NotificationEmailStatus.Sent),
                    Failed = CountWhere(s => s == NotificationEmailStatus.Failed),
                    Skipped = CountWhere(s => s == NotificationEmailStatus.Skipped),
                    Queued = CountWhere(IsQueued),
                    QueueNow = queueNow,
                    OldestQueuedOn = oldestQueued.HasValue ? Utc(oldestQueued.Value) : null,
                    SendRatePerMinute = Math.Round(perMinute, 1),
                    EstimatedMinutesToClear = (int)Math.Ceiling(queueNow / perMinute),
                    ByTemplate = NotificationEmailTemplates.All
                        .Select(t =>
                        {
                            var rows = grouped.Where(g => g.EmailTemplate == t).ToList();
                            return new EmailLogTemplateStats
                            {
                                Template = t,
                                Label = NotificationEmailTemplates.Label(t),
                                Total = rows.Sum(g => g.Count),
                                Sent = rows.Where(g => g.EmailStatus == NotificationEmailStatus.Sent).Sum(g => g.Count),
                                Failed = rows.Where(g => g.EmailStatus == NotificationEmailStatus.Failed).Sum(g => g.Count),
                                Skipped = rows.Where(g => g.EmailStatus == NotificationEmailStatus.Skipped).Sum(g => g.Count),
                                Queued = rows.Where(g => IsQueued(g.EmailStatus)).Sum(g => g.Count)
                            };
                        })
                        .Where(t => t.Total > 0)
                        .OrderByDescending(t => t.Total)
                        .ToList(),
                    OptOuts = EmailPreferenceCategories.All
                        .Where(d => !d.Locked)
                        .Select(d => new EmailLogOptOutStats
                        {
                            Key = d.Key,
                            Label = d.Label,
                            Customers = optOuts.FirstOrDefault(o => o.Category == d.Key)?.Count ?? 0
                        })
                        .ToList(),
                    Templates = NotificationEmailTemplates.All
                        .Select(t => new EmailLogOption { Key = t, Label = NotificationEmailTemplates.Label(t) })
                        .ToList(),
                    Statuses = LogStatuses.ToList()
                };

                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reading email log stats");
                return StatusCode(500, new EmailLogStatsResponse { Success = false, Message = "Internal server error." });
            }
        }

        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Customers matching a search: email (prefix), phone (contains, so "98765" finds "+919876543210")
        /// or first/last name (prefix). Returns up to MaxSearchUsers + 1 ids so the caller can tell
        /// it was cut short.
        /// </summary>
        private async Task<System.Collections.Generic.List<string>> FindUserIdsAsync(string search)
        {
            var users = _dbContext.Users.AsNoTracking();
            var digits = new string(search.Where(char.IsDigit).ToArray());
            var looksLikePhone = digits.Length >= 5 && search.All(ch => char.IsDigit(ch) || ch == '+' || ch == ' ' || ch == '-');

            if (search.Contains('@'))
            {
                users = users.Where(u => u.EMailID.StartsWith(search));
            }
            else if (looksLikePhone)
            {
                users = users.Where(u => u.PhoneNumber.Contains(digits));
            }
            else
            {
                users = users.Where(u => u.RecId == search
                                         || u.EMailID.StartsWith(search)
                                         || u.FirstName.StartsWith(search)
                                         || u.LastName.StartsWith(search));
            }

            return await users.Select(u => u.RecId).Take(MaxSearchUsers + 1).ToListAsync();
        }

        /// <summary>
        /// DateTimeOffset so "…Z" and "+05:30" timestamps both mean the right instant
        /// (a DateTime parameter would be shifted to the server's local time).
        /// </summary>
        private static (DateTime FromUtc, DateTime ToUtc) ResolveRange(DateTimeOffset? from, DateTimeOffset? to)
        {
            var toUtc = to?.UtcDateTime ?? DateTime.UtcNow;
            var fromUtc = from?.UtcDateTime ?? toUtc.AddDays(-DefaultDays);
            return (fromUtc, toUtc);
        }

        private static string FormatCursor(DateTime createdOn, string recId) =>
            createdOn.Ticks.ToString(CultureInfo.InvariantCulture) + "_" + recId;

        private static bool TryParseCursor(string cursor, out DateTime createdOn, out string recId)
        {
            createdOn = default;
            recId = null;
            var split = cursor.IndexOf('_');
            if (split <= 0 || split == cursor.Length - 1)
                return false;
            if (!long.TryParse(cursor.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                return false;

            recId = cursor.Substring(split + 1);
            if (recId.Length > 50)
                return false;
            createdOn = new DateTime(ticks);
            return true;
        }

        /// <summary>Stored as UTC; mark it so the JSON carries the "Z"</summary>
        private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }
}
