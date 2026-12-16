using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MimeKit;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using OCPP.Core.Management.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Services.Notifications
{
    /// <summary>Builds links into the customer app (Notifications:AppBaseUrl) for email buttons.</summary>
    public static class NotificationLinks
    {
        public const string DefaultAppBaseUrl = "https://charge.hycharge.in";

        public static string AppUrl(IConfiguration configuration, string route, IDictionary<string, string> query = null)
        {
            var baseUrl = (configuration["Notifications:AppBaseUrl"] ?? DefaultAppBaseUrl).TrimEnd('/');
            route = string.IsNullOrWhiteSpace(route) ? "/" : route.Trim();
            var url = baseUrl + (route.StartsWith("/") ? route : "/" + route);

            if (query != null && query.Count > 0)
            {
                url += "?" + string.Join("&", query.Select(kv =>
                    $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value ?? string.Empty)}"));
            }
            return url;
        }

        public static string AppUrl(IConfiguration configuration, NotificationAction action) =>
            AppUrl(configuration, action.Route, action.QueryParams);
    }

    /// <summary>
    /// Wakes the email dispatcher as soon as a notification with an email is saved, so emails go out
    /// within seconds instead of waiting for the next poll.
    /// </summary>
    public sealed class NotificationSignal
    {
        private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(0, 1);

        public void Wake()
        {
            try
            {
                if (_semaphore.CurrentCount == 0)
                {
                    _semaphore.Release();
                }
            }
            catch (SemaphoreFullException)
            {
                // already signalled
            }
        }

        /// <summary>Returns when woken or when the timeout passes.</summary>
        public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            await _semaphore.WaitAsync(timeout, cancellationToken);
        }
    }

    /// <summary>
    /// Records customer/admin notifications (tray items, plus a queued email where one applies).
    /// Call it AFTER the action is saved. It never throws: a failure is logged and the caller's
    /// action (billing, top-up, ticket update) is unaffected. Uses its own DbContext instance,
    /// so it never saves anything the caller is tracking.
    /// </summary>
    public interface INotificationService
    {
        /// <summary>New account: welcome tray item + welcome email.</summary>
        Task NotifySignupAsync(string userId);

        /// <summary>Money added to the wallet: tray item + wallet recharge email.</summary>
        Task NotifyWalletCreditedAsync(string userId, string walletTransactionId, decimal amount, decimal newBalance,
            string paymentReference, bool addedBySupport = false);

        /// <summary>
        /// A charging session was closed and billed: tray item + session summary email. A session
        /// closed with no energy gets a tray item only; duplicate closes are ignored.
        /// </summary>
        Task NotifySessionCompletedAsync(string sessionId);

        /// <summary>New support ticket: tray item + email to the customer, tray item to every admin.</summary>
        Task NotifyTicketCreatedAsync(string ticketRecId);

        /// <summary>Ticket status changed: tray item to the customer; email when it is resolved.</summary>
        Task NotifyTicketStatusChangedAsync(string ticketRecId, string previousStatus);

        /// <summary>
        /// A car's Autocharge link was handed over to another account: tray item to the previous owner,
        /// so plugging that car in no longer silently stops being billed to them.
        /// </summary>
        /// <param name="previousVehicle">The previous owner's vehicle, already unlinked (its MAC is gone, so it is passed)</param>
        Task NotifyAutochargeMovedAsync(UserVehicle previousVehicle, string mac, bool byAdmin);
    }

    public class NotificationService : INotificationService
    {
        internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private const string DashboardRoute = "/admin/user/dashboard";
        private const string WalletRoute = "/admin/user/wallet";
        private const string VehiclesRoute = "/admin/user/vehicles";
        private const string SessionsRoute = "/admin/user/charging-sessions";
        private const string SupportRoute = "/admin/user/report-issue";

        private static TimeZoneInfo _displayZone;

        private readonly OCPPCoreContext _db;
        private readonly IConfiguration _configuration;
        private readonly ILogger<NotificationService> _logger;
        private readonly NotificationSignal _signal;

        public NotificationService(
            OCPPCoreContext db,
            IConfiguration configuration,
            ILogger<NotificationService> logger,
            NotificationSignal signal)
        {
            _db = db;
            _configuration = configuration;
            _logger = logger;
            _signal = signal;
        }

        // ─────────────────────────────────────────────────────────────────────
        // Events
        // ─────────────────────────────────────────────────────────────────────

        public Task NotifySignupAsync(string userId) => SafeAsync(nameof(NotifySignupAsync), userId, async () =>
        {
            var user = await GetActiveUserAsync(userId);
            if (user == null) return;

            var firstName = FirstName(user);
            var notification = Build(user,
                NotificationTypes.Welcome, NotificationCategories.Account, NotificationSeverities.Success, "celebration",
                $"Welcome to HyCharge, {firstName}! ⚡",
                "Your account is ready. Add your EV and top up your wallet to start your first charge.",
                new[]
                {
                    NotificationAction.Primary("Add my vehicle", VehiclesRoute, "directions_car"),
                    NotificationAction.Secondary("Top up wallet", WalletRoute, "add_card", Query("action", "topup")),
                    NotificationAction.Secondary("Find a charger", DashboardRoute, "ev_station"),
                },
                "User", user.RecId, $"{NotificationTypes.Welcome}:{user.RecId}",
                NotificationEmailTemplates.SignUp,
                new SignUpEmailNotificationRequest
                {
                    ToEmail = user.EMailID,
                    CustomerName = firstName,
                    CtaUrl = NotificationLinks.AppUrl(_configuration, DashboardRoute)
                });

            await SaveAsync(notification);
        });

        public Task NotifyWalletCreditedAsync(string userId, string walletTransactionId, decimal amount, decimal newBalance,
            string paymentReference, bool addedBySupport = false) =>
            SafeAsync(nameof(NotifyWalletCreditedAsync), walletTransactionId, async () =>
            {
                if (amount <= 0) return;

                var user = await GetActiveUserAsync(userId);
                if (user == null) return;

                var notification = Build(user,
                    NotificationTypes.WalletCredited, NotificationCategories.Wallet, NotificationSeverities.Success, "account_balance_wallet",
                    Inv($"₹{amount:0.00} added to your wallet"),
                    addedBySupport
                        ? Inv($"HyCharge support added credit to your wallet. New balance ₹{newBalance:0.00}.")
                        : Inv($"Top-up successful. New balance ₹{newBalance:0.00} — you're ready to charge."),
                    new[]
                    {
                        NotificationAction.Primary("Find a charger", DashboardRoute, "ev_station"),
                        NotificationAction.Secondary("View wallet", WalletRoute, "receipt_long"),
                    },
                    "WalletTransaction", walletTransactionId, $"{NotificationTypes.WalletCredited}:{walletTransactionId}",
                    NotificationEmailTemplates.WalletRecharge,
                    new WalletRechargeEmailNotificationRequest
                    {
                        ToEmail = user.EMailID,
                        CustomerName = FirstName(user),
                        Amount = amount,
                        TransactionID = string.IsNullOrWhiteSpace(paymentReference) ? walletTransactionId : paymentReference,
                        Balance = newBalance,
                        CtaUrl = NotificationLinks.AppUrl(_configuration, WalletRoute)
                    });

                await SaveAsync(notification);
            });

        public Task NotifyAutochargeMovedAsync(UserVehicle previousVehicle, string mac, bool byAdmin) =>
            SafeAsync(nameof(NotifyAutochargeMovedAsync), previousVehicle?.RecId, async () =>
            {
                if (previousVehicle == null) return;

                var user = await GetActiveUserAsync(previousVehicle.UserId);
                if (user == null) return;

                string car = string.IsNullOrWhiteSpace(previousVehicle.CarRegistrationNumber)
                    ? "your car"
                    : $"your car {previousVehicle.CarRegistrationNumber}";
                string maskedMac = AutochargeLinker.Mask(mac);

                var notification = Build(user,
                    NotificationTypes.AutochargeMoved, NotificationCategories.Account, NotificationSeverities.Warning, "bolt",
                    "Autocharge moved to another account",
                    byAdmin
                        ? $"HyCharge support moved Autocharge for {car} (vehicle ID {maskedMac}) to another account. Plugging it in no longer charges your wallet. If you didn't expect this, contact support."
                        : $"Autocharge for {car} (vehicle ID {maskedMac}) was set up on another HyCharge account. Plugging it in no longer charges your wallet. If you didn't expect this, contact support.",
                    new[]
                    {
                        NotificationAction.Primary("Contact support", SupportRoute, "support_agent"),
                        NotificationAction.Secondary("My vehicles", VehiclesRoute, "directions_car"),
                    },
                    "UserVehicle", previousVehicle.RecId,
                    // One per hand-over: the same car may legitimately move back and forth
                    $"{NotificationTypes.AutochargeMoved}:{previousVehicle.RecId}:{DateTime.UtcNow.Ticks}");

                await SaveAsync(notification);
            });

        public Task NotifySessionCompletedAsync(string sessionId) => SafeAsync(nameof(NotifySessionCompletedAsync), sessionId, async () =>
        {
            var session = await _db.ChargingSessions.AsNoTracking().FirstOrDefaultAsync(s => s.RecId == sessionId);
            if (session == null || session.EndTime == DateTime.MinValue) return;

            // Closed only to clean up a duplicate / an already-billed session: the billed one carries the notification
            if (session.StopReason == SessionStopReasons.SystemClosed &&
                (session.StopReasonDetail?.StartsWith("Duplicate of session", StringComparison.OrdinalIgnoreCase) == true ||
                 session.StopReasonDetail?.StartsWith("Already billed", StringComparison.OrdinalIgnoreCase) == true))
            {
                return;
            }

            var user = await GetActiveUserAsync(session.UserId);
            if (user == null) return;

            var (hubName, chargePointId) = await GetStationLabelAsync(session.ChargingStationID);
            var energy = ParseDecimal(session.EnergyTransmitted);
            var fee = ParseDecimal(session.ChargingTotalFee);
            var duration = session.EndTime - session.StartTime;
            var durationText = FormatDuration(duration);

            var viewQuery = Query("session", session.RecId);
            var reportQuery = Query("new", "1", "session", session.RecId, "category", "Charger");
            var dedupeKey = $"{NotificationTypes.SessionCompleted}:{session.RecId}";

            // No energy delivered: nothing to receipt, so no email — just tell them they weren't charged
            if (session.StopReason == SessionStopReasons.ZeroEnergy || (energy < 0.001m && fee == 0))
            {
                var noEnergy = Build(user,
                    NotificationTypes.SessionNoEnergy, NotificationCategories.Charging, NotificationSeverities.Warning, "power_off",
                    $"No energy delivered at {hubName}",
                    $"Your session was closed after {durationText} because the charger didn't deliver any energy. You weren't charged.",
                    new[]
                    {
                        NotificationAction.Primary("Find another charger", DashboardRoute, "ev_station"),
                        NotificationAction.Secondary("Report a problem", SupportRoute, "support_agent", reportQuery),
                    },
                    "ChargingSession", session.RecId, dedupeKey);

                await SaveAsync(noEnergy);
                return;
            }

            var balance = await GetBalanceAfterSessionAsync(session.RecId, user);
            var lowBalanceThreshold = _configuration.GetValue<decimal>("Notifications:LowBalanceThreshold", 100m);
            var lowBalance = balance < lowBalanceThreshold;

            var reason = session.StopReason switch
            {
                SessionStopReasons.LimitReached => string.IsNullOrWhiteSpace(session.StopReasonDetail)
                    ? "Stopped automatically — your session limit was reached. "
                    : $"Stopped automatically — session limit reached ({session.StopReasonDetail}). ",
                SessionStopReasons.ChargerDisconnected => "The charger went offline, so we closed your session. ",
                _ => string.Empty
            };
            var message = reason + Inv($"{energy:0.##} kWh in {durationText} · ₹{fee:0.00} charged · Balance ₹{balance:0.00}");
            if (balance < 0)
            {
                message += ". Your balance is negative — please top up before your next charge.";
            }
            else if (lowBalance)
            {
                message += ". Running low — top up to keep charging.";
            }

            var actions = new List<NotificationAction>
            {
                NotificationAction.Primary("View receipt", SessionsRoute, "receipt_long", viewQuery)
            };
            if (lowBalance)
            {
                actions.Add(NotificationAction.Secondary("Top up wallet", WalletRoute, "add_card", Query("action", "topup")));
            }
            actions.Add(NotificationAction.Secondary("Report a problem", SupportRoute, "support_agent", reportQuery));

            var start = ToDisplayTime(session.StartTime);
            var end = ToDisplayTime(session.EndTime);

            var notification = Build(user,
                NotificationTypes.SessionCompleted, NotificationCategories.Charging,
                balance < 0 ? NotificationSeverities.Warning : NotificationSeverities.Success, "ev_station",
                $"Charging complete at {hubName}",
                message,
                actions,
                "ChargingSession", session.RecId, dedupeKey,
                NotificationEmailTemplates.ChargingSessionSummary,
                new ChargingSessionSummaryEmailNotificationRequest
                {
                    ToEmail = user.EMailID,
                    CustomerName = FirstName(user),
                    StationName = !string.IsNullOrEmpty(chargePointId) && hubName != chargePointId ? $"{hubName} ({chargePointId})" : hubName,
                    Date = start.ToString("dd MMM yyyy", CultureInfo.InvariantCulture),
                    StartTime = start.ToString("hh:mm tt", CultureInfo.InvariantCulture),
                    EndTime = end.ToString("hh:mm tt", CultureInfo.InvariantCulture),
                    Energy = Math.Round(energy, 2),
                    Duration = durationText,
                    Amount = fee,
                    Balance = balance,
                    CtaUrl = NotificationLinks.AppUrl(_configuration, SessionsRoute, viewQuery)
                });

            await SaveAsync(notification);
        });

        public Task NotifyTicketCreatedAsync(string ticketRecId) => SafeAsync(nameof(NotifyTicketCreatedAsync), ticketRecId, async () =>
        {
            var ticket = await _db.ServiceTickets.AsNoTracking().FirstOrDefaultAsync(t => t.RecId == ticketRecId);
            if (ticket == null) return;

            var notifications = new List<UserNotification>();
            var viewQuery = Query("ticket", ticket.ServiceTicketId);

            var reporter = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.RecId == ticket.UserId);
            if (reporter != null && reporter.Active == 1)
            {
                notifications.Add(Build(reporter,
                    NotificationTypes.TicketCreated, NotificationCategories.Support, NotificationSeverities.Info, "support_agent",
                    $"We've received your ticket {ticket.ServiceTicketId}",
                    $"\"{ticket.Subject}\" — our support team will look into it. We'll notify you here as soon as there's an update.",
                    new[]
                    {
                        NotificationAction.Primary("View ticket", SupportRoute, "confirmation_number", viewQuery),
                    },
                    "ServiceTicket", ticket.ServiceTicketId, $"{NotificationTypes.TicketCreated}:{ticket.RecId}",
                    NotificationEmailTemplates.IssueTicketCreated,
                    new IssueTicketCreatedEmailNotificationRequest
                    {
                        ToEmail = reporter.EMailID,
                        CustomerName = FirstName(reporter),
                        TicketID = ticket.ServiceTicketId,
                        CtaUrl = NotificationLinks.AppUrl(_configuration, SupportRoute, viewQuery)
                    }));
            }

            // Support desk: every active admin (except the reporter) gets a tray alert
            var admins = await _db.Users.AsNoTracking()
                .Where(u => u.Active == 1 && (u.UserRole == "Administrator" || u.UserRole == "Admin") && u.RecId != ticket.UserId)
                .ToListAsync();

            var reporterName = reporter == null ? "A customer" : FullName(reporter);
            var highPriority = string.Equals(ticket.Priority, "High", StringComparison.OrdinalIgnoreCase);
            foreach (var admin in admins)
            {
                notifications.Add(Build(admin,
                    NotificationTypes.AdminTicketCreated, NotificationCategories.Admin,
                    highPriority ? NotificationSeverities.Warning : NotificationSeverities.Info,
                    TicketCategoryIcon(ticket.Category),
                    $"New {(ticket.Priority ?? "Medium").ToLowerInvariant()} priority ticket · {ticket.ServiceTicketId}",
                    $"{reporterName}: \"{ticket.Subject}\" ({ticket.Category})",
                    new[]
                    {
                        NotificationAction.Primary("Manage ticket", SupportRoute, "edit_note",
                            Query("ticket", ticket.ServiceTicketId, "manage", "1")),
                        NotificationAction.Secondary("Open support desk", SupportRoute, "support_agent", Query("tab", "all")),
                    },
                    "ServiceTicket", ticket.ServiceTicketId, $"{NotificationTypes.AdminTicketCreated}:{ticket.RecId}"));
            }

            await SaveAsync(notifications.ToArray());
        });

        public Task NotifyTicketStatusChangedAsync(string ticketRecId, string previousStatus) =>
            SafeAsync(nameof(NotifyTicketStatusChangedAsync), ticketRecId, async () =>
            {
                var ticket = await _db.ServiceTickets.AsNoTracking().FirstOrDefaultAsync(t => t.RecId == ticketRecId);
                if (ticket == null || string.Equals(ticket.Status, previousStatus, StringComparison.OrdinalIgnoreCase)) return;

                var user = await GetActiveUserAsync(ticket.UserId);
                if (user == null) return;

                var id = ticket.ServiceTicketId;
                var viewQuery = Query("ticket", id);
                var viewTicket = NotificationAction.Primary("View ticket", SupportRoute, "confirmation_number", viewQuery);
                // One notification per status change; the same change reported twice is deduplicated
                string Key(string type) => $"{type}:{ticket.RecId}:{ticket.UpdatedOn.Ticks}";

                UserNotification notification;
                switch (ticket.Status)
                {
                    case "InProgress":
                        notification = Build(user,
                            NotificationTypes.TicketInProgress, NotificationCategories.Support, NotificationSeverities.Info, "pending_actions",
                            $"We're working on ticket {id}",
                            $"Our support team has picked up \"{ticket.Subject}\". We'll let you know as soon as it's resolved.",
                            new[] { viewTicket },
                            "ServiceTicket", id, Key(NotificationTypes.TicketInProgress));
                        break;

                    case "Resolved":
                        var resolution = string.IsNullOrWhiteSpace(ticket.ResolutionNotes) ? null : ticket.ResolutionNotes.Trim();
                        notification = Build(user,
                            NotificationTypes.TicketResolved, NotificationCategories.Support, NotificationSeverities.Success, "task_alt",
                            $"Ticket {id} resolved",
                            resolution != null
                                ? $"\"{ticket.Subject}\" — {resolution}"
                                : $"Our team has resolved \"{ticket.Subject}\".",
                            new[]
                            {
                                NotificationAction.Primary("View resolution", SupportRoute, "task_alt", viewQuery),
                                NotificationAction.Secondary("Still need help?", SupportRoute, "contact_support",
                                    Query("new", "1", "category", ticket.Category)),
                            },
                            "ServiceTicket", id, Key(NotificationTypes.TicketResolved),
                            NotificationEmailTemplates.IssueResolved,
                            new IssueResolvedEmailNotificationRequest
                            {
                                ToEmail = user.EMailID,
                                CustomerName = FirstName(user),
                                TicketID = id,
                                AdminRemark = resolution ?? "Your issue has been resolved by our support team.",
                                CtaUrl = NotificationLinks.AppUrl(_configuration, SupportRoute, viewQuery)
                            });
                        break;

                    case "Closed":
                        notification = Build(user,
                            NotificationTypes.TicketClosed, NotificationCategories.Support, NotificationSeverities.Info, "lock",
                            $"Ticket {id} closed",
                            $"\"{ticket.Subject}\" has been closed. If the problem comes back, you can raise a new ticket anytime.",
                            new[]
                            {
                                viewTicket,
                                NotificationAction.Secondary("Raise a new ticket", SupportRoute, "add_comment",
                                    Query("new", "1", "category", ticket.Category)),
                            },
                            "ServiceTicket", id, Key(NotificationTypes.TicketClosed));
                        break;

                    case "Open":
                        notification = Build(user,
                            NotificationTypes.TicketReopened, NotificationCategories.Support, NotificationSeverities.Info, "replay",
                            $"Ticket {id} reopened",
                            $"\"{ticket.Subject}\" is open again and back in our support queue.",
                            new[] { viewTicket },
                            "ServiceTicket", id, Key(NotificationTypes.TicketReopened));
                        break;

                    default:
                        return;
                }

                await SaveAsync(notification);
            });

        // ─────────────────────────────────────────────────────────────────────
        // Helpers
        // ─────────────────────────────────────────────────────────────────────

        private async Task SafeAsync(string what, string id, Func<Task> work)
        {
            if (!_configuration.GetValue("Notifications:Enabled", true))
            {
                return;
            }

            try
            {
                await work();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Notification {What} for {Id} failed; the action itself is not affected", what, id);
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }

        private UserNotification Build(
            Users user, string type, string category, string severity, string icon,
            string title, string message, IEnumerable<NotificationAction> actions,
            string referenceType, string referenceId, string dedupeKey,
            string emailTemplate = null, object emailPayload = null)
        {
            var now = DateTime.UtcNow;
            var actionList = actions?.Where(a => a != null).ToList() ?? new List<NotificationAction>();

            var notification = new UserNotification
            {
                RecId = Guid.NewGuid().ToString(),
                UserId = user.RecId,
                Type = type,
                Category = category,
                Severity = severity,
                Icon = icon,
                Title = Truncate(title, 200),
                Message = Truncate(message, 1000),
                ActionsJson = actionList.Count > 0 ? JsonSerializer.Serialize(actionList, Json) : null,
                ReferenceType = referenceType,
                ReferenceId = Truncate(referenceId, 100),
                DedupeKey = dedupeKey == null ? null : Truncate($"{dedupeKey}:{user.RecId}", 200),
                IsRead = false,
                EmailStatus = NotificationEmailStatus.None,
                Active = 1,
                CreatedOn = now,
                UpdatedOn = now
            };

            if (emailTemplate != null && emailPayload != null)
            {
                notification.EmailTemplate = emailTemplate;

                if (!_configuration.GetValue("Notifications:EmailEnabled", true))
                {
                    notification.EmailStatus = NotificationEmailStatus.Skipped;
                    notification.EmailLastError = "Emails are switched off (Notifications:EmailEnabled).";
                }
                else if (!HasValidEmail(user))
                {
                    notification.EmailStatus = NotificationEmailStatus.Skipped;
                    notification.EmailLastError = "No valid email address on the account.";
                }
                else
                {
                    notification.EmailStatus = NotificationEmailStatus.Pending;
                    notification.EmailPayloadJson = SerializeEmailPayload(emailPayload);
                }
            }

            return notification;
        }

        /// <summary>
        /// The email's snapshot values (amounts, balance, session totals as they were at the event), kept
        /// only while the email is queued: the dispatcher clears it once the row is Sent/Skipped/Failed.
        /// The address is left out: the dispatcher always sends to the account's current email, so
        /// storing it would only keep a copy of it on every row.
        /// </summary>
        private static string SerializeEmailPayload(object emailPayload)
        {
            var node = JsonSerializer.SerializeToNode(emailPayload, emailPayload.GetType(), Json);
            if (node is JsonObject obj)
            {
                obj.Remove("toEmail");
            }
            return node?.ToJsonString(Json) ?? "{}";
        }

        private async Task SaveAsync(params UserNotification[] items)
        {
            var list = items.Where(i => i != null).ToList();
            if (list.Count == 0) return;

            var keys = list.Where(i => i.DedupeKey != null).Select(i => i.DedupeKey).ToList();
            if (keys.Count > 0)
            {
                var existing = await _db.UserNotifications.AsNoTracking()
                    .Where(n => keys.Contains(n.DedupeKey))
                    .Select(n => n.DedupeKey)
                    .ToListAsync();
                if (existing.Count > 0)
                {
                    list = list.Where(i => i.DedupeKey == null || !existing.Contains(i.DedupeKey)).ToList();
                    if (list.Count == 0)
                    {
                        _logger.LogDebug("Notification(s) {Keys} already exist; not adding again", string.Join(", ", existing));
                        return;
                    }
                }
            }

            await ApplyEmailPreferencesAsync(list);

            try
            {
                _db.UserNotifications.AddRange(list);
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                // Most likely the same event reported at the same moment by another request (unique DedupeKey)
                _logger.LogInformation(ex, "Notification(s) {Types} not saved (probably a duplicate event)",
                    string.Join(", ", list.Select(i => i.DedupeKey ?? i.Type)));
                return;
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }

            if (list.Any(i => i.EmailStatus == NotificationEmailStatus.Pending))
            {
                _signal.Wake();
            }
        }

        /// <summary>
        /// A customer who switched this kind of email off still gets the tray item, but the email is
        /// recorded as Skipped (so the admin log shows why) and never queued. One query for the whole
        /// batch, a primary-key seek per (user, category).
        /// </summary>
        private async Task ApplyEmailPreferencesAsync(List<UserNotification> items)
        {
            var queued = items
                .Where(i => i.EmailStatus == NotificationEmailStatus.Pending)
                .Select(i => (Item: i, Category: EmailPreferenceCategories.ForTemplate(i.EmailTemplate)))
                .Where(x => x.Category != null)
                .ToList();
            if (queued.Count == 0) return;

            var userIds = queued.Select(x => x.Item.UserId).Distinct().ToList();
            var categories = queued.Select(x => x.Category).Distinct().ToList();
            var optedOut = await _db.UserEmailPreferences.AsNoTracking()
                .Where(p => userIds.Contains(p.UserId) && categories.Contains(p.Category) && !p.Enabled)
                .Select(p => new { p.UserId, p.Category })
                .ToListAsync();
            if (optedOut.Count == 0) return;

            var off = optedOut.Select(p => (p.UserId, p.Category)).ToHashSet();
            foreach (var (item, category) in queued)
            {
                if (off.Contains((item.UserId, category)))
                {
                    item.EmailStatus = NotificationEmailStatus.Skipped;
                    item.EmailLastError = EmailPreferenceCategories.OptedOutReason;
                    item.EmailPayloadJson = null;
                }
            }
        }

        private Task<Users> GetActiveUserAsync(string userId) =>
            string.IsNullOrEmpty(userId)
                ? Task.FromResult<Users>(null)
                : _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.RecId == userId && u.Active == 1);

        private async Task<(string HubName, string ChargePointId)> GetStationLabelAsync(string stationId)
        {
            var station = await _db.ChargingStations.AsNoTracking()
                .Where(s => s.RecId == stationId)
                .Select(s => new { s.ChargingPointId, s.ChargingHubId })
                .FirstOrDefaultAsync();
            if (station == null)
            {
                return ("a HyCharge station", null);
            }

            var hubName = await _db.ChargingHubs.AsNoTracking()
                .Where(h => h.RecId == station.ChargingHubId)
                .Select(h => h.ChargingHubName)
                .FirstOrDefaultAsync();

            return (string.IsNullOrWhiteSpace(hubName) ? station.ChargingPointId : hubName.Trim(), station.ChargingPointId);
        }

        private async Task<decimal> GetBalanceAfterSessionAsync(string sessionId, Users user)
        {
            var balanceAfter = await _db.WalletTransactionLogs.AsNoTracking()
                .Where(w => w.ChargingSessionId == sessionId && w.TransactionType == "Debit" && w.Active == 1)
                .OrderByDescending(w => w.CreatedOn)
                .Select(w => w.CurrentCreditBalance)
                .FirstOrDefaultAsync();

            return ParseDecimal(balanceAfter ?? user.CreditBalance);
        }

        internal static bool HasValidEmail(Users user) =>
            !string.IsNullOrWhiteSpace(user?.EMailID) && MailboxAddress.TryParse(user.EMailID.Trim(), out _);

        private static string FirstName(Users user) =>
            string.IsNullOrWhiteSpace(user.FirstName) ? "there" : user.FirstName.Trim();

        private static string FullName(Users user)
        {
            var name = $"{user.FirstName} {user.LastName}".Trim();
            return string.IsNullOrEmpty(name) ? (user.PhoneNumber ?? "A customer") : name;
        }

        private static string TicketCategoryIcon(string category) => category switch
        {
            "Charger" => "ev_station",
            "Payment" => "payment",
            "Account" => "manage_accounts",
            _ => "build"
        };

        private static Dictionary<string, string> Query(params string[] keyValues)
        {
            var query = new Dictionary<string, string>();
            for (var i = 0; i + 1 < keyValues.Length; i += 2)
            {
                if (!string.IsNullOrEmpty(keyValues[i + 1]))
                {
                    query[keyValues[i]] = keyValues[i + 1];
                }
            }
            return query;
        }

        /// <summary>Stored amounts are written as "F2"/"F3" strings; read them culture-independently.</summary>
        private static decimal ParseDecimal(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0m;
            if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var invariant)) return invariant;
            return decimal.TryParse(value, NumberStyles.Number, CultureInfo.CurrentCulture, out var local) ? local : 0m;
        }

        private static string Inv(FormattableString text) => FormattableString.Invariant(text);

        private static string Truncate(string value, int max) =>
            value == null || value.Length <= max ? value : value.Substring(0, max - 1) + "…";

        private static string FormatDuration(TimeSpan duration)
        {
            if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
            if (duration.TotalHours >= 1) return $"{(int)duration.TotalHours}h {duration.Minutes:00}m";
            if (duration.TotalMinutes >= 1) return $"{(int)duration.TotalMinutes} min";
            return $"{duration.Seconds} sec";
        }

        /// <summary>Session times are stored in UTC; emails show them in the customer's time zone (IST by default).</summary>
        private DateTime ToDisplayTime(DateTime utc)
        {
            if (_displayZone == null)
            {
                foreach (var id in new[] { _configuration["Notifications:TimeZone"], "Asia/Kolkata", "India Standard Time" })
                {
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    try
                    {
                        _displayZone = TimeZoneInfo.FindSystemTimeZoneById(id);
                        break;
                    }
                    catch (Exception)
                    {
                        // try the next id
                    }
                }
                _displayZone ??= TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromMinutes(330), "IST", "IST");
            }

            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _displayZone);
        }
    }
}
