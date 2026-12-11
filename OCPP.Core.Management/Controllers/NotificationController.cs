using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using OCPP.Core.Management.Services.Notifications;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Controllers
{
    /// <summary>
    /// The signed-in user's notification tray. Every endpoint only ever touches the caller's own
    /// notifications (customers and admins alike — admin alerts are just notifications addressed to admins).
    /// </summary>
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class NotificationController : ControllerBase
    {
        private readonly OCPPCoreContext _dbContext;
        private readonly ILogger<NotificationController> _logger;

        public NotificationController(OCPPCoreContext dbContext, ILogger<NotificationController> logger)
        {
            _dbContext = dbContext;
            _logger = logger;
        }

        /// <summary>
        /// Notifications, newest first.
        /// GET /api/Notification?pageNumber=1&amp;pageSize=20&amp;unreadOnly=false&amp;category=charging
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> GetNotifications(
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] bool unreadOnly = false,
            [FromQuery] string category = null)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new NotificationListResponse { Success = false, Message = "User not authenticated." });

            try
            {
                pageNumber = Math.Max(1, pageNumber);
                pageSize = Math.Clamp(pageSize, 1, 100);

                var mine = _dbContext.UserNotifications.AsNoTracking()
                    .Where(n => n.UserId == userId && n.Active == 1);

                var query = mine;
                if (unreadOnly)
                    query = query.Where(n => !n.IsRead);
                if (!string.IsNullOrWhiteSpace(category))
                    query = query.Where(n => n.Category == category);

                var totalCount = await query.CountAsync();
                var unreadCount = await mine.CountAsync(n => !n.IsRead);

                var rows = await query
                    .OrderByDescending(n => n.CreatedOn)
                    .Skip((pageNumber - 1) * pageSize)
                    .Take(pageSize)
                    .ToListAsync();

                return Ok(new NotificationListResponse
                {
                    Success = true,
                    Message = "Notifications retrieved.",
                    Notifications = rows.Select(ToDto).ToList(),
                    TotalCount = totalCount,
                    UnreadCount = unreadCount,
                    PageNumber = pageNumber,
                    PageSize = pageSize
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching notifications for {UserId}", userId);
                return StatusCode(500, new NotificationListResponse { Success = false, Message = "Internal server error." });
            }
        }

        /// <summary>
        /// Cheap poll for the bell badge: unread count + newest notification id.
        /// GET /api/Notification/summary
        /// </summary>
        [HttpGet("summary")]
        public async Task<IActionResult> GetSummary()
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new NotificationSummaryResponse { Success = false });

            try
            {
                var mine = _dbContext.UserNotifications.AsNoTracking()
                    .Where(n => n.UserId == userId && n.Active == 1);

                var unread = await mine.CountAsync(n => !n.IsRead);
                var latest = await mine
                    .OrderByDescending(n => n.CreatedOn)
                    .Select(n => new { n.RecId, n.CreatedOn })
                    .FirstOrDefaultAsync();

                return Ok(new NotificationSummaryResponse
                {
                    Success = true,
                    UnreadCount = unread,
                    LatestId = latest?.RecId,
                    LatestCreatedOn = latest == null ? null : DateTime.SpecifyKind(latest.CreatedOn, DateTimeKind.Utc)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching notification summary for {UserId}", userId);
                return StatusCode(500, new NotificationSummaryResponse { Success = false });
            }
        }

        /// <summary>PUT /api/Notification/{id}/read</summary>
        [HttpPut("{id}/read")]
        public Task<IActionResult> MarkRead(string id) => SetRead(id, true);

        /// <summary>PUT /api/Notification/{id}/unread</summary>
        [HttpPut("{id}/unread")]
        public Task<IActionResult> MarkUnread(string id) => SetRead(id, false);

        /// <summary>
        /// Mark all (optionally one category) as read.
        /// PUT /api/Notification/read-all?category=wallet
        /// </summary>
        [HttpPut("read-all")]
        public async Task<IActionResult> MarkAllRead([FromQuery] string category = null)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new NotificationActionResponse { Success = false, Message = "User not authenticated." });

            try
            {
                var now = DateTime.UtcNow;
                DateTime? readOn = now;
                var query = _dbContext.UserNotifications
                    .Where(n => n.UserId == userId && n.Active == 1 && !n.IsRead);
                if (!string.IsNullOrWhiteSpace(category))
                    query = query.Where(n => n.Category == category);

                var affected = await query.ExecuteUpdateAsync(s => s
                    .SetProperty(n => n.IsRead, true)
                    .SetProperty(n => n.ReadOn, readOn)
                    .SetProperty(n => n.UpdatedOn, now));

                return Ok(new NotificationActionResponse
                {
                    Success = true,
                    Message = "All caught up.",
                    Affected = affected,
                    UnreadCount = await UnreadCountAsync(userId)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error marking notifications read for {UserId}", userId);
                return StatusCode(500, new NotificationActionResponse { Success = false, Message = "Internal server error." });
            }
        }

        /// <summary>
        /// Dismiss one notification (removes it from the tray).
        /// DELETE /api/Notification/{id}
        /// </summary>
        [HttpDelete("{id}")]
        public async Task<IActionResult> Dismiss(string id)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new NotificationActionResponse { Success = false, Message = "User not authenticated." });

            try
            {
                var now = DateTime.UtcNow;
                var affected = await _dbContext.UserNotifications
                    .Where(n => n.RecId == id && n.UserId == userId && n.Active == 1)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(n => n.Active, 0)
                        .SetProperty(n => n.UpdatedOn, now));

                if (affected == 0)
                    return NotFound(new NotificationActionResponse { Success = false, Message = "Notification not found." });

                return Ok(new NotificationActionResponse
                {
                    Success = true,
                    Message = "Notification dismissed.",
                    Affected = affected,
                    UnreadCount = await UnreadCountAsync(userId)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error dismissing notification {Id}", id);
                return StatusCode(500, new NotificationActionResponse { Success = false, Message = "Internal server error." });
            }
        }

        /// <summary>
        /// Dismiss every notification already read.
        /// DELETE /api/Notification/clear-read
        /// </summary>
        [HttpDelete("clear-read")]
        public async Task<IActionResult> ClearRead()
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new NotificationActionResponse { Success = false, Message = "User not authenticated." });

            try
            {
                var now = DateTime.UtcNow;
                var affected = await _dbContext.UserNotifications
                    .Where(n => n.UserId == userId && n.Active == 1 && n.IsRead)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(n => n.Active, 0)
                        .SetProperty(n => n.UpdatedOn, now));

                return Ok(new NotificationActionResponse
                {
                    Success = true,
                    Message = affected == 0 ? "Nothing to clear." : $"Cleared {affected} notification(s).",
                    Affected = affected,
                    UnreadCount = await UnreadCountAsync(userId)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error clearing read notifications for {UserId}", userId);
                return StatusCode(500, new NotificationActionResponse { Success = false, Message = "Internal server error." });
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // Email preferences: which emails the signed-in customer receives
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>GET /api/Notification/email-preferences</summary>
        [HttpGet("email-preferences")]
        public async Task<IActionResult> GetEmailPreferences()
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new EmailPreferencesResponse { Success = false, Message = "User not authenticated." });

            try
            {
                return Ok(await BuildEmailPreferencesAsync(userId, "Email preferences retrieved."));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching email preferences for {UserId}", userId);
                return StatusCode(500, new EmailPreferencesResponse { Success = false, Message = "Internal server error." });
            }
        }

        /// <summary>
        /// Switch kinds of email on/off. Only the keys sent change; locked ones (account emails) are ignored.
        /// PUT /api/Notification/email-preferences  { "preferences": { "ChargingReceipts": false } }
        /// </summary>
        [HttpPut("email-preferences")]
        public async Task<IActionResult> UpdateEmailPreferences([FromBody] UpdateEmailPreferencesRequest request)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new EmailPreferencesResponse { Success = false, Message = "User not authenticated." });

            if (request?.Preferences == null || request.Preferences.Count == 0)
                return BadRequest(new EmailPreferencesResponse { Success = false, Message = "No preferences to update." });

            // Normalise keys to the catalog's spelling; reject anything unknown
            var changes = new Dictionary<string, bool>();
            foreach (var (key, enabled) in request.Preferences)
            {
                var definition = EmailPreferenceCategories.Find(key);
                if (definition == null)
                    return BadRequest(new EmailPreferencesResponse { Success = false, Message = $"Unknown email preference '{key}'." });
                if (!definition.Locked)
                    changes[definition.Key] = enabled;
            }

            try
            {
                if (changes.Count > 0)
                {
                    // A second request saving the same new row at the same moment loses the insert race:
                    // reload and apply again once
                    for (var attempt = 1; ; attempt++)
                    {
                        try
                        {
                            await SaveEmailPreferencesAsync(userId, changes);
                            break;
                        }
                        catch (DbUpdateException) when (attempt < 2)
                        {
                            _dbContext.ChangeTracker.Clear();
                        }
                    }
                    _logger.LogInformation("Email preferences for {UserId} updated: {Changes}", userId,
                        string.Join(", ", changes.Select(c => $"{c.Key}={(c.Value ? "on" : "off")}")));
                }

                return Ok(await BuildEmailPreferencesAsync(userId, "Email preferences saved."));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error saving email preferences for {UserId}", userId);
                return StatusCode(500, new EmailPreferencesResponse { Success = false, Message = "Internal server error." });
            }
            finally
            {
                _dbContext.ChangeTracker.Clear();
            }
        }

        private async Task SaveEmailPreferencesAsync(string userId, Dictionary<string, bool> changes)
        {
            var now = DateTime.UtcNow;
            var existing = await _dbContext.UserEmailPreferences
                .Where(p => p.UserId == userId)
                .ToListAsync();

            foreach (var (category, enabled) in changes)
            {
                var row = existing.FirstOrDefault(p => p.Category == category);
                if (row == null)
                {
                    _dbContext.UserEmailPreferences.Add(new UserEmailPreference
                    {
                        UserId = userId,
                        Category = category,
                        Enabled = enabled,
                        UpdatedOn = now
                    });
                }
                else if (row.Enabled != enabled)
                {
                    row.Enabled = enabled;
                    row.UpdatedOn = now;
                }
            }

            await _dbContext.SaveChangesAsync();
        }

        private async Task<EmailPreferencesResponse> BuildEmailPreferencesAsync(string userId, string message)
        {
            var user = await _dbContext.Users.AsNoTracking().FirstOrDefaultAsync(u => u.RecId == userId);
            var saved = await _dbContext.UserEmailPreferences.AsNoTracking()
                .Where(p => p.UserId == userId)
                .ToDictionaryAsync(p => p.Category, p => p.Enabled);

            return new EmailPreferencesResponse
            {
                Success = true,
                Message = message,
                Email = user?.EMailID?.Trim(),
                HasValidEmail = NotificationService.HasValidEmail(user),
                Preferences = EmailPreferenceCategories.All.Select(d => new EmailPreferenceDto
                {
                    Key = d.Key,
                    Label = d.Label,
                    Description = d.Description,
                    Icon = d.Icon,
                    Locked = d.Locked,
                    // No row = never changed = on
                    Enabled = d.Locked || !saved.TryGetValue(d.Key, out var enabled) || enabled
                }).ToList()
            };
        }

        // ─────────────────────────────────────────────────────────────────────

        private async Task<IActionResult> SetRead(string id, bool read)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new NotificationActionResponse { Success = false, Message = "User not authenticated." });

            try
            {
                var now = DateTime.UtcNow;
                DateTime? readOn = read ? now : null;
                var affected = await _dbContext.UserNotifications
                    .Where(n => n.RecId == id && n.UserId == userId && n.Active == 1)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(n => n.IsRead, read)
                        .SetProperty(n => n.ReadOn, readOn)
                        .SetProperty(n => n.UpdatedOn, now));

                if (affected == 0)
                    return NotFound(new NotificationActionResponse { Success = false, Message = "Notification not found." });

                return Ok(new NotificationActionResponse
                {
                    Success = true,
                    Message = read ? "Marked as read." : "Marked as unread.",
                    Affected = affected,
                    UnreadCount = await UnreadCountAsync(userId)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating notification {Id}", id);
                return StatusCode(500, new NotificationActionResponse { Success = false, Message = "Internal server error." });
            }
        }

        private Task<int> UnreadCountAsync(string userId) =>
            _dbContext.UserNotifications.AsNoTracking()
                .CountAsync(n => n.UserId == userId && n.Active == 1 && !n.IsRead);

        private static NotificationDto ToDto(UserNotification n)
        {
            List<NotificationAction> actions = new List<NotificationAction>();
            if (!string.IsNullOrEmpty(n.ActionsJson))
            {
                try
                {
                    actions = JsonSerializer.Deserialize<List<NotificationAction>>(n.ActionsJson, NotificationService.Json)
                              ?? new List<NotificationAction>();
                }
                catch (JsonException)
                {
                    // a malformed row still shows, just without buttons
                }
            }

            return new NotificationDto
            {
                Id = n.RecId,
                Type = n.Type,
                Category = n.Category,
                Severity = n.Severity,
                Title = n.Title,
                Message = n.Message,
                Icon = n.Icon,
                Actions = actions,
                ReferenceType = n.ReferenceType,
                ReferenceId = n.ReferenceId,
                IsRead = n.IsRead,
                // Stored as UTC; mark it so the JSON carries the "Z" and browsers show local time correctly
                CreatedOn = DateTime.SpecifyKind(n.CreatedOn, DateTimeKind.Utc)
            };
        }

        private string GetCurrentUserId() =>
            User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("UserId");
    }
}
