namespace OCPP.Core.Management.Models
{
    public class EmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string EmailContent { get; set; } = string.Empty;
    }

    public class SignUpEmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
          public string CustomerName { get; set; } = string.Empty;

        /// <summary>Optional link for the email's button; a default app link is used when empty.</summary>
        public string CtaUrl { get; set; } = string.Empty;
    }


    public class ForgotPasswordEmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string ResetLink { get; set; } = string.Empty;
        public int ExpiryTime { get; set; }
    }

    public class LoginAlertEmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string DateTime { get; set; } = string.Empty;
    }

    public class ChargingSessionSummaryEmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string StationName { get; set; } = string.Empty;
        public string Date { get; set; } = string.Empty;
        public string StartTime { get; set; } = string.Empty;
        public string EndTime { get; set; } = string.Empty;
        public decimal Energy { get; set; }
        public string Duration { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public decimal Balance { get; set; }
        /// <summary>Optional link for the email's button; a default app link is used when empty.</summary>
        public string CtaUrl { get; set; } = string.Empty;
    }

    public class WalletRechargeEmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public string TransactionID { get; set; } = string.Empty;
        public decimal Balance { get; set; }
        /// <summary>Optional link for the email's button; a default app link is used when empty.</summary>
        public string CtaUrl { get; set; } = string.Empty;
    }


    public class PaymentDeductedEmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string StationName { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public string TransactionID { get; set; } = string.Empty;
        public decimal Balance { get; set; }
    }


    public class IssueTicketCreatedEmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string TicketID { get; set; } = string.Empty;
        /// <summary>Optional link for the email's button; a default app link is used when empty.</summary>
        public string CtaUrl { get; set; } = string.Empty;
    }


    public class IssueAssignedEmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string TicketID { get; set; } = string.Empty;
    }


    public class IssueResolvedEmailNotificationRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string TicketID { get; set; } = string.Empty;
        public string AdminRemark { get; set; } = string.Empty;
        /// <summary>Optional link for the email's button; a default app link is used when empty.</summary>
        public string CtaUrl { get; set; } = string.Empty;
    }

    public class EmailResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
    }


    public class  NotificationHyChargeRequest
    {
        public string ToEmail { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        //public string Reason { get; set; } = string.Empty;
        //public string SupportNumber { get; set; } = string.Empty;
        public string StartDate { get; set; } = string.Empty;
        public string EndDate { get; set; } = string.Empty;
       
    }

    public class  NotificationHyChargeSMSRequest
    {
        public string PhoneNumber { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string SupportNumber { get; set; } = string.Empty;
        public string StartDate { get; set; } = string.Empty;
        public string EndDate { get; set; } = string.Empty;
       
    }

    public class BulkNotificationHyChargeRequest
    {
        //public string ToEmail { get; set; } = string.Empty;
        //public string CustomerName { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string SupportNumber { get; set; } = string.Empty;
        public string StartDate { get; set; } = string.Empty;
        public string EndDate { get; set; } = string.Empty;

        // TEMP (SMS only): numbers already attempted in an earlier, stopped run. They are not sent again.
        // Any format is accepted ("9876543210", "+919876543210", ...); matched on the 10-digit mobile number.
        public System.Collections.Generic.List<string> ExcludePhoneNumbers { get; set; } = new System.Collections.Generic.List<string>();

        // TEMP (SMS only): how many SMS to send at the same time, 1-10. Default 1 (one after another).
        public int Parallelism { get; set; } = 1;

        // TEMP (SMS only): true = work out who would get the SMS and report the counts, but send nothing.
        public bool DryRun { get; set; }

    }


}
