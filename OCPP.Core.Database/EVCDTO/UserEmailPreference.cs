using System;

namespace OCPP.Core.Database.EVCDTO
{
    /// <summary>
    /// One customer's choice for one kind of email (charging receipts, wallet top-ups, ...).
    /// Sparse: a row exists only once the customer has changed that setting, and no row means
    /// the email is on. So the table stays small however many customers there are, and a lookup is a
    /// primary-key seek on (UserId, Category).
    /// Only emails are affected: in-app tray notifications are always recorded.
    /// </summary>
    public class UserEmailPreference
    {
        /// <summary>FK → Users.RecId</summary>
        public string UserId { get; set; }

        /// <summary>See EmailPreferenceCategories in OCPP.Core.Management (e.g. ChargingReceipts)</summary>
        public string Category { get; set; }

        public bool Enabled { get; set; }

        public DateTime UpdatedOn { get; set; }
    }
}
