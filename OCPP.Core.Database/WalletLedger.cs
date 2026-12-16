using Microsoft.EntityFrameworkCore;
using OCPP.Core.Database.EVCDTO;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OCPP.Core.Database
{
    /// <summary>
    /// The one way to change a wallet balance.
    ///
    /// A balance is "CurrentCreditBalance of the user's newest active WalletTransactionLog", so every write
    /// is read-then-append. Without serialising those per user, two writers (a top-up and a session debit,
    /// or a background billing run using balances it loaded minutes earlier) read the same balance and one
    /// of the two amounts silently disappears. PostAsync takes a row lock on the user, reads the balance
    /// fresh under it, appends the entry, updates Users.CreditBalance and saves — all in one transaction.
    /// </summary>
    public static class WalletLedger
    {
        /// <summary>
        /// Locks the user's wallet until the current transaction ends (no-op UPDATE = row lock on SQL Server,
        /// write lock on SQLite). Concurrent wallet writes for the same user wait here.
        /// </summary>
        public static async Task LockUserAsync(OCPPCoreContext db, string userId, CancellationToken ct = default)
        {
            if (db.Database.CurrentTransaction == null)
                throw new InvalidOperationException("WalletLedger.LockUserAsync must be called inside a database transaction.");

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Users SET UpdatedOn = UpdatedOn WHERE RecId = {userId}", ct);
        }

        /// <summary>Current balance, read from the database (never from tracked/cached entities).</summary>
        public static async Task<decimal> GetBalanceAsync(OCPPCoreContext db, string userId, CancellationToken ct = default)
        {
            var latest = await db.WalletTransactionLogs
                .AsNoTracking()
                .Where(w => w.UserId == userId && w.Active == 1)
                .OrderByDescending(w => w.CreatedOn)
                .Select(w => w.CurrentCreditBalance)
                .FirstOrDefaultAsync(ct);

            return decimal.TryParse(latest, out var balance) ? balance : 0m;
        }

        /// <summary>Synchronous <see cref="GetBalanceAsync"/>, for the OCPP server's synchronous message handlers.</summary>
        public static decimal GetBalance(OCPPCoreContext db, string userId)
        {
            var latest = db.WalletTransactionLogs
                .AsNoTracking()
                .Where(w => w.UserId == userId && w.Active == 1)
                .OrderByDescending(w => w.CreatedOn)
                .Select(w => w.CurrentCreditBalance)
                .FirstOrDefault();

            return decimal.TryParse(latest, out var balance) ? balance : 0m;
        }

        /// <summary>
        /// Appends a wallet entry against the user's current balance and saves it — together with every other
        /// pending change in <paramref name="db"/> (e.g. the session being closed), atomically.
        /// </summary>
        /// <param name="amount">Signed change: positive = credit/refund, negative = debit. Zero is allowed (audit rows).</param>
        /// <param name="entry">TransactionType, references and AdditionalInfo* set by the caller. RecId, UserId,
        /// balances, Active and timestamps are filled here.</param>
        /// <remarks>
        /// Uses the caller's transaction when one is open (e.g. to lock and re-check something first), otherwise
        /// its own. On failure the entry is detached and the user's balance change undone in memory, and the
        /// exception is rethrown: the caller must undo its own pending changes (e.g. reload the session) so a
        /// later SaveChanges can't persist them without the matching wallet entry.
        /// </remarks>
        public static async Task<WalletTransactionLog> PostAsync(
            OCPPCoreContext db, string userId, decimal amount, WalletTransactionLog entry, CancellationToken ct = default)
        {
            var ownTransaction = db.Database.CurrentTransaction == null
                ? await db.Database.BeginTransactionAsync(ct)
                : null;

            Users user = null;
            string userBalanceBefore = null;
            DateTime userUpdatedBefore = default;

            try
            {
                await LockUserAsync(db, userId, ct);

                decimal previous = await GetBalanceAsync(db, userId, ct);
                decimal current = previous + amount;
                var now = DateTime.UtcNow;

                if (string.IsNullOrEmpty(entry.RecId))
                    entry.RecId = Guid.NewGuid().ToString();
                entry.UserId = userId;
                entry.PreviousCreditBalance = previous.ToString("F2");
                entry.CurrentCreditBalance = current.ToString("F2");
                entry.Active = 1;
                entry.CreatedOn = now;
                entry.UpdatedOn = now;
                db.WalletTransactionLogs.Add(entry);

                user = await db.Users.FirstOrDefaultAsync(u => u.RecId == userId, ct);
                if (user != null)
                {
                    userBalanceBefore = user.CreditBalance;
                    userUpdatedBefore = user.UpdatedOn;
                    user.CreditBalance = current.ToString("F2");
                    user.UpdatedOn = now;
                }

                await db.SaveChangesAsync(ct);

                if (ownTransaction != null)
                    await ownTransaction.CommitAsync(ct);

                return entry;
            }
            catch
            {
                if (db.Entry(entry).State != EntityState.Detached)
                    db.Entry(entry).State = EntityState.Detached;
                if (user != null)
                {
                    user.CreditBalance = userBalanceBefore;
                    user.UpdatedOn = userUpdatedBefore;
                }
                throw;
            }
            finally
            {
                // Disposing without commit rolls back
                if (ownTransaction != null)
                    await ownTransaction.DisposeAsync();
            }
        }

        /// <summary>Amount of an entry: positive for credits, negative for debits.</summary>
        public static decimal AmountOf(WalletTransactionLog entry) =>
            (decimal.TryParse(entry.CurrentCreditBalance, out var cur) ? cur : 0m) -
            (decimal.TryParse(entry.PreviousCreditBalance, out var prev) ? prev : 0m);
    }
}
