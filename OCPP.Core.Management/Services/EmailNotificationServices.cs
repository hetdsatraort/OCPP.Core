using Microsoft.AspNetCore.Identity.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Management.Models;
using System;
using System.IO;
using System.Threading.Tasks;
using static OCPP.Core.Management.Services.EmailNotificationServices;

namespace OCPP.Core.Management.Services
{


    public interface IEmailNotificationServices
    {

        Task SendSignUpConfirmationAsync(SignUpEmailNotificationRequest request);
        Task SendForgotPasswordAsync(ForgotPasswordEmailNotificationRequest request);
        Task SendLoginAlertAsync(LoginAlertEmailNotificationRequest request);
        Task SendChargingSessionSummaryAsync(ChargingSessionSummaryEmailNotificationRequest request);
        Task SendWalletRechargeConfirmationAsync(WalletRechargeEmailNotificationRequest request);
        Task SendPaymentDeductedAsync(PaymentDeductedEmailNotificationRequest request);
        Task SendIssueTicketCreatedAsync(IssueTicketCreatedEmailNotificationRequest request);
        Task SendIssueAssignedAsync(IssueAssignedEmailNotificationRequest request);
        Task SendIssueResolvedAsync(IssueResolvedEmailNotificationRequest request);
        Task SendNotificationHyChargeAsync(NotificationHyChargeRequest request);
        Task<(string Subject, string HtmlBody)> BuildNotificationHyChargeAsync(NotificationHyChargeRequest request);

    }


    public class EmailNotificationServices : IEmailNotificationServices
    {
        private readonly OCPPCoreContext _dbContext;
        private readonly IConfiguration _configuration;
        private readonly ILogger<EmailNotificationServices> _logger;
        private readonly IEmailTemplateSevices _emailTemplateServices;

        public EmailNotificationServices(OCPPCoreContext dbContext, IConfiguration configuration, ILogger<EmailNotificationServices> logger, IEmailTemplateSevices emailTemplateServices)
        {
            _dbContext = dbContext;
            _configuration = configuration;
            _logger = logger;
            _emailTemplateServices = emailTemplateServices;
        }



        public async Task SendSignUpConfirmationAsync(SignUpEmailNotificationRequest request)
        {
            // Send welcome email template
            var mailsubject = "Welcome to HyCharge ⚡";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "Sign_Up_Confirmation.html");
            var emailcontant = await File.ReadAllTextAsync(templatePath);
            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            //emailcontant = emailcontant.Replace("\"", "\\\"");
            //await _emailTemplateSevices.CallEmailServiceTemplate(user.EMailID, mailsubject, emailcontant);


            emailcontant = ApplyCta(emailcontant, request.CtaUrl, "/admin/user/dashboard");

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);
        }

        public async Task SendForgotPasswordAsync(ForgotPasswordEmailNotificationRequest request)
        {
            var mailsubject = "Reset your HyCharge password";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "Forgot_Password.html");

            var emailcontant = await File.ReadAllTextAsync(templatePath);
            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            emailcontant = emailcontant.Replace("{{ResetLink}}", System.Net.WebUtility.HtmlEncode(request.ResetLink));
            emailcontant = emailcontant.Replace("{{ExpiryTime}}", request.ExpiryTime.ToString());

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);
        }


        public async Task SendLoginAlertAsync(LoginAlertEmailNotificationRequest request)
        {
            var mailsubject = "New login to your HyCharge account";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "Login_Alert.html");
            var emailcontant = await File.ReadAllTextAsync(templatePath);

            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            emailcontant = emailcontant.Replace("{{DateTime}}", System.Net.WebUtility.HtmlEncode(request.DateTime));

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);
        }


        public async Task SendChargingSessionSummaryAsync(ChargingSessionSummaryEmailNotificationRequest request)
        {
            var mailsubject = "Your charging session summary ⚡";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "Charging_Session_Summary.html");
            var emailcontant = await File.ReadAllTextAsync(templatePath);

            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            emailcontant = emailcontant.Replace("{{StationName}}", System.Net.WebUtility.HtmlEncode(request.StationName));
            emailcontant = emailcontant.Replace("{{Date}}", System.Net.WebUtility.HtmlEncode(request.Date));
            emailcontant = emailcontant.Replace("{{StartTime}}", System.Net.WebUtility.HtmlEncode(request.StartTime));
            emailcontant = emailcontant.Replace("{{EndTime}}", System.Net.WebUtility.HtmlEncode(request.EndTime));
            emailcontant = emailcontant.Replace("{{Energy}}", request.Energy.ToString("0.##"));
            emailcontant = emailcontant.Replace("{{Duration}}", System.Net.WebUtility.HtmlEncode(request.Duration));
            emailcontant = emailcontant.Replace("{{Amount}}", request.Amount.ToString("0.00"));
            emailcontant = emailcontant.Replace("{{Balance}}", request.Balance.ToString("0.00"));

            emailcontant = ApplyCta(emailcontant, request.CtaUrl, "/admin/user/charging-sessions");

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);
        }


        public async Task SendWalletRechargeConfirmationAsync(WalletRechargeEmailNotificationRequest request)
        {
            var mailsubject = "Your wallet has been recharged successfully";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "Wallet_Recharge_Confirmation.html");
            var emailcontant = await File.ReadAllTextAsync(templatePath);

            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            emailcontant = emailcontant.Replace("{{Amount}}", request.Amount.ToString("0.00"));
            emailcontant = emailcontant.Replace("{{TransactionID}}", System.Net.WebUtility.HtmlEncode(request.TransactionID));
            emailcontant = emailcontant.Replace("{{Balance}}", request.Balance.ToString("0.00"));

            emailcontant = ApplyCta(emailcontant, request.CtaUrl, "/admin/user/wallet");

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);
        }

        public async Task SendPaymentDeductedAsync(PaymentDeductedEmailNotificationRequest request)
        {
            var mailsubject = "Payment confirmation for your charging session";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "Payment_Deducted(Charging Session).html");
            var emailcontant = await File.ReadAllTextAsync(templatePath);

            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            emailcontant = emailcontant.Replace("{{StationName}}", System.Net.WebUtility.HtmlEncode(request.StationName));
            emailcontant = emailcontant.Replace("{{Amount}}", request.Amount.ToString("0.00"));
            emailcontant = emailcontant.Replace("{{TransactionID}}", System.Net.WebUtility.HtmlEncode(request.TransactionID));
            emailcontant = emailcontant.Replace("{{Balance}}", request.Balance.ToString("0.00"));

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);
        }



        public async Task SendIssueTicketCreatedAsync(IssueTicketCreatedEmailNotificationRequest request)
        {
            var mailsubject = $"We've received your issue – Ticket {request.TicketID}";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "Issue_Ticket_Created.html");
            var emailcontant = await File.ReadAllTextAsync(templatePath);

            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            emailcontant = emailcontant.Replace("{{TicketID}}", System.Net.WebUtility.HtmlEncode(request.TicketID));

            emailcontant = ApplyCta(emailcontant, request.CtaUrl, "/admin/user/report-issue");

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);
        }


        public async Task SendIssueAssignedAsync(IssueAssignedEmailNotificationRequest request)
        {
            var mailsubject = $"Your issue is being reviewed – Ticket {request.TicketID}";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "Issue_Assigned.html");
            var emailcontant = await File.ReadAllTextAsync(templatePath);

            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            emailcontant = emailcontant.Replace("{{TicketID}}", System.Net.WebUtility.HtmlEncode(request.TicketID));

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);
        }

        public async Task SendIssueResolvedAsync(IssueResolvedEmailNotificationRequest request)
        {
            var mailsubject = $"Your issue has been resolved – Ticket {request.TicketID}";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "Issue_Resolved.html");
            var emailcontant = await File.ReadAllTextAsync(templatePath);

            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            emailcontant = emailcontant.Replace("{{TicketID}}", System.Net.WebUtility.HtmlEncode(request.TicketID));
            emailcontant = emailcontant.Replace("{{AdminRemark}}", System.Net.WebUtility.HtmlEncode(request.AdminRemark));

            emailcontant = ApplyCta(emailcontant, request.CtaUrl, "/admin/user/report-issue");

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);

        }


        /// <summary>
        /// Fills the {{CtaUrl}} button link: the caller's link, or the app page given as the default
        /// (Notifications:AppBaseUrl + path) for calls that don't pass one (e.g. the admin test endpoints).
        /// </summary>
        private string ApplyCta(string html, string ctaUrl, string defaultPath)
        {
            var url = string.IsNullOrWhiteSpace(ctaUrl)
                ? Notifications.NotificationLinks.AppUrl(_configuration, defaultPath)
                : ctaUrl;
            return ApplyPreferencesLink(html.Replace("{{CtaUrl}}", System.Net.WebUtility.HtmlEncode(url)));
        }

        /// <summary>
        /// Fills the footer's "Manage email preferences" link ({{PreferencesUrl}}): the notifications
        /// page in the app, opened on the email settings.
        /// </summary>
        private string ApplyPreferencesLink(string html)
        {
            var url = Notifications.NotificationLinks.AppUrl(_configuration, "/admin/user/notifications",
                new System.Collections.Generic.Dictionary<string, string> { ["prefs"] = "email" });
            return html.Replace("{{PreferencesUrl}}", System.Net.WebUtility.HtmlEncode(url));
        }


        public async Task SendNotificationHyChargeAsync(NotificationHyChargeRequest request)
        {
            var (mailsubject, emailcontant) = await BuildNotificationHyChargeAsync(request);

            await _emailTemplateServices.SendEmailAsync(request.ToEmail, mailsubject, emailcontant);
        }

        /// <summary>
        /// Renders the HyCharge service-update email without sending it (used by the bulk job,
        /// which sends over its own shared SMTP connection).
        /// </summary>
        public async Task<(string Subject, string HtmlBody)> BuildNotificationHyChargeAsync(NotificationHyChargeRequest request)
        {
            //var mailsubject = "HyCharge Service Update: Temporary Charger Availability Disruption";
            var mailsubject = "HyCharge Service Update | Scheduled Software Upgrades";
            var templatePath = Path.Combine(AppContext.BaseDirectory, "EmailTemplate", "NotificationHyCharge.html");
            var emailcontant = await File.ReadAllTextAsync(templatePath);
            //emailcontant = emailcontant.Replace("{{Reason}}", System.Net.WebUtility.HtmlEncode(request.Reason));
            emailcontant = emailcontant.Replace("{{CustomerName}}", System.Net.WebUtility.HtmlEncode(request.CustomerName));
            //emailcontant = emailcontant.Replace("{{SupportNumber}}", System.Net.WebUtility.HtmlEncode(request.SupportNumber));
            emailcontant = emailcontant.Replace("{{StartDate}}", System.Net.WebUtility.HtmlEncode(request.StartDate));
            emailcontant = emailcontant.Replace("{{EndDate}}", System.Net.WebUtility.HtmlEncode(request.EndDate));
            emailcontant = ApplyPreferencesLink(emailcontant);

            return (mailsubject, emailcontant);
        }

    }
}
