using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Services
{
    public class GunStatusService : BackgroundService
    {
        private readonly ILogger<GunStatusService> _logger;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly TimeSpan _checkInterval;
        private readonly MirrorModeGate _mirrorGate;

        public GunStatusService(
            ILogger<GunStatusService> logger,
            IConfiguration configuration,
            IServiceScopeFactory scopeFactory)
        {
            _logger = new PausableLogger<GunStatusService>(logger, configuration, "GunStatus:PauseLogging");
            _scopeFactory = scopeFactory;
            _mirrorGate = new MirrorModeGate(scopeFactory, logger, "GunStatusService");

            var intervalSeconds = configuration.GetValue<int>("GunStatus:CheckIntervalSeconds", 60);
            _checkInterval = TimeSpan.FromSeconds(Math.Max(1, intervalSeconds));

            _logger.LogInformation(
                "GunStatusService initialized — will sync every {Interval} second(s)", intervalSeconds);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Let the application finish starting before the first sync
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);

            using var timer = new PeriodicTimer(_checkInterval);

            try
            {
                do
                {
                    try
                    {
                        // Mirror of legacy: the guns' chargers are connected to the legacy server.
                        if (await _mirrorGate.IsPausedAsync(stoppingToken)) continue;

                        using var scope = _scopeFactory.CreateScope();
                        var syncService = scope.ServiceProvider.GetRequiredService<IGunStatusSyncService>();
                        await syncService.SyncAllGunsAsync(stoppingToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "GunStatusService: unhandled error during sync cycle");
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown — no action needed
            }
        }
    }
}

