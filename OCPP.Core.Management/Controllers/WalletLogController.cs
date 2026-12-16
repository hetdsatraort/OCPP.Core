using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using OCPP.Core.Management.Models.WalletLog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Controllers
{
    /// <summary>
    /// Admin log of every wallet credit and debit across the system: top-ups, charging and roaming
    /// session charges, and adjustments made by administrators (WalletTransactionLogs, active rows).
    ///
    /// Built like EmailLogController for a growing table:
    /// - Bounded by a date range (default: last 7 days), except for exact-reference searches.
    /// - Keyset paging on (CreatedOn, RecId) via an opaque cursor: no OFFSET and no COUNT(*).
    /// - Customer names and session places are looked up for the page only.
    /// - Stats are limited to MaxStatsDays. Balances are stored as text, so amounts can't be summed in
    ///   SQL: rows stream from a narrow projection (two balances and a few flags, all in the covering
    ///   index) into running totals, so memory stays flat however long the period.
    ///
    /// The source of an entry (top-up, charging, roaming, adjustment) is not stored; it is worked out
    /// from what every writer already records — see SourceOf and ApplySource, which must agree.
    /// </summary>
    [Authorize(Roles = "Administrator,Admin")]
    [Route("api/[controller]")]
    [ApiController]
    public class WalletLogController : ControllerBase
    {
        private const int DefaultDays = 7;
        private const int MaxStatsDays = 92;
        private const int MaxPageSize = 100;
        /// <summary>A search matching more customers than this asks the admin to narrow it down</summary>
        private const int MaxSearchUsers = 200;

        // How writers mark their entries (constants, so EF inlines them into LIKE patterns)
        private const string DebitType = "Debit";
        /// <summary>PaymentController: AdditionalInfo1 = "OrderId: {razorpay order id}"</summary>
        private const string TopUpNotePrefix = "OrderId:";
        /// <summary>OcpiOrphanSessionService: AdditionalInfo1 = "OCPI partner session …"</summary>
        private const string RoamingNotePrefix = "OCPI partner session";

        private readonly OCPPCoreContext _dbContext;
        private readonly ILogger<WalletLogController> _logger;

        public WalletLogController(OCPPCoreContext dbContext, ILogger<WalletLogController> logger)
        {
            _dbContext = dbContext;
            _logger = logger;
        }

        /// <summary>
        /// Wallet entries, newest first.
        /// GET /api/WalletLog?from=&amp;to=&amp;direction=Debit&amp;source=Charging&amp;search=&amp;userId=&amp;cursor=&amp;pageSize=50
        /// from/to: ISO timestamps (default: the last 7 days). direction: Credit | Debit.
        /// source: TopUp | Charging | Roaming | Adjustment. search: customer email, phone or name (3+
        /// characters), or an exact reference — Razorpay order_… / pay_… id, or an entry, session or
        /// customer id — which searches every date. cursor: NextCursor from the previous page.
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> GetLog(
            [FromQuery] DateTimeOffset? from = null,
            [FromQuery] DateTimeOffset? to = null,
            [FromQuery] string direction = null,
            [FromQuery] string source = null,
            [FromQuery] string search = null,
            [FromQuery] string userId = null,
            [FromQuery] string cursor = null,
            [FromQuery] int pageSize = 50)
        {
            var (fromUtc, toUtc) = ResolveRange(from, to);
            if (fromUtc >= toUtc)
                return BadRequest(new WalletLogListResponse { Success = false, Message = "'from' must be before 'to'." });

            bool? debitsOnly = null;
            if (!string.IsNullOrWhiteSpace(direction))
            {
                if (direction.Equals("Debit", StringComparison.OrdinalIgnoreCase)) debitsOnly = true;
                else if (direction.Equals("Credit", StringComparison.OrdinalIgnoreCase)) debitsOnly = false;
                else return BadRequest(new WalletLogListResponse { Success = false, Message = $"Unknown direction '{direction}'." });
            }

            if (!string.IsNullOrWhiteSpace(source) && !WalletLogSources.All.Contains(source))
                return BadRequest(new WalletLogListResponse { Success = false, Message = $"Unknown source '{source}'." });

            DateTime? afterCreatedOn = null;
            string afterRecId = null;
            if (!string.IsNullOrWhiteSpace(cursor))
            {
                if (!TryParseCursor(cursor, out var cursorCreatedOn, out afterRecId))
                    return BadRequest(new WalletLogListResponse { Success = false, Message = "Invalid cursor." });
                afterCreatedOn = cursorCreatedOn;
            }

            search = search?.Trim();
            if (!string.IsNullOrEmpty(search) && search.Length < 3)
                return BadRequest(new WalletLogListResponse { Success = false, Message = "Search needs at least 3 characters." });
            if (search?.Length > 100)
                return BadRequest(new WalletLogListResponse { Success = false, Message = "Search is too long." });

            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

            try
            {
                var response = new WalletLogListResponse { Success = true, From = fromUtc, To = toUtc };

                var query = _dbContext.WalletTransactionLogs.AsNoTracking().Where(w => w.Active == 1);

                // An exact reference finds its entries whatever the period: support often has an order
                // id or a session id from weeks ago and no idea of the date
                var reference = string.IsNullOrEmpty(search) ? null : ReferenceFilter(search);
                if (reference != null)
                {
                    query = reference(query);
                    response.AllTime = true;
                }
                else
                {
                    query = query.Where(w => w.CreatedOn >= fromUtc && w.CreatedOn < toUtc);
                }

                if (debitsOnly == true)
                    query = query.Where(w => w.TransactionType == DebitType);
                else if (debitsOnly == false)
                    query = query.Where(w => w.TransactionType != DebitType);

                if (!string.IsNullOrWhiteSpace(source))
                    query = ApplySource(query, source);

                if (!string.IsNullOrWhiteSpace(userId))
                    query = query.Where(w => w.UserId == userId);

                if (!string.IsNullOrEmpty(search) && reference == null)
                {
                    // Resolve customers first, then filter the log by their ids (indexed FK column)
                    var userIds = await FindUserIdsAsync(search);
                    if (userIds.Count == 0)
                    {
                        response.Message = "No customer matches that search.";
                        return Ok(response);
                    }
                    response.SearchTruncated = userIds.Count > MaxSearchUsers;
                    var ids = userIds.Take(MaxSearchUsers).ToList();
                    query = query.Where(w => ids.Contains(w.UserId));
                }

                if (afterCreatedOn.HasValue)
                {
                    var c = afterCreatedOn.Value;
                    var rid = afterRecId;
                    query = query.Where(w => w.CreatedOn < c || (w.CreatedOn == c && string.Compare(w.RecId, rid) < 0));
                }

                var rows = await query
                    .OrderByDescending(w => w.CreatedOn)
                    .ThenByDescending(w => w.RecId)
                    .Take(pageSize + 1)
                    .Select(w => new
                    {
                        w.RecId,
                        w.UserId,
                        w.TransactionType,
                        w.PreviousCreditBalance,
                        w.CurrentCreditBalance,
                        w.PaymentRecId,
                        w.ChargingSessionId,
                        w.AdditionalInfo1,
                        w.AdditionalInfo2,
                        w.AdditionalInfo3,
                        w.CreatedOn
                    })
                    .ToListAsync();

                var hasMore = rows.Count > pageSize;
                if (hasMore)
                    rows.RemoveAt(rows.Count - 1);

                // Customers on this page only
                var pageUserIds = rows.Select(r => r.UserId).Where(id => id != null).Distinct().ToList();
                var users = await _dbContext.Users.AsNoTracking()
                    .Where(u => pageUserIds.Contains(u.RecId))
                    .Select(u => new { u.RecId, u.FirstName, u.LastName, u.EMailID, u.PhoneNumber })
                    .ToDictionaryAsync(u => u.RecId);

                // Where this page's charging sessions took place
                var sessionIds = rows.Select(r => r.ChargingSessionId).Where(id => id != null).Distinct().ToList();
                var places = sessionIds.Count == 0
                    ? new Dictionary<string, (string ChargingPointId, string HubName)>()
                    : (await (from s in _dbContext.ChargingSessions.AsNoTracking()
                              where sessionIds.Contains(s.RecId)
                              join st in _dbContext.ChargingStations.AsNoTracking() on s.ChargingStationID equals st.RecId into sts
                              from st in sts.DefaultIfEmpty()
                              join h in _dbContext.ChargingHubs.AsNoTracking() on st.ChargingHubId equals h.RecId into hs
                              from h in hs.DefaultIfEmpty()
                              select new { s.RecId, ChargingPointId = st.ChargingPointId, HubName = h.ChargingHubName })
                              .ToListAsync())
                        .GroupBy(p => p.RecId)
                        .ToDictionary(g => g.Key, g => (g.First().ChargingPointId, g.First().HubName));

                response.Entries = rows.Select(r =>
                {
                    users.TryGetValue(r.UserId ?? string.Empty, out var u);
                    var name = u == null ? null : $"{u.FirstName} {u.LastName}".Trim();
                    (string ChargingPointId, string HubName) place = default;
                    if (r.ChargingSessionId != null)
                        places.TryGetValue(r.ChargingSessionId, out place);

                    var previous = ParseBalance(r.PreviousCreditBalance);
                    var current = ParseBalance(r.CurrentCreditBalance);
                    var entrySource = SourceOf(r.TransactionType, r.ChargingSessionId != null,
                        StartsWith(r.AdditionalInfo1, TopUpNotePrefix), StartsWith(r.AdditionalInfo1, RoamingNotePrefix));

                    return new WalletLogEntryDto
                    {
                        Id = r.RecId,
                        CreatedOn = Utc(r.CreatedOn),
                        Direction = IsDebit(r.TransactionType) ? "Debit" : "Credit",
                        Source = entrySource,
                        SourceLabel = WalletLogSources.Label(entrySource),
                        TransactionType = r.TransactionType,
                        Amount = current - previous,
                        PreviousBalance = previous,
                        NewBalance = current,
                        Note = r.AdditionalInfo1,
                        Detail = r.AdditionalInfo2,
                        Detail2 = r.AdditionalInfo3,
                        PaymentRecId = r.PaymentRecId,
                        ChargingSessionId = r.ChargingSessionId,
                        ChargingPointId = place.ChargingPointId,
                        HubName = place.HubName,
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
                    ? $"Showing entries for the first {MaxSearchUsers} matching customers. Narrow the search to see others."
                    : response.AllTime
                        ? "Matched by reference across all dates."
                        : "Wallet log retrieved.";
                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reading the wallet log");
                return StatusCode(500, new WalletLogListResponse { Success = false, Message = "Internal server error." });
            }
        }

        /// <summary>
        /// Money in and out for a period (at most MaxStatsDays), by source, and the balances customers hold now.
        /// GET /api/WalletLog/stats?from=&amp;to=
        /// </summary>
        [HttpGet("stats")]
        public async Task<IActionResult> GetStats([FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null)
        {
            var (fromUtc, toUtc) = ResolveRange(from, to);
            if (fromUtc >= toUtc)
                return BadRequest(new WalletLogStatsResponse { Success = false, Message = "'from' must be before 'to'." });

            var clamped = false;
            if (toUtc - fromUtc > TimeSpan.FromDays(MaxStatsDays))
            {
                fromUtc = toUtc.AddDays(-MaxStatsDays);
                clamped = true;
            }

            try
            {
                // Balances are text columns, so they are summed here, not in SQL. Rows are streamed from the
                // narrowest projection (covered by IX_WalletTransactionLogs_CreatedOn) into running totals:
                // memory grows with the number of customers, not the number of entries.
                var bySource = WalletLogSources.All.ToDictionary(s => s, _ => new Totals());
                var customers = new HashSet<string>();

                var rows = _dbContext.WalletTransactionLogs.AsNoTracking()
                    .Where(w => w.Active == 1 && w.CreatedOn >= fromUtc && w.CreatedOn < toUtc)
                    .Select(w => new
                    {
                        w.UserId,
                        w.TransactionType,
                        w.PreviousCreditBalance,
                        w.CurrentCreditBalance,
                        HasSession = w.ChargingSessionId != null,
                        TopUpNote = w.AdditionalInfo1 != null && w.AdditionalInfo1.StartsWith(TopUpNotePrefix),
                        RoamingNote = w.AdditionalInfo1 != null && w.AdditionalInfo1.StartsWith(RoamingNotePrefix)
                    })
                    .AsAsyncEnumerable();

                await foreach (var r in rows.WithCancellation(HttpContext.RequestAborted))
                {
                    var amount = ParseBalance(r.CurrentCreditBalance) - ParseBalance(r.PreviousCreditBalance);
                    var totals = bySource[SourceOf(r.TransactionType, r.HasSession, r.TopUpNote, r.RoamingNote)];
                    if (IsDebit(r.TransactionType))
                    {
                        totals.DebitCount++;
                        totals.DebitTotal -= amount; // debits are posted negative; report them as positive
                    }
                    else
                    {
                        totals.CreditCount++;
                        totals.CreditTotal += amount;
                    }
                    if (r.UserId != null)
                        customers.Add(r.UserId);
                }

                // Right now: what active customers hold, and what those in the red owe
                var balances = await _dbContext.Users.AsNoTracking()
                    .Where(u => u.Active == 1 && u.CreditBalance != null && u.CreditBalance != ""
                                && u.CreditBalance != "0" && u.CreditBalance != "0.00")
                    .Select(u => u.CreditBalance)
                    .ToListAsync();
                var parsed = balances.Select(ParseBalance).ToList();

                var all = bySource.Values;
                var creditTotal = all.Sum(t => t.CreditTotal);
                var debitTotal = all.Sum(t => t.DebitTotal);
                var creditCount = all.Sum(t => t.CreditCount);
                var debitCount = all.Sum(t => t.DebitCount);

                var response = new WalletLogStatsResponse
                {
                    Success = true,
                    Message = clamped ? $"Stats cover at most {MaxStatsDays} days; showing the last {MaxStatsDays}." : "Wallet stats retrieved.",
                    From = fromUtc,
                    To = toUtc,
                    RangeClamped = clamped,
                    Total = creditCount + debitCount,
                    CreditCount = creditCount,
                    CreditTotal = creditTotal,
                    DebitCount = debitCount,
                    DebitTotal = debitTotal,
                    Net = creditTotal - debitTotal,
                    Customers = customers.Count,
                    BySource = WalletLogSources.All
                        .Select(s =>
                        {
                            var t = bySource[s];
                            return new WalletLogSourceStats
                            {
                                Source = s,
                                Label = WalletLogSources.Label(s),
                                Count = t.CreditCount + t.DebitCount,
                                CreditCount = t.CreditCount,
                                CreditTotal = t.CreditTotal,
                                DebitCount = t.DebitCount,
                                DebitTotal = t.DebitTotal
                            };
                        })
                        .Where(s => s.Count > 0)
                        .ToList(),
                    BalanceHeld = parsed.Where(b => b > 0).Sum(),
                    WalletsInCredit = parsed.Count(b => b > 0),
                    NegativeWallets = parsed.Count(b => b < 0),
                    NegativeTotal = -parsed.Where(b => b < 0).Sum(),
                    Sources = WalletLogSources.All
                        .Select(s => new WalletLogOption { Key = s, Label = WalletLogSources.Label(s) })
                        .ToList()
                };

                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reading wallet log stats");
                return StatusCode(500, new WalletLogStatsResponse { Success = false, Message = "Internal server error." });
            }
        }

        /// <summary>Running totals for one source while the stats stream through the period</summary>
        private sealed class Totals
        {
            public int CreditCount;
            public decimal CreditTotal;
            public int DebitCount;
            /// <summary>Positive: money taken</summary>
            public decimal DebitTotal;
        }

        // ─────────────────────────────────────────────────────────────────────
        // Classification. SourceOf (in memory) and ApplySource (in SQL) must give the same answer.

        /// <summary>The sign of an entry follows its type: every writer posts "Debit" as a negative amount</summary>
        private static bool IsDebit(string transactionType) =>
            string.Equals(transactionType, DebitType, StringComparison.OrdinalIgnoreCase);

        private static string SourceOf(string transactionType, bool hasSession, bool topUpNote, bool roamingNote)
        {
            if (!IsDebit(transactionType))
                return topUpNote ? WalletLogSources.TopUp : WalletLogSources.Adjustment;
            if (hasSession)
                return WalletLogSources.Charging;
            return roamingNote ? WalletLogSources.Roaming : WalletLogSources.Adjustment;
        }

        private static IQueryable<WalletTransactionLog> ApplySource(IQueryable<WalletTransactionLog> query, string source) => source switch
        {
            WalletLogSources.TopUp => query.Where(w =>
                w.TransactionType != DebitType && w.AdditionalInfo1 != null && w.AdditionalInfo1.StartsWith(TopUpNotePrefix)),

            WalletLogSources.Charging => query.Where(w =>
                w.TransactionType == DebitType && w.ChargingSessionId != null),

            WalletLogSources.Roaming => query.Where(w =>
                w.TransactionType == DebitType && w.ChargingSessionId == null
                && w.AdditionalInfo1 != null && w.AdditionalInfo1.StartsWith(RoamingNotePrefix)),

            // Everything else; the explicit null checks keep rows without a note (NOT LIKE on NULL is unknown)
            WalletLogSources.Adjustment => query.Where(w =>
                (w.TransactionType != DebitType
                    && (w.AdditionalInfo1 == null || !w.AdditionalInfo1.StartsWith(TopUpNotePrefix)))
                || (w.TransactionType == DebitType && w.ChargingSessionId == null
                    && (w.AdditionalInfo1 == null || !w.AdditionalInfo1.StartsWith(RoamingNotePrefix)))),

            _ => query
        };

        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A filter for searches that name one thing exactly — a Razorpay order or payment id, or an id
        /// (wallet entry, charging session, payment history record or customer) — else null.
        /// </summary>
        private static Func<IQueryable<WalletTransactionLog>, IQueryable<WalletTransactionLog>> ReferenceFilter(string search)
        {
            if (search.StartsWith("order_", StringComparison.OrdinalIgnoreCase))
            {
                var note = $"{TopUpNotePrefix} {search}";
                return q => q.Where(w => w.AdditionalInfo1 == note);
            }

            if (search.StartsWith("pay_", StringComparison.OrdinalIgnoreCase))
            {
                // "PaymentId: pay_…" or "PaymentId: pay_… (description)"
                var exact = $"PaymentId: {search}";
                var withDescription = exact + " (";
                return q => q.Where(w => w.AdditionalInfo2 == exact || w.AdditionalInfo2.StartsWith(withDescription));
            }

            if (Guid.TryParse(search, out _))
            {
                return q => q.Where(w => w.RecId == search || w.ChargingSessionId == search
                                         || w.PaymentRecId == search || w.UserId == search);
            }

            return null;
        }

        /// <summary>
        /// Customers matching a search: email (prefix), phone (contains, so "98765" finds "+919876543210")
        /// or first/last name (prefix). Returns up to MaxSearchUsers + 1 ids so the caller can tell
        /// it was cut short. Same rules as the email log.
        /// </summary>
        private async Task<List<string>> FindUserIdsAsync(string search)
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
                users = users.Where(u => u.EMailID.StartsWith(search)
                                         || u.FirstName.StartsWith(search)
                                         || u.LastName.StartsWith(search));
            }

            return await users.Select(u => u.RecId).Take(MaxSearchUsers + 1).ToListAsync();
        }

        private static bool StartsWith(string value, string prefix) =>
            value != null && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>Read the way WalletLedger writes and reads them (ToString("F2") / decimal.TryParse)</summary>
        private static decimal ParseBalance(string value) =>
            decimal.TryParse(value, out var d) ? d : 0m;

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
