using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OCPP.Core.Management.Models;
using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Services
{
    public enum SmsSendResult
    {
        Sent,
        Failed,
        /// <summary>No usable Indian mobile number; nothing was sent to the gateway.</summary>
        InvalidNumber
    }

    public interface IMaintenanceSmsService
    {
        Task<SmsSendResult> SendAsync(NotificationHyChargeSMSRequest request, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Sends the HyCharge maintenance / downtime SMS through the KeepInTouch gateway.
    /// </summary>
    public class MaintenanceSmsService : IMaintenanceSmsService
    {
        // DLT template registered for the maintenance message below. Override with SMSAPIDetails:MaintenanceTemplateId.
        private const string DefaultMaintenanceTemplateId = "1777179628229403325";
        private const string CountryCode = "+91";

        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<MaintenanceSmsService> _logger;

        public MaintenanceSmsService(IConfiguration configuration, IHttpClientFactory httpClientFactory, ILogger<MaintenanceSmsService> logger)
        {
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public async Task<SmsSendResult> SendAsync(NotificationHyChargeSMSRequest request, CancellationToken cancellationToken = default)
        {
            if (!PhoneNumberHelper.TryNormalizeIndianMobile(request?.PhoneNumber, out var mobile))
            {
                _logger.LogWarning("Skipping HyCharge maintenance SMS: '{PhoneNumber}' is not a valid Indian mobile number", request?.PhoneNumber);
                return SmsSendResult.InvalidNumber;
            }

            try
            {
                var apiUrl = _configuration["SMSAPIDetails:SMSAPIURL"];
                var apiKey = _configuration["SMSAPIDetails:SMSAPIKey"];
                var apiToken = _configuration["SMSAPIDetails:SMSAPIToken"];
                var clientId = _configuration["SMSAPIDetails:SMSAPIClientId"];
                var senderId = _configuration["SMSAPIDetails:SMSSenderId"];
                var templateId = _configuration["SMSAPIDetails:MaintenanceTemplateId"];
                if (string.IsNullOrWhiteSpace(templateId))
                {
                    templateId = DefaultMaintenanceTemplateId;
                }

                if (string.IsNullOrEmpty(apiUrl) || string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(apiToken))
                {
                    _logger.LogError("SMS API configuration (SMSAPIDetails) is missing");
                    return SmsSendResult.Failed;
                }

                // Must match the registered DLT template text exactly
                var message = $"Dear Customer, HyCharge AC & DC EV charging stations may be intermittently unavailable due to {request.Reason} from {request.StartDate} to {request.EndDate}. Please check charger availability on the HyCharge app before visiting. For assistance, please contact the site attendant via {request.SupportNumber}. We regret the inconvenience and appreciate your understanding.";

                var requestBody = new
                {
                    countryCode = CountryCode,
                    mobile = mobile,
                    senderId = senderId,
                    message = message,
                    apiKey = apiKey,
                    clientId = clientId,
                    templateId = templateId
                };

                var jsonContent = JsonSerializer.Serialize(requestBody, new JsonSerializerOptions
                {
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, apiUrl)
                {
                    Content = new StringContent(jsonContent, Encoding.UTF8, "application/json")
                };
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Replace("Bearer ", ""));
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                _logger.LogInformation("Sending HyCharge maintenance SMS to {Mobile}", CountryCode + mobile);

                var httpClient = _httpClientFactory.CreateClient();
                // Don't let one slow gateway call stall a bulk run (HttpClient default is 100 s)
                httpClient.Timeout = TimeSpan.FromSeconds(_configuration.GetValue("BulkNotification:SmsTimeoutSeconds", 30));
                using var response = await httpClient.SendAsync(httpRequest, cancellationToken);
                var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError("Failed to send maintenance SMS to {Mobile}. Status: {StatusCode}, Response: {Response}",
                        CountryCode + mobile, response.StatusCode, responseContent);
                    return SmsSendResult.Failed;
                }

                if (GatewayBodyReportsFailure(responseContent))
                {
                    _logger.LogError("SMS gateway returned HTTP {StatusCode} but rejected the maintenance SMS to {Mobile}. Response: {Response}",
                        (int)response.StatusCode, CountryCode + mobile, responseContent);
                    return SmsSendResult.Failed;
                }

                _logger.LogInformation("HyCharge maintenance SMS sent successfully to {Mobile}. Response: {Response}",
                    CountryCode + mobile, responseContent);
                return SmsSendResult.Sent;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending HyCharge maintenance SMS to {Mobile}", CountryCode + mobile);
                return SmsSendResult.Failed;
            }
        }

        /// <summary>
        /// Some gateways answer HTTP 200 with an error in the body. The KeepInTouch reply format is not
        /// documented here, so this looks for the common failure markers in a JSON body:
        /// success/isSuccess = false, status = "error"/"failed"/false, or a non-empty error/errors field.
        /// Any other body (including non-JSON) is treated as accepted; the raw reply is always logged.
        /// </summary>
        internal static bool GatewayBodyReportsFailure(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    var name = prop.Name.ToLowerInvariant();
                    var value = prop.Value;

                    if ((name == "success" || name == "issuccess" || name == "status")
                        && value.ValueKind == JsonValueKind.False)
                    {
                        return true;
                    }

                    if ((name == "status" || name == "success") && value.ValueKind == JsonValueKind.String)
                    {
                        var text = value.GetString()?.Trim().ToLowerInvariant();
                        if (text is "error" or "failed" or "failure" or "fail" or "false" or "rejected")
                        {
                            return true;
                        }
                    }

                    if (name == "error" || name == "errors")
                    {
                        var hasError = value.ValueKind switch
                        {
                            JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
                            JsonValueKind.Array => value.GetArrayLength() > 0,
                            JsonValueKind.Object => value.EnumerateObject().Any(),
                            JsonValueKind.True => true,
                            _ => false
                        };
                        if (hasError)
                        {
                            return true;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Not JSON: nothing to inspect
            }

            return false;
        }
    }

    public static class PhoneNumberHelper
    {
        /// <summary>
        /// Normalises a stored phone number to the 10-digit Indian mobile number the SMS gateway expects
        /// (country code is sent separately). Accepts "9876543210", "+919876543210", "91 98765 43210",
        /// "09876543210", "+91-98765-43210". Returns false for anything that is not a valid Indian mobile.
        /// </summary>
        public static bool TryNormalizeIndianMobile(string phoneNumber, out string mobile)
        {
            mobile = string.Empty;
            if (string.IsNullOrWhiteSpace(phoneNumber))
            {
                return false;
            }

            var digits = new string(phoneNumber.Where(char.IsDigit).ToArray());

            if (digits.Length == 12 && digits.StartsWith("91"))
            {
                digits = digits.Substring(2);
            }
            else if (digits.Length == 11 && digits.StartsWith("0"))
            {
                digits = digits.Substring(1);
            }

            // Indian mobile numbers are 10 digits starting with 6-9
            if (digits.Length != 10 || digits[0] < '6')
            {
                return false;
            }

            mobile = digits;
            return true;
        }
    }
}
