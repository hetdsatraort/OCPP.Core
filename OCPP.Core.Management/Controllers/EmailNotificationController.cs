using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using OCPP.Core.Management.Models;
using OCPP.Core.Management.Services;
using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Controllers
{

    // Every endpoint here sends email/SMS to customers, so only admins may call them.
    [Authorize(Roles = "Administrator,Admin")]
    [Route("api/[controller]")]
    [ApiController]
    public class EmailNotificationController : ControllerBase
    {
        private readonly ILogger<EmailNotificationController> _logger;
        private readonly IEmailTemplateSevices _emailTemplateServices;
        private readonly IEmailNotificationServices _emailNotificationServices;
        private readonly IMaintenanceSmsService _maintenanceSmsService;
        private readonly BulkNotificationQueue _bulkNotificationQueue;

        public EmailNotificationController(
            ILogger<EmailNotificationController> logger,
            IEmailTemplateSevices emailTemplateServices,
            IEmailNotificationServices emailNotificationServices,
            IMaintenanceSmsService maintenanceSmsService,
            BulkNotificationQueue bulkNotificationQueue)
        {
            _logger = logger;
            _emailTemplateServices = emailTemplateServices;
            _emailNotificationServices = emailNotificationServices;
            _maintenanceSmsService = maintenanceSmsService;
            _bulkNotificationQueue = bulkNotificationQueue;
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
            if (request == null)
            {
                return BadRequest("Invalid notification request.");
            }

            var result = await _maintenanceSmsService.SendAsync(request);

            return Ok(new EmailResponse
            {
                Success = result == SmsSendResult.Sent,
                Message = result switch
                {
                    SmsSendResult.Sent => "Notification SMS sent successfully.",
                    SmsSendResult.InvalidNumber => "Not sent: the phone number is not a valid Indian mobile number.",
                    _ => "Failed to send notification SMS."
                }
            });
        }


        /// <summary>
        /// Queues the service-update email to every active customer and returns immediately (202).
        /// Poll GET BulkCustomerNotification/jobs/{jobId} for progress.
        /// Returns 409 if an email bulk send is already queued or running.
        /// </summary>
        [HttpPost("BulkCustomerNotification-sendemail")]
        public IActionResult BulkCustomerNotification([FromBody] BulkNotificationHyChargeRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.StartDate) || string.IsNullOrWhiteSpace(request.EndDate))
            {
                return BadRequest(new BulkNotificationResponse
                {
                    Success = false,
                    Message = "StartDate and EndDate are required."
                });
            }

            return QueueBulkJob(BulkNotificationType.Email, request);
        }


        /// <summary>
        /// Queues the maintenance SMS to every active customer with a valid mobile number and returns
        /// immediately (202). Poll GET BulkCustomerNotification/jobs/{jobId} for progress.
        /// Returns 409 if an SMS bulk send is already queued or running.
        /// </summary>
        [HttpPost("BulkCustomerNotification-SMS")]
        public IActionResult BulkCustomerNotificationSMS([FromBody] BulkNotificationHyChargeRequest request)
        {
            if (request == null
                || string.IsNullOrWhiteSpace(request.Reason)
                || string.IsNullOrWhiteSpace(request.SupportNumber)
                || string.IsNullOrWhiteSpace(request.StartDate)
                || string.IsNullOrWhiteSpace(request.EndDate))
            {
                return BadRequest(new BulkNotificationResponse
                {
                    Success = false,
                    Message = "Reason, SupportNumber, StartDate and EndDate are required."
                });
            }

            return QueueBulkJob(BulkNotificationType.Sms, request);
        }


        /// <summary>Recent bulk notification jobs (newest first), including any in progress.</summary>
        [HttpGet("BulkCustomerNotification/jobs")]
        public IActionResult BulkNotificationJobs()
        {
            return Ok(_bulkNotificationQueue.Recent().Select(j => j.ToStatus()).ToList());
        }


        /// <summary>Progress of one bulk notification job.</summary>
        [HttpGet("BulkCustomerNotification/jobs/{jobId:guid}")]
        public IActionResult BulkNotificationJob(Guid jobId)
        {
            var job = _bulkNotificationQueue.Get(jobId);
            if (job == null)
            {
                return NotFound(new BulkNotificationResponse
                {
                    Success = false,
                    Message = "Job not found. Job history is kept in memory and is cleared when the API restarts."
                });
            }

            return Ok(job.ToStatus());
        }


        /// <summary>
        /// Stops a queued or running bulk job. Messages already sent cannot be recalled; the rest are not sent.
        /// </summary>
        [HttpPost("BulkCustomerNotification/jobs/{jobId:guid}/cancel")]
        public IActionResult CancelBulkNotificationJob(Guid jobId)
        {
            var job = _bulkNotificationQueue.Get(jobId);
            if (job == null)
            {
                return NotFound(new BulkNotificationResponse
                {
                    Success = false,
                    Message = "Job not found."
                });
            }

            if (!job.RequestCancel())
            {
                return Conflict(new BulkNotificationResponse
                {
                    Success = false,
                    Message = "The job has already finished.",
                    Job = job.ToStatus()
                });
            }

            _logger.LogWarning("Bulk {Type} notification job {JobId} cancelled by {User}", job.Type, job.Id, CurrentUserName());

            return Ok(new BulkNotificationResponse
            {
                Success = true,
                Message = "Cancellation requested. Messages already sent cannot be recalled; the rest will not be sent.",
                Job = job.ToStatus()
            });
        }


        private IActionResult QueueBulkJob(BulkNotificationType type, BulkNotificationHyChargeRequest request)
        {
            var requestedBy = CurrentUserName();

            if (!_bulkNotificationQueue.TryEnqueue(type, request, requestedBy, out var job))
            {
                return Conflict(new BulkNotificationResponse
                {
                    Success = false,
                    Message = $"A bulk {type} notification is already {job.State.ToString().ToLowerInvariant()}. " +
                              "Wait for it to finish or cancel it before starting another.",
                    Job = job.ToStatus()
                });
            }

            _logger.LogWarning("Bulk {Type} notification job {JobId} queued by {User}", type, job.Id, requestedBy);

            return Accepted(new BulkNotificationResponse
            {
                Success = true,
                Message = $"Bulk {type} notification queued. Check progress at api/EmailNotification/BulkCustomerNotification/jobs/{job.Id}.",
                Job = job.ToStatus()
            });
        }


        private string CurrentUserName()
        {
            return User.FindFirst(ClaimTypes.Email)?.Value
                ?? User.Identity?.Name
                ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? "unknown";
        }


    }
}
