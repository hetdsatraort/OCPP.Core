using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using OCPP.Core.Management.Controllers;
using System;
using System.Net.Http;
using System.Net.Mail;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using MimeKit;
using MailKit.Security;
using SmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace OCPP.Core.Management.Services
{
    public interface IEmailTemplateSevices
    {

        Task SendEmailAsync(string toEmail, string subject, string htmlBody);
    }


    public class EmailTemplateSevices : IEmailTemplateSevices
    {
        private readonly OCPPCoreContext _dbContext;
        private readonly IConfiguration _configuration;
        private readonly ILogger<EmailTemplateSevices> _logger;

        public EmailTemplateSevices(OCPPCoreContext dbContext, IConfiguration configuration, ILogger<EmailTemplateSevices> logger)
        {
            _dbContext = dbContext;
            _configuration = configuration;
            _logger = logger;

        }







        public async Task SendEmailAsync(string toEmail, string subject, string htmlBody)
        {
            try
            {
                var senderEmail = _configuration["SmtpSettings:SenderEmail"]!;
                var password = _configuration["SmtpSettings:Password"]!;
                var host = _configuration["SmtpSettings:Host"]!;
                var port = int.Parse(_configuration["SmtpSettings:Port"]!);

                var message = BuildMessage(senderEmail, toEmail, subject, htmlBody);

                using var smtp = new SmtpClient();

                //await smtp.ConnectAsync(host, port, SecureSocketOptions.SslOnConnect); // gmail requires SSL
                await smtp.ConnectAsync(host, port, SecureSocketOptions.StartTls); // use StartTLS for other SMTP servers
                await smtp.AuthenticateAsync(senderEmail, password);
                //await smtp.SendAsync(message);
                var response = await smtp.SendAsync(message);

                Console.WriteLine($"SMTP response: {response}");
                _logger.LogInformation($"SMTP response: {response}");

                await smtp.DisconnectAsync(true);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error sending email: {ex.Message}");
                throw;
            }

        }

        internal static MimeMessage BuildMessage(string senderEmail, string toEmail, string subject, string htmlBody)
        {
            var message = new MimeMessage();

            message.From.Add(new MailboxAddress("HyCharge", senderEmail));
            message.To.Add(MailboxAddress.Parse(toEmail));
            message.Subject = subject;

            message.Body = new BodyBuilder
            {
                HtmlBody = htmlBody
            }.ToMessageBody();

            return message;
        }


    }


    /// <summary>
    /// Sends many emails over one SMTP connection (connect + authenticate once instead of per email).
    /// If a send fails the connection is dropped and re-opened for the next message. A message the
    /// server may have accepted is never retried, so nobody can get the same email twice.
    /// </summary>
    public sealed class SmtpBulkSender : IAsyncDisposable
    {
        private readonly ILogger _logger;
        private readonly string _senderEmail;
        private readonly string _password;
        private readonly string _host;
        private readonly int _port;
        private SmtpClient _smtp;

        public SmtpBulkSender(IConfiguration configuration, ILogger logger)
        {
            _logger = logger;
            _senderEmail = configuration["SmtpSettings:SenderEmail"]!;
            _password = configuration["SmtpSettings:Password"]!;
            _host = configuration["SmtpSettings:Host"]!;
            _port = int.Parse(configuration["SmtpSettings:Port"]!);
        }

        public async Task SendAsync(string toEmail, string subject, string htmlBody, System.Threading.CancellationToken cancellationToken)
        {
            var message = EmailTemplateSevices.BuildMessage(_senderEmail, toEmail, subject, htmlBody);

            try
            {
                await EnsureConnectedAsync(cancellationToken);

                var response = await _smtp.SendAsync(message, cancellationToken);
                _logger.LogInformation("Bulk email sent to {Email}. SMTP response: {Response}", toEmail, response);
            }
            catch
            {
                // Connection may be in an unknown state; open a fresh one for the next recipient
                await ResetAsync();
                throw;
            }
        }

        /// <summary>
        /// Sends ONE message to several people as blind copies. Recipients are passed only in the SMTP
        /// envelope (RCPT TO), never in a header, so nobody can see who else got it - there is no Bcc
        /// header to leak. The visible To: is HyCharge's own address; because it is not in the envelope,
        /// HyCharge's mailbox does not receive copies. Counts as one message toward Office 365's
        /// 30-messages-per-minute limit (and one recipient each toward the 10,000-per-day limit).
        /// If the server refuses one address the whole message is not sent and an SmtpCommandException
        /// (ErrorCode RecipientNotAccepted, Mailbox = that address) is thrown.
        /// </summary>
        public async Task SendBccBatchAsync(System.Collections.Generic.IReadOnlyCollection<string> bccEmails, string subject, string htmlBody, System.Threading.CancellationToken cancellationToken)
        {
            var from = new MailboxAddress("HyCharge", _senderEmail);

            var message = new MimeMessage();
            message.From.Add(from);
            message.To.Add(new MailboxAddress("HyCharge", _senderEmail));
            message.Subject = subject;
            message.Body = new BodyBuilder { HtmlBody = htmlBody }.ToMessageBody();

            var envelopeRecipients = new System.Collections.Generic.List<MailboxAddress>();
            foreach (var email in bccEmails)
            {
                envelopeRecipients.Add(MailboxAddress.Parse(email));
            }

            try
            {
                await EnsureConnectedAsync(cancellationToken);

                var response = await _smtp.SendAsync(message, from, envelopeRecipients, cancellationToken);
                _logger.LogInformation("Bulk email (BCC batch of {Count}) sent to {Emails}. SMTP response: {Response}",
                    envelopeRecipients.Count, string.Join(", ", bccEmails), response);
            }
            catch
            {
                await ResetAsync();
                throw;
            }
        }

        private async Task EnsureConnectedAsync(System.Threading.CancellationToken cancellationToken)
        {
            if (_smtp == null || !_smtp.IsConnected || !_smtp.IsAuthenticated)
            {
                await ResetAsync();
                _smtp = new SmtpClient();
                await _smtp.ConnectAsync(_host, _port, SecureSocketOptions.StartTls, cancellationToken);
                await _smtp.AuthenticateAsync(_senderEmail, _password, cancellationToken);
            }
        }

        private async Task ResetAsync()
        {
            if (_smtp == null)
            {
                return;
            }

            try
            {
                if (_smtp.IsConnected)
                {
                    await _smtp.DisconnectAsync(true);
                }
            }
            catch
            {
                // ignore: we are discarding this connection anyway
            }

            _smtp.Dispose();
            _smtp = null;
        }

        public async ValueTask DisposeAsync()
        {
            await ResetAsync();
        }
    }

}
