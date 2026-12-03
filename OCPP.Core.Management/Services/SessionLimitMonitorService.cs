using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;

namespace OCPP.Core.Management.Services
{
    /// <summary>
    /// Background service that periodically checks active charging sessions for limit violations
    /// and automatically stops sessions that exceed their configured limits.
    /// Uses PeriodicTimer for efficient periodic execution.
    /// </summary>
    public class SessionLimitMonitorService : BackgroundService
    {
        private readonly ILogger<SessionLimitMonitorService> _logger;
        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly TimeSpan _checkInterval;
        private readonly MirrorModeGate _mirrorGate;

        public SessionLimitMonitorService(
            ILogger<SessionLimitMonitorService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory,
            IServiceScopeFactory scopeFactory)
        {
            _logger = new PausableLogger<SessionLimitMonitorService>(logger, configuration, "SessionLimits:PauseLogging");
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
            _scopeFactory = scopeFactory;
            _mirrorGate = new MirrorModeGate(scopeFactory, logger, "SessionLimitMonitorService");

            // Get check interval from configuration, default to 30 secs
            var intervalSeconds = _configuration.GetValue<int>("SessionLimits:CheckIntervalSeconds", 30);
            _checkInterval = TimeSpan.FromSeconds(intervalSeconds);

            _logger.LogInformation("SessionLimitMonitorService initialized with check interval: {Interval} seconds", intervalSeconds);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // _logger.LogInformation("SessionLimitMonitorService is starting");

            // Wait a bit before starting to ensure the application is fully initialized
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);

            // Use PeriodicTimer for efficient periodic execution
            using var timer = new PeriodicTimer(_checkInterval);

            try
            {
                // Execute immediately on start, then wait for timer
                do
                {
                    try
                    {
                        // While this database mirrors legacy, its active sessions belong to chargers
                        // connected to the legacy server: never stale-close or limit-stop them here.
                        if (!await _mirrorGate.IsPausedAsync(stoppingToken))
                            await CheckSessionLimits(stoppingToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error occurred while checking session limits");
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException)
            {
                // Expected when cancellation is requested
                // _logger.LogInformation("SessionLimitMonitorService is stopping");
            }
        }

        private async Task CheckSessionLimits(CancellationToken cancellationToken)
        {
            try
            {
                var baseUrl = _configuration.GetValue<string>("SessionLimits:ApiBaseUrl") ?? "http://localhost:5000";
                var apiEndpoint = "/api/ChargingSession/check-session-limits";

                var httpClient = _httpClientFactory.CreateClient("SessionLimitMonitor");
                httpClient.BaseAddress = new Uri(baseUrl);
                // A single OCPP stop can wait up to 60s on a charger, so the check needs more than that
                httpClient.Timeout = TimeSpan.FromSeconds(_configuration.GetValue<int>("SessionLimits:RequestTimeoutSeconds", 120));

                // _logger.LogDebug("Checking session limits at {Url}", $"{baseUrl}{apiEndpoint}");

                var response = await httpClient.GetAsync(apiEndpoint, cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    _logger.LogInformation("Session limit check completed successfully: {Content}", content);
                }
                else
                {
                    _logger.LogWarning("Session limit check returned status code: {StatusCode}", response.StatusCode);
                }
            }
            catch (HttpRequestException ex)
            {
                _logger.LogError(ex, "HTTP error during session limit check");
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Session limit check timed out");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error during session limit check");
            }
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            // _logger.LogInformation("SessionLimitMonitorService is stopping gracefully");
            await base.StopAsync(cancellationToken);
        }
    }
}
