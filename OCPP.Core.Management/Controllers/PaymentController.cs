using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using OCPP.Core.Management.Models.Payment;
using OCPP.Core.Management.Services.Notifications;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class PaymentController : ControllerBase
    {
        private readonly ILogger<PaymentController> _logger;
        private readonly IConfiguration _config;
        private readonly OCPPCoreContext _dbContext;
        private readonly string _paymentGatewayUrl;
        private readonly INotificationService _notifications;

        public PaymentController(
            ILogger<PaymentController> logger,
            IConfiguration config,
            OCPPCoreContext dbContext,
            INotificationService notifications)
        {
            _logger = logger;
            _config = config;
            _dbContext = dbContext;
            _notifications = notifications;
            _paymentGatewayUrl = _config.GetValue<string>("PaymentGatewayUrl");

            if (string.IsNullOrEmpty(_paymentGatewayUrl))
            {
                _logger.LogWarning("PaymentGatewayUrl is not configured in appsettings.json");
            }
        }

        /// <summary>
        /// Get Razorpay Key ID for frontend integration
        /// </summary>
        [HttpGet("razorpay-key")]
        [AllowAnonymous]
        public async Task<IActionResult> GetRazorpayKey()
        {
            try
            {
                if (string.IsNullOrEmpty(_paymentGatewayUrl))
                {
                    return StatusCode(500, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway URL not configured"
                    });
                }

                using (var httpClient = new HttpClient())
                {
                    var response = await httpClient.GetAsync($"{_paymentGatewayUrl}/api/razorpay-key");

                    if (response.IsSuccessStatusCode)
                    {
                        var content = await response.Content.ReadAsStringAsync();
                        var razorpayKey = JsonConvert.DeserializeObject<RazorpayKeyResponseDto>(content);

                        return Ok(new PaymentResponseDto
                        {
                            Success = true,
                            Message = "Razorpay key retrieved successfully",
                            Data = razorpayKey
                        });
                    }

                    _logger.LogError($"Failed to get Razorpay key. Status: {response.StatusCode}");
                    return StatusCode((int)response.StatusCode, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Failed to retrieve Razorpay key"
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting Razorpay key");
                return StatusCode(500, new PaymentResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving Razorpay key"
                });
            }
        }

        /// <summary>
        /// Create a new Razorpay order
        /// </summary>
        [HttpPost("create-order")]
        [Authorize]
        public async Task<IActionResult> CreateOrder([FromBody] CreateOrderRequestDto request)
        {
            try
            {
                if (string.IsNullOrEmpty(_paymentGatewayUrl))
                {
                    return StatusCode(500, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway URL not configured"
                    });
                }

                if (request.Amount <= 0)
                {
                    return BadRequest(new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Invalid amount"
                    });
                }

                using (var httpClient = new HttpClient())
                {
                    var jsonContent = JsonConvert.SerializeObject(new
                    {
                        amount = request.Amount,
                        currency = request.Currency ?? "INR",
                        receipt = request.Receipt ?? $"receipt_{DateTime.UtcNow.Ticks}",
                        notes = request.Notes ?? new Dictionary<string, string>()
                    });

                    var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
                    var response = await httpClient.PostAsync($"{_paymentGatewayUrl}/create-order", content);

                    var responseContent = await response.Content.ReadAsStringAsync();

                    if (response.IsSuccessStatusCode)
                    {
                        var order = JsonConvert.DeserializeObject<CreateOrderResponseDto>(responseContent);

                        _logger.LogInformation($"Order created successfully: {order.Id}, Amount: ₹{request.Amount}");

                        return Ok(new PaymentResponseDto
                        {
                            Success = true,
                            Message = "Order created successfully",
                            Data = order
                        });
                    }

                    _logger.LogError($"Failed to create order. Status: {response.StatusCode}, Response: {responseContent}");
                    return StatusCode((int)response.StatusCode, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Failed to create order",
                        Data = responseContent
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error creating order");
                return StatusCode(500, new PaymentResponseDto
                {
                    Success = false,
                    Message = "An error occurred while creating order"
                });
            }
        }

        /// <summary>
        /// Verify payment signature after successful payment
        /// </summary>
        [HttpPost("verify-payment")]
        [Authorize]
        public async Task<IActionResult> VerifyPayment([FromBody] VerifyPaymentRequestDto request)
        {
            try
            {
                if (string.IsNullOrEmpty(_paymentGatewayUrl))
                {
                    return StatusCode(500, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway URL not configured"
                    });
                }

                if (string.IsNullOrEmpty(request.RazorpayOrderId) ||
                    string.IsNullOrEmpty(request.RazorpayPaymentId) ||
                    string.IsNullOrEmpty(request.RazorpaySignature))
                {
                    return BadRequest(new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Missing required payment verification parameters"
                    });
                }

                using (var httpClient = new HttpClient())
                {
                    var jsonContent = JsonConvert.SerializeObject(new
                    {
                        razorpay_order_id = request.RazorpayOrderId,
                        razorpay_payment_id = request.RazorpayPaymentId,
                        razorpay_signature = request.RazorpaySignature
                    });

                    var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
                    var response = await httpClient.PostAsync($"{_paymentGatewayUrl}/verify-payment", content);

                    var responseContent = await response.Content.ReadAsStringAsync();
                    var verificationResult = JsonConvert.DeserializeObject<VerifyPaymentResponseDto>(responseContent);

                    if (response.IsSuccessStatusCode && verificationResult.Status == "ok")
                    {
                        _logger.LogInformation($"Payment verified successfully: Payment ID: {request.RazorpayPaymentId}, Order ID: {request.RazorpayOrderId}");

                        return Ok(new PaymentResponseDto
                        {
                            Success = true,
                            Message = "Payment verified successfully",
                            Data = verificationResult
                        });
                    }

                    _logger.LogWarning($"Payment verification failed: {responseContent}");
                    return BadRequest(new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment verification failed",
                        Data = verificationResult
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error verifying payment");
                return StatusCode(500, new PaymentResponseDto
                {
                    Success = false,
                    Message = "An error occurred while verifying payment"
                });
            }
        }

        /// <summary>
        /// Get all orders
        /// </summary>
        [HttpGet("orders")]
        [Authorize]
        public async Task<IActionResult> GetAllOrders()
        {
            try
            {
                if (string.IsNullOrEmpty(_paymentGatewayUrl))
                {
                    return StatusCode(500, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway URL not configured"
                    });
                }

                using (var httpClient = new HttpClient())
                {
                    var response = await httpClient.GetAsync($"{_paymentGatewayUrl}/api/orders");

                    if (response.IsSuccessStatusCode)
                    {
                        var content = await response.Content.ReadAsStringAsync();
                        var orders = JsonConvert.DeserializeObject<List<OrderDto>>(content);

                        return Ok(new PaymentResponseDto
                        {
                            Success = true,
                            Message = "Orders retrieved successfully",
                            Data = orders
                        });
                    }

                    _logger.LogError($"Failed to get orders. Status: {response.StatusCode}");
                    return StatusCode((int)response.StatusCode, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Failed to retrieve orders"
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting orders");
                return StatusCode(500, new PaymentResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving orders"
                });
            }
        }

        /// <summary>
        /// Get a specific order by ID
        /// </summary>
        [HttpGet("orders/{orderId}")]
        [Authorize]
        public async Task<IActionResult> GetOrderById(string orderId)
        {
            try
            {
                if (string.IsNullOrEmpty(_paymentGatewayUrl))
                {
                    return StatusCode(500, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway URL not configured"
                    });
                }

                if (string.IsNullOrEmpty(orderId))
                {
                    return BadRequest(new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Order ID is required"
                    });
                }

                using (var httpClient = new HttpClient())
                {
                    var response = await httpClient.GetAsync($"{_paymentGatewayUrl}/api/orders/{orderId}");

                    if (response.IsSuccessStatusCode)
                    {
                        var content = await response.Content.ReadAsStringAsync();
                        var order = JsonConvert.DeserializeObject<OrderDto>(content);

                        return Ok(new PaymentResponseDto
                        {
                            Success = true,
                            Message = "Order retrieved successfully",
                            Data = order
                        });
                    }

                    if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        return NotFound(new PaymentResponseDto
                        {
                            Success = false,
                            Message = "Order not found"
                        });
                    }

                    _logger.LogError($"Failed to get order. Status: {response.StatusCode}");
                    return StatusCode((int)response.StatusCode, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Failed to retrieve order"
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting order");
                return StatusCode(500, new PaymentResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving order"
                });
            }
        }

        /// <summary>
        /// Health check for payment gateway
        /// </summary>
        [HttpGet("health")]
        [AllowAnonymous]
        public async Task<IActionResult> HealthCheck()
        {
            try
            {
                if (string.IsNullOrEmpty(_paymentGatewayUrl))
                {
                    return StatusCode(500, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway URL not configured"
                    });
                }

                using (var httpClient = new HttpClient())
                {
                    httpClient.Timeout = TimeSpan.FromSeconds(5);
                    var response = await httpClient.GetAsync($"{_paymentGatewayUrl}/health");

                    if (response.IsSuccessStatusCode)
                    {
                        var content = await response.Content.ReadAsStringAsync();
                        var health = JsonConvert.DeserializeObject<HealthCheckResponseDto>(content);

                        return Ok(new PaymentResponseDto
                        {
                            Success = true,
                            Message = "Payment gateway is healthy",
                            Data = health
                        });
                    }

                    return StatusCode((int)response.StatusCode, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway is not responding"
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking payment gateway health");
                return StatusCode(500, new PaymentResponseDto
                {
                    Success = false,
                    Message = "Payment gateway is unreachable"
                });
            }
        }

        /// <summary>
        /// Add credits to user wallet with payment validation
        /// Ensures secure payment processing with duplicate prevention
        /// </summary>
        [HttpPost("add-credits")]
        [Authorize]
        public async Task<IActionResult> AddCredits([FromBody] AddCreditsRequestDto request)
        {
            try
            {
                // Validate request
                if (string.IsNullOrEmpty(request.UserId) ||
                    string.IsNullOrEmpty(request.OrderId) ||
                    string.IsNullOrEmpty(request.PaymentId) ||
                    string.IsNullOrEmpty(request.PaymentSignature) ||
                    request.Amount <= 0)
                {
                    return BadRequest(new AddCreditsResponseDto
                    {
                        Success = false,
                        Message = "Invalid request. All fields are required and amount must be greater than 0"
                    });
                }

                // Get client IP and User Agent for security
                var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "Unknown";
                var userAgent = HttpContext.Request.Headers["User-Agent"].ToString();

                // Check for duplicate payment processing
                var existingValidation = await _dbContext.PaymentValidations
                    .FirstOrDefaultAsync(pv => pv.OrderId == request.OrderId && 
                                               (pv.Status == "Verified" || pv.Status == "Processed"));

                if (existingValidation != null)
                {
                    // A different user trying to claim this order is a genuine conflict
                    if (existingValidation.UserId != request.UserId)
                    {
                        _logger.LogWarning($"Payment claim mismatch for OrderId: {request.OrderId}, RequestUserId: {request.UserId}, OwnerUserId: {existingValidation.UserId}");
                        return Conflict(new AddCreditsResponseDto
                        {
                            Success = false,
                            Message = "This payment is not associated with your account"
                        });
                    }

                    // Same user — the order was already credited (typically by the payment webhook
                    // racing the app's callback). Treat as an idempotent success.
                    var owner = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == request.UserId);
                    decimal.TryParse(owner?.CreditBalance, out var currentBalance);

                    if (existingValidation.Status == "Processed")
                    {
                        _logger.LogInformation($"Add-credits replay for already processed OrderId: {request.OrderId}, UserId: {request.UserId}");
                        return Ok(new AddCreditsResponseDto
                        {
                            Success = true,
                            AlreadyProcessed = true,
                            Message = "Credits already added for this payment",
                            NewBalance = currentBalance,
                            ValidationId = existingValidation.RecId,
                            TransactionId = existingValidation.WalletTransactionId
                        });
                    }

                    // "Verified" — another request is mid-way through crediting this order
                    _logger.LogInformation($"Add-credits replay while OrderId: {request.OrderId} is still being processed, UserId: {request.UserId}");
                    return Accepted(new AddCreditsResponseDto
                    {
                        Success = true,
                        AlreadyProcessed = true,
                        Message = "Payment received and is being credited to your wallet",
                        NewBalance = currentBalance,
                        ValidationId = existingValidation.RecId
                    });
                }

                // Verify user exists
                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == request.UserId && u.Active == 1);
                if (user == null)
                {
                    return NotFound(new AddCreditsResponseDto
                    {
                        Success = false,
                        Message = "User not found"
                    });
                }

                // Create initial validation record with Pending status
                var validationId = Guid.NewGuid().ToString();
                var securityHash = GenerateSecurityHash(request.OrderId, request.PaymentId, request.UserId, request.Amount);

                var paymentValidation = new PaymentValidation
                {
                    RecId = validationId,
                    UserId = request.UserId,
                    OrderId = request.OrderId,
                    PaymentId = request.PaymentId,
                    PaymentSignature = request.PaymentSignature,
                    Amount = (long)(request.Amount * 100), // Convert to smallest currency unit
                    Currency = request.Currency ?? "INR",
                    Status = "Pending",
                    IpAddress = ipAddress,
                    UserAgent = userAgent,
                    VerificationAttempts = 1,
                    SecurityHash = securityHash,
                    Active = 1,
                    CreatedOn = DateTime.UtcNow,
                    UpdatedOn = DateTime.UtcNow
                };

                _dbContext.PaymentValidations.Add(paymentValidation);
                await _dbContext.SaveChangesAsync();

                // Verify payment with Razorpay
                if (string.IsNullOrEmpty(_paymentGatewayUrl))
                {
                    await UpdateValidationStatus(paymentValidation, "Failed", "Payment gateway URL not configured");
                    return StatusCode(500, new AddCreditsResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway URL not configured",
                        ValidationId = validationId
                    });
                }

                // Amount confirmed by Razorpay; the request's amount is never credited
                decimal paidAmount;

                using (var httpClient = new HttpClient())
                {
                    var verifyPayload = new
                    {
                        razorpay_order_id = request.OrderId,
                        razorpay_payment_id = request.PaymentId,
                        razorpay_signature = request.PaymentSignature
                    };

                    var jsonContent = JsonConvert.SerializeObject(verifyPayload);
                    var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
                    var response = await httpClient.PostAsync($"{_paymentGatewayUrl}/verify-payment", content);
                    var responseContent = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        await UpdateValidationStatus(paymentValidation, "Failed", $"Payment verification failed: {responseContent}");
                        _logger.LogError($"Payment verification failed for OrderId: {request.OrderId}, Response: {responseContent}");
                        
                        return BadRequest(new AddCreditsResponseDto
                        {
                            Success = false,
                            Message = "Payment verification failed. Please contact support if amount was deducted.",
                            ValidationId = validationId
                        });
                    }

                    var verificationResult = JsonConvert.DeserializeObject<VerifyPaymentResponseDto>(responseContent);
                    if (verificationResult.Status != "ok")
                    {
                        await UpdateValidationStatus(paymentValidation, "Failed", $"Verification status not OK: {verificationResult.Message}");
                        _logger.LogError($"Payment verification status not OK for OrderId: {request.OrderId}");
                        
                        return BadRequest(new AddCreditsResponseDto
                        {
                            Success = false,
                            Message = "Payment verification failed",
                            ValidationId = validationId
                        });
                    }

                    // Credit what Razorpay says was paid — never the amount in the client's request, which the
                    // caller controls (the signature only proves order + payment id, not the amount).
                    if (!verificationResult.Amount.HasValue || verificationResult.Amount.Value <= 0)
                    {
                        await UpdateValidationStatus(paymentValidation, "Failed", "Payment gateway did not confirm the paid amount");
                        _logger.LogError($"Payment gateway returned no amount for OrderId: {request.OrderId}, PaymentId: {request.PaymentId}");
                        return BadRequest(new AddCreditsResponseDto
                        {
                            Success = false,
                            Message = "Payment verification failed. Please contact support if amount was deducted.",
                            ValidationId = validationId
                        });
                    }

                    paidAmount = verificationResult.Amount.Value;
                    if (paidAmount != request.Amount)
                    {
                        _logger.LogWarning($"Add-credits amount mismatch for OrderId: {request.OrderId}, UserId: {request.UserId}: requested {request.Amount}, paid {paidAmount}. Crediting the paid amount.");
                    }
                }

                // Payment verified successfully, update validation status
                paymentValidation.Status = "Verified";
                paymentValidation.Amount = (long)(paidAmount * 100);
                paymentValidation.VerifiedAt = DateTime.UtcNow;
                paymentValidation.VerificationMessage = "Payment verified successfully";
                paymentValidation.UpdatedOn = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync();

                // Credit under the user's wallet lock. The payment webhook can credit this same order at the same
                // moment (it often arrives while we were verifying), so re-check inside the lock: exactly one wins.
                await using var dbTransaction = await _dbContext.Database.BeginTransactionAsync();
                await WalletLedger.LockUserAsync(_dbContext, request.UserId);

                var creditedMeanwhile = await _dbContext.PaymentValidations
                    .AsNoTracking()
                    .Where(pv => pv.OrderId == request.OrderId && pv.Status == "Processed")
                    .Select(pv => new { pv.RecId, pv.WalletTransactionId })
                    .FirstOrDefaultAsync();
                if (creditedMeanwhile != null)
                {
                    _logger.LogInformation($"Add-credits: OrderId {request.OrderId} was credited meanwhile (validation {creditedMeanwhile.RecId}); not crediting again.");
                    decimal balanceNow = await WalletLedger.GetBalanceAsync(_dbContext, request.UserId);
                    return Ok(new AddCreditsResponseDto
                    {
                        Success = true,
                        AlreadyProcessed = true,
                        Message = "Credits already added for this payment",
                        NewBalance = balanceNow,
                        ValidationId = creditedMeanwhile.RecId,
                        TransactionId = creditedMeanwhile.WalletTransactionId
                    });
                }

                // Create payment history record
                var paymentHistoryId = Guid.NewGuid().ToString();
                var paymentHistory = new PaymentHistory
                {
                    RecId = paymentHistoryId,
                    TransactionType = "Credit_Add",
                    UserId = request.UserId,
                    SessionDuration = TimeSpan.Zero,
                    PaymentMethod = "Razorpay",
                    OrderId = request.OrderId,
                    PaymentId = request.PaymentId,
                    AdditionalInfo1 = $"Amount: {paidAmount}",
                    AdditionalInfo2 = $"IP: {ipAddress}",
                    AdditionalInfo3 = $"ValidationId: {validationId}",
                    Active = 1,
                    CreatedOn = DateTime.UtcNow,
                    UpdatedOn = DateTime.UtcNow
                };

                _dbContext.PaymentHistories.Add(paymentHistory);

                // Update payment validation with references (saved together with the credit below)
                var walletTransactionId = Guid.NewGuid().ToString();
                paymentValidation.Status = "Processed";
                paymentValidation.ProcessedAt = DateTime.UtcNow;
                paymentValidation.PaymentHistoryId = paymentHistoryId;
                paymentValidation.WalletTransactionId = walletTransactionId;
                paymentValidation.UpdatedOn = DateTime.UtcNow;

                // Wallet credit against the current balance (we hold the user's wallet lock), saved with the
                // payment history and validation in this transaction; also updates Users.CreditBalance
                var walletLog = await WalletLedger.PostAsync(_dbContext, request.UserId, paidAmount, new WalletTransactionLog
                {
                    RecId = walletTransactionId,
                    TransactionType = "Credit",
                    PaymentRecId = paymentHistoryId,
                    AdditionalInfo1 = $"OrderId: {request.OrderId}",
                    AdditionalInfo2 = $"PaymentId: {request.PaymentId}",
                    AdditionalInfo3 = $"ValidationId: {validationId}"
                });
                await dbTransaction.CommitAsync();

                decimal newBalance = decimal.Parse(walletLog.CurrentCreditBalance);
                _logger.LogInformation($"Credits added successfully - UserId: {request.UserId}, Amount: {paidAmount}, OrderId: {request.OrderId}, NewBalance: {newBalance}");

                // Tray item + wallet recharge email (never throws). The webhook path for the same order
                // can't also notify: only the request that credits the order gets here.
                await _notifications.NotifyWalletCreditedAsync(request.UserId, walletTransactionId, paidAmount, newBalance, request.PaymentId);

                return Ok(new AddCreditsResponseDto
                {
                    Success = true,
                    Message = "Credits added successfully",
                    NewBalance = newBalance,
                    ValidationId = validationId,
                    TransactionId = walletTransactionId
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error adding credits for UserId: {request?.UserId}, OrderId: {request?.OrderId}");
                return StatusCode(500, new AddCreditsResponseDto
                {
                    Success = false,
                    Message = "An error occurred while adding credits. Please contact support."
                });
            }
        }

        /// <summary>
        /// Events the payment gateway forwards to internal-webhook, and how each is recorded
        /// </summary>
        private static readonly Dictionary<string, (string HistoryMethod, string ValidationMethod, string Description)> InternalWebhookEvents = new()
        {
            ["payment.captured"] = ("Razorpay-LateCapture", null, "late capture via webhook"),
            ["payment.authorized"] = ("Razorpay-LateCapture", null, "late capture via webhook"),
            ["payment_link.paid"] = ("Razorpay-PaymentLink", "ExpressCheckout", "Express Checkout payment link"),
            ["premier_checkout.paid"] = ("Razorpay-PremierCheckout", "PremierCheckout", "Premier Checkout"),
        };

        /// <summary>
        /// Internal webhook endpoint: called by the payment gateway (node-ort-rzp) for late-authorized payments.
        /// Secured via a shared secret in the X-Internal-Webhook-Secret header.
        /// </summary>
        [HttpPost("internal-webhook")]
        [AllowAnonymous]
        public async Task<IActionResult> InternalWebhook([FromBody] InternalWebhookPayloadDto payload)
        {
            try
            {
                // Validate internal shared secret
                var expectedSecret = _config.GetValue<string>("OcppInternalWebhookSecret");
                if (string.IsNullOrEmpty(expectedSecret))
                {
                    _logger.LogError("OcppInternalWebhookSecret is not configured");
                    return StatusCode(500, new { error = "Webhook not configured" });
                }

                var providedSecret = Request.Headers["X-Internal-Webhook-Secret"].ToString();
                if (string.IsNullOrEmpty(providedSecret) || providedSecret != expectedSecret)
                {
                    _logger.LogWarning("InternalWebhook called with invalid or missing secret");
                    return Unauthorized(new { error = "Invalid secret" });
                }

                if (payload == null || !InternalWebhookEvents.ContainsKey(payload.Event ?? string.Empty))
                    return Ok(new { status = "ignored", reason = "event not handled" });

                if (string.IsNullOrEmpty(payload.OrderId) || string.IsNullOrEmpty(payload.UserId))
                    return BadRequest(new { error = "orderId and userId are required" });

                // Idempotency: do not process if already credited. "Verified" (the app's add-credits is mid-way) is
                // not skipped any more: both paths re-check under the user's wallet lock below, so exactly one
                // credits — and an app request that died after verifying no longer leaves the payment uncredited.
                var existing = await _dbContext.PaymentValidations
                    .AsNoTracking()
                    .FirstOrDefaultAsync(pv => pv.OrderId == payload.OrderId && pv.Status == "Processed");
                if (existing != null)
                {
                    _logger.LogInformation("InternalWebhook: order {OrderId} already processed — skipping", payload.OrderId);
                    return Ok(new { status = "already_processed" });
                }

                var user = await _dbContext.Users
                    .FirstOrDefaultAsync(u => u.RecId == payload.UserId && u.Active == 1);
                if (user == null)
                {
                    _logger.LogWarning("InternalWebhook: user {UserId} not found for order {OrderId}", payload.UserId, payload.OrderId);
                    return NotFound(new { error = "User not found" });
                }

                // Find or create the payment validation record for this order
                var validation = await _dbContext.PaymentValidations
                    .FirstOrDefaultAsync(pv => pv.OrderId == payload.OrderId);

                if (validation == null)
                {
                    validation = new PaymentValidation
                    {
                        RecId = Guid.NewGuid().ToString(),
                        UserId = payload.UserId,
                        OrderId = payload.OrderId,
                        PaymentId = payload.PaymentId,
                        Amount = (long)(payload.Amount * 100),
                        Currency = payload.Currency ?? "INR",
                        Status = "Pending",
                        VerificationAttempts = 0,
                        Active = 1,
                        CreatedOn = DateTime.UtcNow,
                        UpdatedOn = DateTime.UtcNow
                    };
                    _dbContext.PaymentValidations.Add(validation);
                    await _dbContext.SaveChangesAsync();
                }

                // Credit under the user's wallet lock; re-check inside it, since the app's add-credits call for the
                // same order can be crediting right now. Exactly one of the two wins.
                await using var dbTransaction = await _dbContext.Database.BeginTransactionAsync();
                await WalletLedger.LockUserAsync(_dbContext, payload.UserId);

                bool creditedMeanwhile = await _dbContext.PaymentValidations
                    .AsNoTracking()
                    .AnyAsync(pv => pv.OrderId == payload.OrderId && pv.Status == "Processed");
                if (creditedMeanwhile)
                {
                    _logger.LogInformation("InternalWebhook: order {OrderId} was credited meanwhile — skipping", payload.OrderId);
                    return Ok(new { status = "already_processed" });
                }

                // Create payment history record
                var paymentHistoryId = Guid.NewGuid().ToString();
                var paymentHistory = new PaymentHistory
                {
                    RecId = paymentHistoryId,
                    TransactionType = "Credit_Add",
                    UserId = payload.UserId,
                    SessionDuration = TimeSpan.Zero,
                    PaymentMethod = InternalWebhookEvents[payload.Event].HistoryMethod,
                    OrderId = payload.OrderId,
                    PaymentId = payload.PaymentId,
                    AdditionalInfo1 = $"Amount: {payload.Amount}",
                    AdditionalInfo2 = $"Event: {payload.Event}",
                    AdditionalInfo3 = $"ValidationId: {validation.RecId}",
                    Active = 1,
                    CreatedOn = DateTime.UtcNow,
                    UpdatedOn = DateTime.UtcNow
                };

                var walletTransactionId = Guid.NewGuid().ToString();

                _dbContext.PaymentHistories.Add(paymentHistory);

                // Finalise validation (saved together with the credit below)
                validation.Status = "Processed";
                validation.PaymentId = payload.PaymentId;
                validation.VerifiedAt = DateTime.UtcNow;
                validation.ProcessedAt = DateTime.UtcNow;
                validation.PaymentHistoryId = paymentHistoryId;
                validation.WalletTransactionId = walletTransactionId;
                validation.PaymentMethod = InternalWebhookEvents[payload.Event].ValidationMethod ?? validation.PaymentMethod;
                validation.VerificationMessage = $"Processed via {InternalWebhookEvents[payload.Event].Description} ({payload.Event})";
                validation.UpdatedOn = DateTime.UtcNow;

                // Wallet credit against the current balance; also updates Users.CreditBalance
                var walletLog = await WalletLedger.PostAsync(_dbContext, payload.UserId, payload.Amount, new WalletTransactionLog
                {
                    RecId = walletTransactionId,
                    TransactionType = "Credit",
                    PaymentRecId = paymentHistoryId,
                    AdditionalInfo1 = $"OrderId: {payload.OrderId}",
                    AdditionalInfo2 = $"PaymentId: {payload.PaymentId} ({InternalWebhookEvents[payload.Event].Description})",
                    AdditionalInfo3 = $"ValidationId: {validation.RecId}"
                });
                await dbTransaction.CommitAsync();

                decimal newBalance = decimal.Parse(walletLog.CurrentCreditBalance);

                _logger.LogInformation(
                    "Late payment credited via webhook — UserId: {UserId}, OrderId: {OrderId}, Amount: {Amount}, Event: {Event}, NewBalance: {NewBalance}",
                    payload.UserId, payload.OrderId, payload.Amount, payload.Event, newBalance);

                // Tray item + wallet recharge email (never throws)
                await _notifications.NotifyWalletCreditedAsync(payload.UserId, walletTransactionId, payload.Amount, newBalance, payload.PaymentId);

                return Ok(new { status = "ok", newBalance });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing internal webhook for OrderId: {OrderId}", payload?.OrderId);
                return StatusCode(500, new { error = "An error occurred while processing the webhook" });
            }
        }

        /// <summary>
        /// Express Checkout: create a Razorpay-hosted payment link for a wallet top-up.
        /// The wallet is credited by the payment gateway via internal-webhook once paid.
        /// </summary>
        [HttpPost("create-payment-link")]
        [Authorize]
        public Task<IActionResult> CreatePaymentLink([FromBody] WalletTopUpRequestDto request)
        {
            return CreateWalletTopUp(request, "create-payment-link", "Payment link");
        }

        /// <summary>
        /// Express Checkout: payment link status for the current user, including whether the wallet has been credited
        /// </summary>
        [HttpGet("payment-link/{paymentLinkId}")]
        [Authorize]
        public Task<IActionResult> GetPaymentLinkStatus(string paymentLinkId)
        {
            return GetWalletTopUpStatus(paymentLinkId, "api/payment-links", "Payment link");
        }

        /// <summary>
        /// Premier Checkout: create a session for the HyCharge-branded checkout page hosted by the payment gateway.
        /// The wallet is credited by the payment gateway via internal-webhook once paid.
        /// </summary>
        [HttpPost("create-checkout-session")]
        [Authorize]
        public Task<IActionResult> CreateCheckoutSession([FromBody] WalletTopUpRequestDto request)
        {
            return CreateWalletTopUp(request, "create-checkout-session", "Checkout session");
        }

        /// <summary>
        /// Premier Checkout: checkout session status for the current user, including whether the wallet has been credited
        /// </summary>
        [HttpGet("checkout-session/{checkoutSessionId}")]
        [Authorize]
        public Task<IActionResult> GetCheckoutSessionStatus(string checkoutSessionId)
        {
            return GetWalletTopUpStatus(checkoutSessionId, "api/checkout-sessions", "Checkout session");
        }

        /// <summary>
        /// Create a hosted wallet top-up (payment link or checkout session) on the payment gateway for the current user
        /// </summary>
        private async Task<IActionResult> CreateWalletTopUp(WalletTopUpRequestDto request, string gatewayPath, string label)
        {
            try
            {
                if (string.IsNullOrEmpty(_paymentGatewayUrl))
                {
                    return StatusCode(500, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway URL not configured"
                    });
                }

                if (request == null || request.Amount < 10 || request.Amount > 50000)
                {
                    return BadRequest(new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Amount must be between ₹10 and ₹50,000"
                    });
                }

                if (!string.IsNullOrEmpty(request.CallbackUrl) &&
                    (!Uri.TryCreate(request.CallbackUrl, UriKind.Absolute, out var callbackUri) ||
                     (callbackUri.Scheme != Uri.UriSchemeHttps && callbackUri.Scheme != Uri.UriSchemeHttp)))
                {
                    return BadRequest(new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Invalid callback URL"
                    });
                }

                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                var user = string.IsNullOrEmpty(userId)
                    ? null
                    : await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId && u.Active == 1);
                if (user == null)
                {
                    return NotFound(new PaymentResponseDto
                    {
                        Success = false,
                        Message = "User not found"
                    });
                }

                using (var httpClient = new HttpClient())
                {
                    var jsonContent = JsonConvert.SerializeObject(new
                    {
                        amount = request.Amount,
                        currency = request.Currency ?? "INR",
                        userId = user.RecId,
                        callback_url = request.CallbackUrl,
                        customer = new
                        {
                            name = $"{user.FirstName} {user.LastName}".Trim(),
                            email = user.EMailID,
                            contact = user.PhoneNumber
                        }
                    });

                    var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
                    var response = await httpClient.PostAsync($"{_paymentGatewayUrl}/{gatewayPath}", content);
                    var responseContent = await response.Content.ReadAsStringAsync();

                    if (response.IsSuccessStatusCode)
                    {
                        var topUp = JsonConvert.DeserializeObject<WalletTopUpDto>(responseContent);

                        _logger.LogInformation($"{label} created: {topUp.Id}, UserId: {user.RecId}, Amount: ₹{request.Amount}");

                        return Ok(new PaymentResponseDto
                        {
                            Success = true,
                            Message = $"{label} created successfully",
                            Data = topUp
                        });
                    }

                    _logger.LogError($"Failed to create {label.ToLower()}. Status: {response.StatusCode}, Response: {responseContent}");
                    return StatusCode((int)response.StatusCode, new PaymentResponseDto
                    {
                        Success = false,
                        Message = $"Failed to create {label.ToLower()}"
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error creating {label.ToLower()}");
                return StatusCode(500, new PaymentResponseDto
                {
                    Success = false,
                    Message = $"An error occurred while creating {label.ToLower()}"
                });
            }
        }

        /// <summary>
        /// Status of a hosted wallet top-up owned by the current user, including whether the wallet has been credited
        /// </summary>
        private async Task<IActionResult> GetWalletTopUpStatus(string topUpId, string gatewayPath, string label)
        {
            try
            {
                if (string.IsNullOrEmpty(_paymentGatewayUrl))
                {
                    return StatusCode(500, new PaymentResponseDto
                    {
                        Success = false,
                        Message = "Payment gateway URL not configured"
                    });
                }

                if (string.IsNullOrEmpty(topUpId))
                {
                    return BadRequest(new PaymentResponseDto
                    {
                        Success = false,
                        Message = $"{label} ID is required"
                    });
                }

                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

                using (var httpClient = new HttpClient())
                {
                    var response = await httpClient.GetAsync($"{_paymentGatewayUrl}/{gatewayPath}/{Uri.EscapeDataString(topUpId)}");

                    if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        return NotFound(new PaymentResponseDto
                        {
                            Success = false,
                            Message = $"{label} not found"
                        });
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.LogError($"Failed to get {label.ToLower()} {topUpId}. Status: {response.StatusCode}");
                        return StatusCode((int)response.StatusCode, new PaymentResponseDto
                        {
                            Success = false,
                            Message = $"Failed to retrieve {label.ToLower()}"
                        });
                    }

                    var topUp = JsonConvert.DeserializeObject<WalletTopUpDto>(await response.Content.ReadAsStringAsync());

                    if (topUp.UserId != userId)
                    {
                        return NotFound(new PaymentResponseDto
                        {
                            Success = false,
                            Message = $"{label} not found"
                        });
                    }

                    var status = new WalletTopUpStatusDto
                    {
                        Id = topUp.Id,
                        Status = topUp.Status,
                        Amount = topUp.Amount,
                        Currency = topUp.Currency
                    };

                    if (!string.IsNullOrEmpty(topUp.OrderId))
                    {
                        var validation = await _dbContext.PaymentValidations
                            .FirstOrDefaultAsync(pv => pv.OrderId == topUp.OrderId && pv.Status == "Processed");
                        if (validation != null)
                        {
                            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId);
                            decimal.TryParse(user?.CreditBalance, out var balance);
                            status.Credited = true;
                            status.NewBalance = balance;
                        }
                    }

                    return Ok(new PaymentResponseDto
                    {
                        Success = true,
                        Message = status.Credited ? "Credits added to wallet" : $"{label} is {topUp.Status}",
                        Data = status
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error getting {label.ToLower()} status for {topUpId}");
                return StatusCode(500, new PaymentResponseDto
                {
                    Success = false,
                    Message = $"An error occurred while retrieving {label.ToLower()} status"
                });
            }
        }

        /// <summary>
        /// Update payment validation status
        /// </summary>
        private async Task UpdateValidationStatus(PaymentValidation validation, string status, string message)
        {
            validation.Status = status;
            validation.VerificationMessage = message;
            if (status == "Failed")
            {
                validation.FailureReason = message;
            }
            validation.UpdatedOn = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();
        }

        /// <summary>
        /// Generate security hash for payment validation
        /// </summary>
        private string GenerateSecurityHash(string orderId, string paymentId, string userId, decimal amount)
        {
            var data = $"{orderId}|{paymentId}|{userId}|{amount}|{DateTime.UtcNow:yyyyMMdd}";
            using (var sha256 = SHA256.Create())
            {
                var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(data));
                return Convert.ToBase64String(bytes);
            }
        }
    }
}

