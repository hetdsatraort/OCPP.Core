using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Management.Models;
using OCPP.Core.Management.Services;
using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Controllers
{

    [Route("api/[controller]")]
    [ApiController]
    public class EmailNotificationController : ControllerBase
    {
        private readonly OCPPCoreContext _dbContext;
        private readonly ILogger<EmailNotificationController> _logger;
        private readonly IConfiguration _config;
        private readonly IEmailTemplateSevices _emailTemplateServices;
        private readonly IEmailNotificationServices _emailNotificationServices;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;

        public EmailNotificationController(
            OCPPCoreContext dbContext,
            ILogger<EmailNotificationController> logger,
            IConfiguration config,
            IEmailTemplateSevices emailTemplateServices,
            IEmailNotificationServices emailNotificationServices, 
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _dbContext = dbContext;
            _logger = logger;
            _config = config;
            _emailTemplateServices = emailTemplateServices;
            _emailNotificationServices = emailNotificationServices;
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
        }



        [HttpPost("sendemail")]
        public async Task<IActionResult> SendEmail([FromBody] EmailNotificationRequest request)
        {
            await _emailTemplateServices.SendEmailAsync(request.ToEmail, request.Subject, request.EmailContent);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Email sent successfully!"
            });
        }



        [HttpPost("signup-sendemail")]
        public async Task<IActionResult> SignUp([FromBody] SignUpEmailNotificationRequest request)
        {
            await _emailNotificationServices.SendSignUpConfirmationAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Signup confirmation email sent successfully."
            });
        }

        [HttpPost("forgot-password-sendemail")]
        public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordEmailNotificationRequest request)
        {
            await _emailNotificationServices.SendForgotPasswordAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Password reset email sent successfully."
            });
        }

        [HttpPost("login-alert-sendemail")]
        public async Task<IActionResult> LoginAlert([FromBody] LoginAlertEmailNotificationRequest request)
        {
            await _emailNotificationServices.SendLoginAlertAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Login alert email sent successfully."
            });
        }

        [HttpPost("charging-session-summary-sendemail")]
        public async Task<IActionResult> ChargingSessionSummary([FromBody] ChargingSessionSummaryEmailNotificationRequest request)
        {
            await _emailNotificationServices.SendChargingSessionSummaryAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Charging session summary email sent successfully."
            });
        }

        [HttpPost("wallet-recharge-sendemail")]
        public async Task<IActionResult> WalletRecharge([FromBody] WalletRechargeEmailNotificationRequest request)
        {
            await _emailNotificationServices.SendWalletRechargeConfirmationAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Wallet recharge email sent successfully."
            });
        }

        [HttpPost("payment-deducted-sendemail")]
        public async Task<IActionResult> PaymentDeducted([FromBody] PaymentDeductedEmailNotificationRequest request)
        {
            await _emailNotificationServices.SendPaymentDeductedAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Payment confirmation email sent successfully."
            });
        }

        [HttpPost("issue-created-sendemail")]
        public async Task<IActionResult> IssueCreated([FromBody] IssueTicketCreatedEmailNotificationRequest request)
        {
            await _emailNotificationServices.SendIssueTicketCreatedAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Issue ticket email sent successfully."
            });
        }

        [HttpPost("issue-assigned-sendemail")]
        public async Task<IActionResult> IssueAssigned([FromBody] IssueAssignedEmailNotificationRequest request)
        {
            await _emailNotificationServices.SendIssueAssignedAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Issue assigned email sent successfully."
            });
        }

        [HttpPost("issue-resolved-sendemail")]
        public async Task<IActionResult> IssueResolved([FromBody] IssueResolvedEmailNotificationRequest request)
        {
            await _emailNotificationServices.SendIssueResolvedAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Issue resolved email sent successfully."
            });
        }


        [HttpPost("notification-sendemail")]
        public async Task<IActionResult> NotificationEmail([FromBody] NotificationHyChargeRequest request)
        {
            await _emailNotificationServices.SendNotificationHyChargeAsync(request);

            return Ok(new EmailResponse
            {
                Success = true,
                Message = "Notification email sent successfully."
            });
        }


        [HttpPost("notification-sendsms")]
        public async Task<IActionResult> NotificationSMS([FromBody] NotificationHyChargeSMSRequest request)
        {
            var sent = await SendnotificationSms(request);

            return Ok(new EmailResponse
            {
                Success = sent,
                Message = sent ? "Notification SMS sent successfully." : "Failed to send notification SMS."
            });
        }


        [HttpPost("BulkCustomerNotification-sendemail")]
        public async Task<IActionResult> BulkCustomerNotification([FromBody] BulkNotificationHyChargeRequest request)
        {
            if (request == null) 
            {
                return BadRequest("Invalid notification request.");
            }

            // Get all active customers
            var customers = await _dbContext.Users.Where(u => u.Active == 1 && !string.IsNullOrEmpty(u.EMailID))
                .Select(u => new
                {
                    u.EMailID,
                    u.FirstName,
                    u.PhoneNumber
                }).ToListAsync();

            if (!customers.Any())
            {
                return NotFound(new EmailResponse
                {
                    Success = false,
                    Message = "No active customers with email addresses found."
                });
            }

            int successCount = 0;
            int failedCount = 0;

            foreach (var customer in customers)
            {
                try
                {
                    var notificationRequest = new NotificationHyChargeRequest
                    {
                        ToEmail = customer.EMailID,
                        CustomerName = customer.FirstName,
                        //Reason = request.Reason,
                        //SupportNumber = request.SupportNumber,
                        StartDate = request.StartDate,
                        EndDate = request.EndDate
                    };

                    await _emailNotificationServices.SendNotificationHyChargeAsync(notificationRequest);

                    successCount++;
                }
                catch (Exception ex)
                {
                    failedCount++;

                    // Log email sending failure
                    _logger.LogError(ex,
                        "Failed to send notification email to {Email}",
                        customer.EMailID);
                }
            }

            return Ok(new EmailResponse
            {
                Success = failedCount == 0,
                Message = $"Bulk notification completed. Total: {customers.Count}, " +
                          $"Sent: {successCount}, Failed: {failedCount}."
            });
        }



        [HttpPost("BulkCustomerNotification-SMS")]
        public async Task<IActionResult> BulkCustomerNotificationSMS([FromBody] BulkNotificationHyChargeRequest request)
        {
            if (request == null)
            {
                return BadRequest("Invalid notification request.");
            }

            // Get all active customers that have a phone number
            var activeUsers = await _dbContext.Users
                .Where(u => u.Active == 1 && u.PhoneNumber != null && u.PhoneNumber.Trim() != "")
                .Select(u => new
                {
                    u.FirstName,
                    u.PhoneNumber
                }).ToListAsync();

            // One SMS per phone number, even if several accounts share it
            var customers = activeUsers
                .GroupBy(u => u.PhoneNumber.Trim())
                .Select(g => new { PhoneNumber = g.Key, g.First().FirstName })
                .ToList();

            if (!customers.Any())
            {
                return NotFound(new EmailResponse
                {
                    Success = false,
                    Message = "No active customers with phone numbers found."
                });
            }

            int successCount = 0;
            int failedCount = 0;

            foreach (var customer in customers)
            {
                var notificationRequest = new NotificationHyChargeSMSRequest
                {
                    PhoneNumber = customer.PhoneNumber,
                    CustomerName = customer.FirstName,
                    Reason = request.Reason,
                    SupportNumber = request.SupportNumber,
                    StartDate = request.StartDate,
                    EndDate = request.EndDate
                };

                // SendnotificationSms logs its own errors and returns false on failure
                if (await SendnotificationSms(notificationRequest))
                {
                    successCount++;
                }
                else
                {
                    failedCount++;
                }
            }

            return Ok(new EmailResponse
            {
                Success = failedCount == 0,
                Message = $"Bulk notification completed. Total: {customers.Count}, " +
                          $"Sent: {successCount}, Failed: {failedCount}."
            });
        }




        /// <summary>
        /// Sends the maintenance SMS. Returns true only if the SMS gateway accepted the request.
        /// </summary>
        private async Task<bool> SendnotificationSms(NotificationHyChargeSMSRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.PhoneNumber))
            {
                _logger.LogWarning("Skipping HyCharge maintenance SMS: no phone number");
                return false;
            }

            try
            {
                // Get SMS API configuration
                var apiUrl = _configuration["SMSAPIDetails:SMSAPIURL"];
                var apiKey = _configuration["SMSAPIDetails:SMSAPIKey"];
                var apiToken = _configuration["SMSAPIDetails:SMSAPIToken"];
                var clientId = _configuration["SMSAPIDetails:SMSAPIClientId"];
                var senderId = _configuration["SMSAPIDetails:SMSSenderId"];

                // Determine template and message based on purpose
                string templateId;
                string message;

                 
                // Password Reset Template
                templateId = "1777179628229403325";
                message = $"Dear Customer, HyCharge AC & DC EV charging stations may be intermittently unavailable due to {request.Reason} from {request.StartDate} to {request.EndDate}. Please check charger availability on the HyCharge app before visiting. For assistance, please contact the site attendant via {request.SupportNumber}. We regret the inconvenience and appreciate your understanding.";
               

                // Extract country code from phone number if present, otherwise default to +91
                string countryCode = "+91";
                string mobile = request.PhoneNumber.Trim();


                // Prepare request body
                var requestBody = new
                {
                    countryCode = countryCode,
                    mobile = mobile,
                    senderId = senderId,
                    message = message,
                    apiKey = apiKey,
                    clientId = clientId,
                    templateId = templateId
                };

                // Create HTTP client
                var httpClient = _httpClientFactory.CreateClient();
                httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Replace("Bearer ", ""));
                httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                // Serialize request body
                var options = new JsonSerializerOptions
                {
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };

                var jsonContent = JsonSerializer.Serialize(requestBody, options);

                var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

                _logger.LogInformation("Sending HyCharge maintenance SMS to {Mobile}", countryCode + mobile);

                // Send POST request
                var response = await httpClient.PostAsync(apiUrl, content);
                var responseContent = await response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("HyCharge maintenance SMS sent successfully to {Mobile}. Response: {Response}",
                        countryCode + mobile,
                        responseContent);
                    return true;
                }

                _logger.LogError("Failed to send maintenance SMS to {Mobile}. Status: {StatusCode}, Response: {Response}",
                    countryCode + mobile,
                    response.StatusCode,
                    responseContent);
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending HyCharge maintenance SMS to {Mobile}", request.PhoneNumber);
                return false;
            }
        }


    }
}
