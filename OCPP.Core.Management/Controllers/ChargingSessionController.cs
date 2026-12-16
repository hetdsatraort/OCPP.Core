using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using OCPP.Core.Management.Models.Auth;
using OCPP.Core.Management.Models.ChargingHub;
using OCPP.Core.Management.Models.ChargingSession;
using OCPP.Core.Management.Services;
using OCPP.Core.Management.Services.Notifications;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class ChargingSessionController : ControllerBase
    {
        private readonly OCPPCoreContext _dbContext;
        private readonly ILogger<ChargingSessionController> _logger;
        private readonly IConfiguration _config;
        private readonly IGunStatusSyncService _gunStatusSyncService;
        private readonly INotificationService _notifications;
        private static readonly SemaphoreSlim _sessionLimitCheckLock = new SemaphoreSlim(1, 1);

        // Operations still running, so a retry / reload / second tab can't run the same one twice:
        //  - "start:{chargePoint}_{connector}": a start can take ~2 min (RemoteStart wait + transaction
        //    poll) and no session row exists until the end, so parallel starts bound to one transaction.
        //  - "end:{sessionId}": two stops of one session could both pass the "already billed" check.
        // Per process only: the unique indexes on ChargingSessions.TransactionId and on session debits in
        // WalletTransactionLogs cover multiple instances.
        private static readonly ConcurrentDictionary<string, byte> _operationsInProgress = new ConcurrentDictionary<string, byte>();

        private sealed class InProgressGuard : IDisposable
        {
            private readonly string _key;
            private InProgressGuard(string key) => _key = key;

            /// <summary>Returns null when the operation is already running for this key.</summary>
            public static InProgressGuard TryAcquire(string key) =>
                _operationsInProgress.TryAdd(key, 0) ? new InProgressGuard(key) : null;

            public void Dispose() => _operationsInProgress.TryRemove(_key, out _);
        }

        public ChargingSessionController(
            OCPPCoreContext dbContext,
            ILogger<ChargingSessionController> logger,
            IConfiguration config,
            IGunStatusSyncService gunStatusSyncService,
            INotificationService notifications)
        {
            _dbContext = dbContext;
            _logger = logger;
            _config = config;
            _gunStatusSyncService = gunStatusSyncService;
            _notifications = notifications;
        }

        /// <summary>
        /// Start a new charging session
        /// </summary>
        [HttpPost("start-charging-session")]
        [Authorize]
        public async Task<IActionResult> StartChargingSession([FromBody] StartChargingSessionRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Get user ID from token or request
                string userId = request.UserId;
                if (string.IsNullOrEmpty(userId))
                {
                    userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                }

                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "User not authenticated"
                    });
                }

                // Verify user exists and is active
                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId && u.Active == 1);
                if (user == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "User not found or inactive"
                    });
                }

                // Log user wallet balance for information
                var lastWalletTransaction = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == userId && w.Active == 1)
                    .OrderByDescending(w => w.CreatedOn)
                    .FirstOrDefaultAsync();

                decimal currentBalance = 0;
                if (lastWalletTransaction != null && decimal.TryParse(lastWalletTransaction.CurrentCreditBalance, out var balance))
                {
                    currentBalance = balance;
                }

                _logger.LogInformation($"User {userId} starting session with balance: ₹{currentBalance:F2}");

                // Verify charging station exists
                var chargingStation = await _dbContext.ChargingStations
                    .FirstOrDefaultAsync(cs => cs.RecId == request.ChargingStationId && cs.Active == 1);

                if (chargingStation == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charging station not found or inactive"
                    });
                }

                // Verify charge point exists
                var chargePoint = await _dbContext.ChargePoints
                    .FirstOrDefaultAsync(cp => cp.ChargePointId == chargingStation.ChargingPointId);

                if (chargePoint == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charge point not found"
                    });
                }

                // Only one start at a time per connector; released when this request finishes.
                using var startGuard = InProgressGuard.TryAcquire($"start:{chargePoint.ChargePointId}_{request.ConnectorId}");
                if (startGuard == null)
                {
                    _logger.LogWarning($"StartChargingSession: Blocked — a start is already in progress for {chargePoint.ChargePointId}/{request.ConnectorId} (user {userId})");
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "A charging session is already being started on this connector. Please wait a moment and check your active sessions."
                    });
                }

                // Check for existing active sessions for this charging gun and handle zombie sessions
                var existingSessions = await _dbContext.ChargingSessions
                    .Where(s => s.ChargingGunId == request.ChargingGunId &&
                                s.Active == 1 &&
                                s.EndTime == DateTime.MinValue)
                    .ToListAsync();

                if (existingSessions.Any())
                {
                    var zombiesToClose = new List<Database.EVCDTO.ChargingSession>();

                    foreach (var existingSession in existingSessions)
                    {
                        bool isGenuinelyActive = false;

                        if (existingSession.TransactionId.HasValue)
                        {
                            var existingTransaction = await _dbContext.Transactions
                                .FirstOrDefaultAsync(t => t.TransactionId == existingSession.TransactionId.Value);

                            // Transaction exists and has no stop time → charger is genuinely in use
                            if (existingTransaction != null && !existingTransaction.StopTime.HasValue)
                            {
                                isGenuinelyActive = true;
                            }
                        }

                        if (isGenuinelyActive)
                        {
                            _logger.LogWarning($"StartChargingSession: Blocked — active session {existingSession.RecId} with ongoing transaction {existingSession.TransactionId} already exists for gun {request.ChargingGunId}");
                            return Ok(new ChargingSessionResponseDto
                            {
                                Success = false,
                                Message = "Charging gun is currently in use with an active transaction. Please wait for the current session to end."
                            });
                        }

                        // No active OCPP transaction backing this session — it is a zombie
                        zombiesToClose.Add(existingSession);
                    }

                    // Close all zombie sessions
                    foreach (var zombie in zombiesToClose)
                    {
                        _logger.LogWarning($"StartChargingSession: Closing zombie session {zombie.RecId} for gun {request.ChargingGunId}");

                        zombie.EndTime = DateTime.UtcNow;
                        zombie.UpdatedOn = DateTime.UtcNow;
                        zombie.StopReason ??= SessionStopReasons.SystemClosed;
                        zombie.StopReasonDetail ??= "Stale session closed when a new session was started on the same gun.";

                        if (zombie.TransactionId.HasValue)
                        {
                            var zombieTransaction = await _dbContext.Transactions
                                .FirstOrDefaultAsync(t => t.TransactionId == zombie.TransactionId.Value);

                            if (zombieTransaction != null)
                            {
                                double meterStop = zombieTransaction.MeterStop ?? zombieTransaction.MeterStart;
                                zombie.EndMeterReading = meterStop.ToString("F2");
                                double zombieEnergy = Math.Max(0, meterStop - zombieTransaction.MeterStart);
                                zombie.EnergyTransmitted = zombieEnergy.ToString("F2");
                            }
                        }
                    }

                    await _dbContext.SaveChangesAsync();
                    _logger.LogInformation($"StartChargingSession: Closed {zombiesToClose.Count} zombie session(s) for gun {request.ChargingGunId}");
                }

                // Get charging gun details to fetch the correct tariff
                var chargingGun = await _dbContext.ChargingGuns
                    .FirstOrDefaultAsync(g => g.ChargingStationId == chargingStation.RecId
                        && g.ConnectorId == request.ConnectorId.ToString() && g.Active == 1);

                string tariffToUse = request.ChargingTariff ?? "0";

                if (chargingGun != null && !string.IsNullOrEmpty(chargingGun.ChargerTariff))
                {
                    tariffToUse = chargingGun.ChargerTariff;
                    _logger.LogInformation($"Using tariff from charging gun: {tariffToUse} ₹/kWh");
                }
                else if (!string.IsNullOrEmpty(request.ChargingTariff))
                {
                    _logger.LogInformation($"Using tariff from request: {tariffToUse} ₹/kWh");
                }
                else
                {
                    _logger.LogWarning($"No tariff found for charging gun. Using default: 0");
                }

                // Parse tariff for calculations
                double tariff = 0;
                double.TryParse(tariffToUse, out tariff);

                // Calculate minimum required balance based on session limits
                decimal minBalanceRequired = 20m; // Default minimum
                string balanceRequirementSource = "default minimum";
                var estimatedCosts = new List<(string source, decimal amount)>();

                // 1. Cost Limit - direct cost limit
                if (request.CostLimit.HasValue && request.CostLimit.Value > 0)
                {
                    estimatedCosts.Add(("Cost Limit", (decimal)request.CostLimit.Value));
                }

                // 2. Energy Limit - energy × tariff + 18% GST (the cost limit above is already GST-inclusive)
                if (request.EnergyLimit.HasValue && request.EnergyLimit.Value > 0 && tariff > 0)
                {
                    decimal energyCost = (decimal)(request.EnergyLimit.Value * tariff * 1.18);
                    estimatedCosts.Add(("Energy Limit", energyCost));
                }

                // 3. Time Limit - estimate based on average charging speed
                if (request.TimeLimit.HasValue && request.TimeLimit.Value > 0 && tariff > 0)
                {
                    // Get power output from charging gun to estimate energy consumption
                    double estimatedPowerKw = 7.0; // Default 7 kW if not available
                    if (chargingGun != null && !string.IsNullOrEmpty(chargingGun.PowerOutput) &&
                        double.TryParse(chargingGun.PowerOutput, out double gunPower))
                    {
                        estimatedPowerKw = gunPower;
                    }

                    // Calculate estimated energy: Power (kW) × Time (hours) = Energy (kWh)
                    double timeInHours = request.TimeLimit.Value / 60.0;
                    double estimatedEnergy = estimatedPowerKw * timeInHours;
                    decimal timeCost = (decimal)(estimatedEnergy * tariff * 1.18);
                    estimatedCosts.Add(("Time Limit", timeCost));
                }

                // 4. Battery Increase Limit - just use 100 as specified
                if (request.BatteryIncreaseLimit.HasValue && request.BatteryIncreaseLimit.Value > 0)
                {
                    estimatedCosts.Add(("Battery Limit", 100m));
                }

                // Determine the maximum estimated cost
                if (estimatedCosts.Count > 0)
                {
                    var maxCost = estimatedCosts.OrderByDescending(x => x.amount).First();
                    minBalanceRequired = maxCost.amount;
                    balanceRequirementSource = maxCost.source;
                    _logger.LogInformation($"Calculated minimum balance: ₹{minBalanceRequired:F2} based on {balanceRequirementSource}. All estimates: {string.Join(", ", estimatedCosts.Select(x => $"{x.source}=₹{x.amount:F2}"))}");
                }
                else
                {
                    _logger.LogInformation($"No limits specified. Using default minimum balance: ₹{minBalanceRequired:F2}");
                }

                // Check if user balance is sufficient (block negative balance or insufficient funds)
                if (currentBalance < 0)
                {
                    _logger.LogWarning($"User {userId} has negative balance: ₹{currentBalance:F2}");
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = $"Cannot start session. Your wallet balance is negative (₹{currentBalance:F2}). Please recharge your wallet to continue."
                    });
                }

                if (currentBalance < minBalanceRequired)
                {
                    _logger.LogWarning($"User {user.FirstName} {user.LastName} {userId} has insufficient balance for session. Balance: ₹{currentBalance:F2}, Required: ₹{minBalanceRequired:F2} (based on {balanceRequirementSource})");
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = $"Insufficient wallet balance. Minimum ₹{minBalanceRequired:F2} required to start charging (based on {balanceRequirementSource}). Your current balance: ₹{currentBalance:F2}. Please recharge your wallet."
                    });
                }

                _logger.LogInformation($"User {userId} balance check passed. Balance: ₹{currentBalance:F2}, Required: ₹{minBalanceRequired:F2}");

                // Snapshot the highest TransactionId currently in the DB for this chargepoint/connector
                // BEFORE sending the OCPP command. This is the baseline we compare against so we can
                // identify the *new* transaction that is created after the chargepoint fires StartTransaction,
                // and avoid two concurrent sessions latching onto the same existing row.
                int baselineTransactionId = await _dbContext.Transactions
                    .Where(t => t.ChargePointId == chargePoint.ChargePointId &&
                               t.ConnectorId == request.ConnectorId)
                    .OrderByDescending(t => t.TransactionId)
                    .Select(t => t.TransactionId)
                    .FirstOrDefaultAsync(); // returns 0 if no rows

                _logger.LogInformation($"BaselineTransactionId for {chargePoint.ChargePointId}/{request.ConnectorId}: {baselineTransactionId}");

                // Call OCPP server to start transaction
                var ocppResult = await CallOCPPStartTransaction(
                    chargePoint.ChargePointId,
                    request.ConnectorId,
                    request.ChargeTagId);

                if (!ocppResult.Success)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = ocppResult.Message
                    });
                }

                // Poll until the chargepoint sends its StartTransaction message back and the OCPP server
                // writes a NEW transaction row (TransactionId > baseline). This prevents two concurrent
                // start-session requests from binding to the same transaction row.
                Database.Transaction ocppTransaction = null;
                const int maxPollAttempts = 30;
                const int pollIntervalMs = 2000;

                for (int attempt = 1; attempt <= maxPollAttempts; attempt++)
                {
                    await Task.Delay(pollIntervalMs);

                    // Skip transactions another session already owns, so two start requests that
                    // took the same baseline can never both bind to the same new transaction.
                    ocppTransaction = await _dbContext.Transactions
                        .Where(t => t.ChargePointId == chargePoint.ChargePointId &&
                                   t.ConnectorId == request.ConnectorId &&
                                   t.StartTagId == request.ChargeTagId &&
                                   t.TransactionId > baselineTransactionId &&
                                   !_dbContext.ChargingSessions.Any(s => s.TransactionId == t.TransactionId))
                        .OrderByDescending(t => t.TransactionId)
                        .FirstOrDefaultAsync();

                    if (ocppTransaction != null)
                    {
                        _logger.LogInformation($"New OCPP transaction found on attempt {attempt}: TransactionId={ocppTransaction.TransactionId}");
                        break;
                    }

                    _logger.LogInformation($"Poll attempt {attempt}/{maxPollAttempts}: no new transaction yet for {chargePoint.ChargePointId}/{request.ConnectorId} (baseline: {baselineTransactionId})");
                }

                if (ocppTransaction == null)
                {
                    _logger.LogWarning($"No new OCPP transaction appeared after {maxPollAttempts} attempts for {chargePoint.ChargePointId}/{request.ConnectorId}. Continuing without a TransactionId.");
                    var noTransactionMessage = $"No transaction record found for this session after {maxPollAttempts} attempts. Please retry in a minute or contact support. Apologies for the inconvenience";
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = noTransactionMessage
                    });
                }

                int? transactionId = ocppTransaction?.TransactionId;
                double meterStart = 0;
                DateTime startTime = DateTime.UtcNow;
                string meterSource = "Unknown";

                // Priority 1: Use transaction meter start (most authoritative)
                if (ocppTransaction != null)
                {
                    meterStart = ocppTransaction.MeterStart;
                    startTime = ocppTransaction.StartTime;
                    meterSource = "OCPP Transaction";
                    _logger.LogInformation($"Using meter start from OCPP transaction: {meterStart:F3} kWh");
                }
                else
                {
                    // Priority 2: Fallback to connector real-time meter
                    var connectorStatus = await _dbContext.ConnectorStatuses
                        .FirstOrDefaultAsync(cs => cs.ChargePointId == chargePoint.ChargePointId
                            && cs.ConnectorId == request.ConnectorId && cs.Active == 1);

                    if (connectorStatus?.LastMeter.HasValue == true)
                    {
                        meterStart = connectorStatus.LastMeter.Value;
                        if (connectorStatus.LastMeterTime.HasValue)
                        {
                            startTime = connectorStatus.LastMeterTime.Value;
                        }
                        meterSource = "Connector Real-time";
                        _logger.LogWarning($"Transaction not found. Using connector meter: {meterStart:F3} kWh");
                    }
                    else
                    {
                        meterStart = 0;
                        meterSource = "Default (No data)";
                        _logger.LogError($"No meter reading available. Using default: 0 kWh");
                    }
                }

                // Create new charging session in database
                var session = new Database.EVCDTO.ChargingSession
                {
                    RecId = Guid.NewGuid().ToString(),
                    UserId = userId,
                    TransactionId = transactionId,
                    ChargingGunId = request.ChargingGunId,
                    ChargingStationID = request.ChargingStationId,
                    StartMeterReading = meterStart.ToString("F2"),
                    EndMeterReading = "0",
                    EnergyTransmitted = "0",
                    StartTime = startTime,
                    EndTime = DateTime.MinValue,
                    ChargingSpeed = "0",
                    ChargingTariff = tariffToUse,
                    ChargingTotalFee = "0",
                    Active = 1,
                    CreatedOn = DateTime.UtcNow,
                    UpdatedOn = DateTime.UtcNow,
                    // Session Limits
                    EnergyLimit = request.EnergyLimit,
                    CostLimit = request.CostLimit,
                    TimeLimit = request.TimeLimit,
                    BatteryIncreaseLimit = request.BatteryIncreaseLimit,
                    StartSource = Database.Autocharge.StartSourceApp
                };

                _dbContext.ChargingSessions.Add(session);
                try
                {
                    await _dbContext.SaveChangesAsync();
                }
                catch (DbUpdateException dbEx)
                {
                    // IX_ChargingSessions_TransactionId_Active: another request (e.g. on another
                    // instance) linked this transaction between our poll and this save.
                    _dbContext.Entry(session).State = EntityState.Detached;
                    bool alreadyClaimed = await _dbContext.ChargingSessions
                        .AnyAsync(s => s.TransactionId == transactionId && s.Active == 1);
                    if (!alreadyClaimed)
                        throw;

                    _logger.LogWarning(dbEx, $"StartChargingSession: Transaction {transactionId} is already linked to another session; not creating a duplicate.");
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "This charge has already been started from another request. Please check your active sessions."
                    });
                }
                var socResult = await GetCachedSoC(ocppTransaction.ChargePointId, request.ConnectorId, maxAgeMinutes: 2);
                // A reading tagged with a different (previous) transaction is the last car's final SoC, not ours.
                // Readings with no transaction (pre-start MeterValues) are fine to use.
                bool socFromOtherTransaction = socResult.TransactionId.HasValue && socResult.TransactionId.Value > 0 &&
                                               socResult.TransactionId.Value != transactionId;
                if (socFromOtherTransaction)
                {
                    _logger.LogWarning("StartChargingSession => Ignoring cached SoC {0}% from previous TransactionId={1} (new TransactionId={2})",
                        socResult.SoC, socResult.TransactionId, transactionId);
                }
                if (socResult.Success && socResult.SoC.HasValue && !socFromOtherTransaction)
                {
                    session.SoCStart = socResult.SoC.Value;
                    session.SoCLastUpdate = socResult.Timestamp;
                    await _dbContext.SaveChangesAsync();

                    _logger.LogInformation("StartChargingSession => Initial SoC captured: {0}% at {1}",
                        socResult.SoC.Value, socResult.Timestamp);
                }
                else
                {
                    _logger.LogInformation("StartChargingSession => No recent SoC data available for initial capture");
                }

                _logger.LogInformation($"Charging session started: {session.RecId} (Transaction: {transactionId}) for user {userId} at station {request.ChargingStationId}");

                // Autocharge: link the car on this connector to the user's vehicle. Never fails the start.
                AutochargeLinker.LinkResult autochargeResult = null;
                if (request.EnableAutocharge == true)
                {
                    autochargeResult = await TryEnableAutochargeAsync(userId, request.VehicleId, session,
                        chargePoint.ChargePointId, request.ConnectorId, startTime);
                }

                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = $"Charging session started successfully. OCPP Status: {ocppResult.Message}",
                    Data = new
                    {
                        Session = await MapToChargingSessionDto(session),
                        Autocharge = autochargeResult == null ? null : new
                        {
                            Linked = autochargeResult.Success,
                            autochargeResult.Message
                        },
                        TransactionId = transactionId,
                        MeterStart = meterStart,
                        MeterSource = meterSource,
                        Tariff = session.ChargingTariff,
                        StartTime = startTime,
                        BatteryStateOfCharge = new
                        {
                            StartSoC = session.SoCStart.HasValue ? Math.Round(session.SoCStart.Value, 1) : (double?)null,
                            EndSoC = (double?)null,
                            CurrentSoC = session.SoCStart.HasValue ? Math.Round(session.SoCStart.Value, 1) : (double?)null,
                            SoCGain = (double?)null,
                            LastUpdate = session.SoCLastUpdate,
                            Unit = "%",
                            IsRealtime = session.SoCStart.HasValue,
                            DataSource = session.SoCStart.HasValue ? "OCPP Server Cache (Live)" : "Not Available"
                        },
                        Recommendation = meterSource == "OCPP Transaction"
            ? "Meter reading from authoritative OCPP transaction"
            : meterSource == "Connector Real-time"
                ? "Using real-time connector meter (transaction not immediately available)"
                : "Warning: No meter data available. Check charge point connection."
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error starting charging session");
                return Ok(new ChargingSessionResponseDto
                {
                    Success = false,
                    Message = "An error occurred while starting the charging session"
                });
            }
        }

        /// <summary>
        /// Autocharge learning: links the MAC the charger reported for the car on this connector to the
        /// user's vehicle (the chosen one, else their default or only vehicle).
        /// </summary>
        private async Task<AutochargeLinker.LinkResult> TryEnableAutochargeAsync(string userId, string vehicleId,
            Database.EVCDTO.ChargingSession session, string chargePointId, int connectorId, DateTime transactionStartUtc)
        {
            try
            {
                var vehicles = await _dbContext.UserVehicles
                    .Where(v => v.UserId == userId && v.Active == 1)
                    .ToListAsync();
                var vehicle = !string.IsNullOrEmpty(vehicleId)
                    ? vehicles.FirstOrDefault(v => v.RecId == vehicleId)
                    : vehicles.FirstOrDefault(v => v.DefaultConfig == 1) ?? (vehicles.Count == 1 ? vehicles[0] : null);
                if (vehicle == null)
                {
                    return new AutochargeLinker.LinkResult(false, string.IsNullOrEmpty(vehicleId)
                        ? "Add your vehicle (or choose a default one) to set up Autocharge."
                        : "Vehicle not found.");
                }

                // The charger sends the MAC when the car is plugged in, shortly before the app start.
                // The OCPP server clears it when the connector is free again; the window guards against a
                // missed Available leaving an earlier car's MAC behind.
                int windowMinutes = _config.GetValue<int>("Autocharge:LinkWindowMinutes", 15);
                string mac = await AutochargeLinker.ReadConnectorMacAsync(_dbContext, chargePointId, connectorId,
                    transactionStartUtc.AddMinutes(-windowMinutes));
                if (mac == null)
                {
                    _logger.LogInformation("Autocharge: no vehicle MAC reported on {ChargePointId}/{ConnectorId} for session {SessionId}",
                        chargePointId, connectorId, session.RecId);
                    return new AutochargeLinker.LinkResult(false,
                        "Your car didn't share its vehicle ID with this charger, so Autocharge can't be set up here. Not every car and charger supports it.");
                }

                var result = await AutochargeLinker.LinkAsync(_dbContext, _config, vehicle, mac);
                if (result.Success)
                {
                    session.VehicleId ??= vehicle.RecId;
                    await _dbContext.SaveChangesAsync();

                    // Hand-over from another account: tell the previous owner (never throws)
                    foreach (var previous in result.TakenFrom)
                    {
                        _logger.LogWarning("Autocharge: MAC {Mac} handed over from vehicle {OldVehicleId} (user {OldUserId}) to vehicle {VehicleId} (user {UserId})",
                            mac, previous.RecId, previous.UserId, vehicle.RecId, userId);
                        await _notifications.NotifyAutochargeMovedAsync(previous, mac, byAdmin: false);
                    }
                }

                _logger.LogInformation("Autocharge: link MAC {Mac} to vehicle {VehicleId} of user {UserId} (session {SessionId}) => {Success}: {Message}",
                    mac, vehicle.RecId, userId, session.RecId, result.Success, result.Message);
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Autocharge: error linking vehicle for user {UserId} (session {SessionId})", userId, session.RecId);
                return new AutochargeLinker.LinkResult(false, "Autocharge couldn't be set up right now. Please try again on your next charge.");
            }
        }

        /// <summary>
        /// End an active charging session
        /// </summary>
        [HttpPost("end-charging-session")]
        [Authorize]
        public async Task<IActionResult> EndChargingSession([FromBody] EndChargingSessionRequestDto request)
        {
            try
            {
                double? socGain = null;

                if (!ModelState.IsValid)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                var session = await _dbContext.ChargingSessions
                    .FirstOrDefaultAsync(s => s.RecId == request.SessionId && s.Active == 1);

                if (session == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charging session not found or already ended"
                    });
                }

                if (session.EndTime != DateTime.MinValue)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charging session already ended"
                    });
                }

                // One stop per session at a time (double tap, retry, second tab); released when this request ends
                using var endGuard = InProgressGuard.TryAcquire($"end:{session.RecId}");
                if (endGuard == null)
                {
                    _logger.LogWarning($"EndChargingSession: Blocked — session {session.RecId} is already being stopped");
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "This session is already being stopped. Please wait a moment."
                    });
                }

                // Verify user exists
                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == session.UserId && u.Active == 1);
                if (user == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "User not found or inactive"
                    });
                }

                // Get charging station and charge point details
                var chargingStation = await _dbContext.ChargingStations
                    .FirstOrDefaultAsync(cs => cs.RecId == session.ChargingStationID);

                if (chargingStation == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charging station not found"
                    });
                }

                var chargePoint = await _dbContext.ChargePoints
                    .FirstOrDefaultAsync(cp => cp.ChargePointId == chargingStation.ChargingPointId);

                if (chargePoint == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charge point not found"
                    });
                }

                // Extract connector ID from charging gun ID
                int connectorId = 1;
                var chargingGun = _dbContext.ChargingGuns.FirstOrDefault(g => g.ChargingStationId == chargingStation.RecId
                    && g.RecId == session.ChargingGunId && g.Active == 1);

                connectorId = Convert.ToInt32(chargingGun.ConnectorId);

                // Get real-time connector status BEFORE calling stop transaction
                var connectorStatus = await _dbContext.ConnectorStatuses
                    .FirstOrDefaultAsync(cs => cs.ChargePointId == chargePoint.ChargePointId
                        && cs.ConnectorId == connectorId && cs.Active == 1);

                double realtimeMeterReading = 0;
                DateTime? realtimeMeterTime = null;

                if (connectorStatus != null && connectorStatus.LastMeter.HasValue)
                {
                    realtimeMeterReading = connectorStatus.LastMeter.Value;
                    realtimeMeterTime = connectorStatus.LastMeterTime;
                    _logger.LogInformation($"Real-time meter from connector: {realtimeMeterReading:F3} kWh at {realtimeMeterTime}");
                }

                // Call OCPP server to stop transaction
                var ocppResult = await CallOCPPStopTransaction(
                    chargePoint.ChargePointId,
                    connectorId,
                    session.TransactionId);

                // The OCPP server reports when the transaction was already closed: the charger ended
                // it (EV unplugged / stopped at charger) and the app is only closing the session.
                bool chargerAlreadyStopped = ocppResult.Status == "NoOpenTransaction" || ocppResult.Status == "Superseded";

                // Wait for transaction to be updated in database
                await Task.Delay(1000);

                // The charger did not confirm the stop (timeout / rejected / offline / error). Closing and billing
                // now would use a stale meter while the car may keep charging unbilled — keep the session open.
                // Once the charger reports the stop, the session-limit monitor (check 2) closes and bills it from
                // the transaction's real final meter reading.
                if (!ocppResult.Success && !chargerAlreadyStopped && session.TransactionId.HasValue)
                {
                    bool transactionStoppedInDb = await _dbContext.Transactions
                        .AsNoTracking()
                        .AnyAsync(t => t.TransactionId == session.TransactionId.Value && t.StopTime.HasValue);

                    if (!transactionStoppedInDb)
                    {
                        _logger.LogWarning($"EndChargingSession: charger did not confirm stop for session {session.RecId} (Txn {session.TransactionId}): {ocppResult.Status} - {ocppResult.Message}. Session left open.");
                        return Ok(new ChargingSessionResponseDto
                        {
                            Success = false,
                            Message = "We couldn't confirm the stop with the charger. Your session is still active — please try again, or stop charging at the charger / unplug. It will be closed and billed automatically once the charger reports the stop."
                        });
                    }

                    _logger.LogInformation($"EndChargingSession: stop not confirmed ({ocppResult.Status}) but transaction {session.TransactionId} is already stopped in the DB — closing session.");
                    chargerAlreadyStopped = true;
                }
                else if (!ocppResult.Success)
                {
                    _logger.LogWarning($"OCPP stop transaction failed: {ocppResult.Message}. Continuing with database update.");
                }

                // Get actual meter readings - use multiple sources for accuracy
                double startReading = 0;
                double endReading = 0;
                DateTime actualStartTime = session.StartTime;
                DateTime actualEndTime = DateTime.UtcNow;

                // Priority 1: OCPP Transaction (most authoritative after stop)
                if (session.TransactionId.HasValue)
                {
                    var transaction = await _dbContext.Transactions
                        .FirstOrDefaultAsync(t => t.TransactionId == session.TransactionId.Value);

                    if (transaction != null)
                    {
                        startReading = transaction.MeterStart;
                        endReading = transaction.MeterStop ?? endReading;
                        actualStartTime = transaction.StartTime;
                        actualEndTime = transaction.StopTime ?? DateTime.UtcNow;

                        _logger.LogInformation($"Using OCPP transaction data: Start={startReading:F3}, Stop={endReading:F3}");
                    }
                    else
                    {
                        _logger.LogWarning($"Transaction {session.TransactionId} not found in database");
                    }
                }

                // Priority 2: If transaction stop meter not available, use real-time connector meter
                if (endReading == 0 && realtimeMeterReading > 0)
                {
                    endReading = realtimeMeterReading;
                    if (realtimeMeterTime.HasValue)
                    {
                        actualEndTime = realtimeMeterTime.Value;
                    }
                    _logger.LogInformation($"Using real-time connector meter: {endReading:F3} kWh");
                }

                // Priority 3: Fallback to session/manual readings
                if (startReading == 0 && double.TryParse(session.StartMeterReading, out double sessionStart))
                {
                    startReading = sessionStart;
                    _logger.LogInformation($"Using session start meter: {startReading:F3} kWh");
                }

                if (endReading == 0 && double.TryParse(request.EndMeterReading, out double manualEnd))
                {
                    endReading = manualEnd;
                    _logger.LogInformation($"Using manual end meter: {endReading:F3} kWh");
                }

                // Validate meter readings
                if (endReading < startReading)
                {
                    _logger.LogError($"Invalid meter readings: End ({endReading}) < Start ({startReading}). Setting to start value.");
                    endReading = startReading;
                }

                var socResult = await GetCachedSoC(chargingStation.ChargingPointId, int.Parse(chargingGun.ConnectorId), maxAgeMinutes: 5);
                if (socResult.Success && socResult.SoC.HasValue)
                {
                    session.SoCEnd = socResult.SoC.Value;
                    session.SoCLastUpdate = socResult.Timestamp;

                    // Calculate SoC gain if we have both start and end
                    if (session.SoCStart.HasValue)
                    {
                        socGain = session.SoCEnd.Value - session.SoCStart.Value;
                        _logger.LogInformation("EndChargingSession => SoC Gain: {0}% (Start: {1}%, End: {2}%)",
                            socGain, session.SoCStart.Value, session.SoCEnd.Value);
                    }

                    // Clear cache after capturing
                    await ClearCachedSoC(chargingStation.ChargingPointId, int.Parse(chargingGun.ConnectorId));
                }
                else
                {
                    _logger.LogInformation("EndChargingSession => No recent SoC data available for final capture");
                }

                // Bill at the tariff locked in when the session started (what the customer saw), same as the
                // automatic closes; the gun's current tariff is only a fallback for sessions without one.
                double tariff = 0;
                if (double.TryParse(session.ChargingTariff, out double sessionTariff) && sessionTariff > 0)
                {
                    tariff = sessionTariff;
                    _logger.LogInformation($"Using tariff locked at session start: ₹{tariff:F2}/kWh");
                }
                else if (chargingGun != null && !string.IsNullOrEmpty(chargingGun.ChargerTariff) &&
                    double.TryParse(chargingGun.ChargerTariff, out double gunTariff))
                {
                    tariff = gunTariff;
                    _logger.LogWarning($"Session {session.RecId} has no start tariff; using current gun tariff: ₹{tariff:F2}/kWh");
                }

                // Update session with end details
                session.EndTime = actualEndTime;
                session.StopReason = chargerAlreadyStopped ? SessionStopReasons.ChargerEnded : SessionStopReasons.AppStop;
                session.StopReasonDetail = chargerAlreadyStopped ? "The charger had already stopped when the app closed the session." : null;
                session.EndMeterReading = endReading.ToString("F3");
                session.StartMeterReading = startReading.ToString("F3");

                decimal totalFee = 0;
                double energyTransmitted = Math.Max(0, endReading - startReading);

                session.EnergyTransmitted = energyTransmitted.ToString("F3");

                // Calculate total fee based on tariff and energy
                totalFee = (decimal)(energyTransmitted * tariff * 1.18);
                session.ChargingTariff = tariff.ToString("F2");
                session.ChargingTotalFee = totalFee.ToString("F2");

                // The same OCPP transaction was already billed on another session (duplicate sessions
                // from racing start requests) — close this one at ₹0 so the charge is billed once.
                string billedDuplicateOf = await FindSessionAlreadyBilledForTransactionAsync(session);
                if (billedDuplicateOf != null)
                {
                    _logger.LogWarning($"EndChargingSession: Session {session.RecId} shares OCPP transaction {session.TransactionId} with already-billed session {billedDuplicateOf}. Closing without charge.");
                    totalFee = 0;
                    energyTransmitted = 0;
                    session.EnergyTransmitted = "0.000";
                    session.ChargingTotalFee = "0.00";
                    session.StopReason = SessionStopReasons.SystemClosed;
                    session.StopReasonDetail = $"Duplicate of session {billedDuplicateOf} (OCPP transaction {session.TransactionId}); not billed.";
                }

                // Calculate charging speed (kW)
                var duration = actualEndTime - actualStartTime;
                // Only calculate charging speed if duration is positive
                if (duration.TotalSeconds > 0 && duration.TotalHours > 0)
                {
                    double chargingSpeed = energyTransmitted / duration.TotalHours;
                    session.ChargingSpeed = chargingSpeed.ToString("F2");
                }
                else if (duration.TotalSeconds <= 0)
                {
                    _logger.LogWarning($"Negative or zero duration detected for session {session.RecId}. Start: {actualStartTime}, End: {actualEndTime}");
                    session.ChargingSpeed = "0";
                }

                // Update charging gun meter reading
                if (chargingGun != null)
                {
                    chargingGun.ChargerMeterReading = endReading.ToString("F3");
                    chargingGun.UpdatedOn = DateTime.UtcNow;
                }

                // Guard against duplicate billing — if a debit already exists for this session, do not charge again
                var existingCharge = await _dbContext.WalletTransactionLogs
                    .FirstOrDefaultAsync(w => w.ChargingSessionId == session.RecId &&
                                             w.TransactionType == "Debit" &&
                                             w.Active == 1);

                if (existingCharge != null)
                {
                    _logger.LogWarning($"EndChargingSession: Duplicate charge prevented for session {session.RecId}. A debit of ₹{totalFee:F2} was already recorded.");
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "This session has already been billed. Duplicate charge prevented. Please contact support if you believe this is an error."
                    });
                }

                // Charging payment: posted against the balance read under the user's wallet lock, saved together
                // with the session close in one transaction (WalletLedger).
                var walletTransaction = new Database.EVCDTO.WalletTransactionLog
                {
                    TransactionType = "Debit",
                    ChargingSessionId = session.RecId,
                    AdditionalInfo1 = billedDuplicateOf != null
                        ? $"Duplicate session, not billed — already billed on session {billedDuplicateOf} (OCPP Txn: {session.TransactionId})"
                        : $"Charging at {chargingStation.ChargingPointId} (OCPP Txn: {session.TransactionId})",
                    AdditionalInfo2 = $"Energy: {energyTransmitted:F3} kWh @ ₹{tariff:F2}/kWh = ₹{totalFee:F2}",
                    AdditionalInfo3 = $"Meter: {startReading:F3} → {endReading:F3} kWh | Duration: {duration.TotalMinutes:F0}min"
                };

                session.UpdatedOn = DateTime.UtcNow;
                decimal previousBalance;
                decimal newBalance;
                try
                {
                    await WalletLedger.PostAsync(_dbContext, session.UserId, -totalFee, walletTransaction);
                    previousBalance = decimal.Parse(walletTransaction.PreviousCreditBalance);
                    newBalance = decimal.Parse(walletTransaction.CurrentCreditBalance);

                    if (newBalance < 0)
                    {
                        _logger.LogWarning($"User {session.UserId} balance went negative. Previous: ₹{previousBalance:F2}, Fee: ₹{totalFee:F2}, New: ₹{newBalance:F2}");
                    }
                }
                catch (DbUpdateException dbEx)
                {
                    // IX_WalletTransactionLogs_SessionDebit: another request/instance billed this session between our
                    // check above and this save. Nothing from this request was saved (single SaveChanges).
                    bool billedElsewhere = await _dbContext.WalletTransactionLogs.AsNoTracking()
                        .AnyAsync(w => w.ChargingSessionId == session.RecId && w.TransactionType == "Debit" &&
                                       w.Active == 1 && w.RecId != walletTransaction.RecId);
                    if (!billedElsewhere)
                        throw;

                    _logger.LogWarning(dbEx, $"EndChargingSession: Session {session.RecId} was billed concurrently. Duplicate charge prevented.");
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "This session has already been ended and billed."
                    });
                }

                _logger.LogInformation($"Charging session ended: {session.RecId} (Txn: {session.TransactionId}). Energy: {energyTransmitted:F3}kWh, Fee: ₹{totalFee:F2}, Balance: ₹{newBalance:F2}");

                // Session closed and billed: tray item + session summary email (never throws)
                await _notifications.NotifySessionCompletedAsync(session.RecId);

                // Calculate SoC gain for response
                if (session.SoCStart.HasValue && session.SoCEnd.HasValue)
                {
                    socGain = session.SoCEnd.Value - session.SoCStart.Value;
                }

                // Build success message
                string successMessage = $"Charging session ended successfully. ₹{totalFee:F2} debited.";
                if (newBalance < 0)
                {
                    successMessage += $" Information: Your balance is now negative (₹{newBalance:F2}). Please recharge your wallet.";
                }
                successMessage += $" OCPP: {ocppResult.Message}";

                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = successMessage,
                    Data = new
                    {
                        Session = await MapToChargingSessionDto(session),
                        TransactionId = session.TransactionId,
                        EnergyConsumed = energyTransmitted,
                        Cost = totalFee,
                        MeterStart = startReading,
                        MeterStop = endReading,
                        Duration = duration.TotalMinutes,
                        ChargingSpeed = session.ChargingSpeed,
                        BatteryStateOfCharge = new
                        {
                            StartSoC = session.SoCStart.HasValue ? Math.Round(session.SoCStart.Value, 1) : (double?)null,
                            EndSoC = session.SoCEnd.HasValue ? Math.Round(session.SoCEnd.Value, 1) : (double?)null,
                            CurrentSoC = session.SoCEnd.HasValue ? Math.Round(session.SoCEnd.Value, 1) : (double?)null,
                            SoCGain = socGain.HasValue ? Math.Round(socGain.Value, 1) : (double?)null,
                            LastUpdate = session.SoCLastUpdate,
                            Unit = "%",
                            IsRealtime = false,
                            DataSource = session.SoCEnd.HasValue ? "Database (Historical)" : "Not Available"
                        },
                        DataSource = new
                        {
                            TransactionUsed = session.TransactionId.HasValue,
                            ConnectorMeterUsed = realtimeMeterReading > 0 && endReading == realtimeMeterReading,
                            ManualMeterUsed = !string.IsNullOrEmpty(request.EndMeterReading) && endReading.ToString("F3") == request.EndMeterReading,
                            ConnectorMeterValue = realtimeMeterReading > 0 ? $"{realtimeMeterReading:F3} kWh" : "Not available",
                            ConnectorMeterTime = realtimeMeterTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "N/A"
                        },
                        WalletTransaction = new
                        {
                            TransactionId = walletTransaction.RecId,
                            PreviousBalance = previousBalance,
                            AmountDebited = totalFee,
                            NewBalance = newBalance
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error ending charging session");
                return Ok(new ChargingSessionResponseDto
                {
                    Success = false,
                    Message = "An error occurred while ending the charging session"
                });
            }
        }

        /// <summary>
        /// Get charging gun status
        /// </summary>
        [HttpGet("charging-gun-status/{chargingGunId}")]
        public async Task<IActionResult> GetChargingGunStatus(string chargingGunId)
        {
            try
            {
                var status = await _gunStatusSyncService.SyncGunStatusAsync(chargingGunId);

                if (status == null)
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charging gun not found or inactive"
                    });

                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = status.IsOnline
                        ? "Charging gun status retrieved successfully"
                        : "Charging gun is offline",
                    Data = status
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving charging gun status");
                return Ok(new ChargingSessionResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving charging gun status"
                });
            }
        }

        /// <summary>
        /// Get comprehensive charging session details with real-time data for active sessions
        /// </summary>
        [HttpGet("charging-session-details/{sessionId}")]
        [Authorize]
        public async Task<IActionResult> GetChargingSessionDetails(string sessionId)
        {
            try
            {
                var session = await _dbContext.ChargingSessions
                    .FirstOrDefaultAsync(s => s.RecId == sessionId);

                if (session == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charging session not found"
                    });
                }

                var sessionDto = await MapToChargingSessionDto(session);

                // Get charging station and charging gun details
                var chargingStation = await _dbContext.ChargingStations
                    .FirstOrDefaultAsync(cs => cs.RecId == session.ChargingStationID);

                Database.EVCDTO.ChargingGuns chargingGun = null;
                Database.EVCDTO.ChargerTypeMaster chargerType = null;
                double actualTariff = 0;
                string powerOutput = null;

                if (chargingStation != null)
                {
                    // Find the charging gun used in this session
                    chargingGun = await _dbContext.ChargingGuns
                        .FirstOrDefaultAsync(g => g.ChargingStationId == chargingStation.RecId
                            && g.RecId == session.ChargingGunId && g.Active == 1);

                    if (chargingGun != null)
                    {
                        // Get charger type details
                        if (!string.IsNullOrEmpty(chargingGun.ChargerTypeId))
                        {
                            chargerType = await _dbContext.ChargerTypeMasters
                                .FirstOrDefaultAsync(ct => ct.RecId == chargingGun.ChargerTypeId && ct.Active == 1);
                        }

                        // Gun's current tariff: only a fallback (below)
                        if (!string.IsNullOrEmpty(chargingGun.ChargerTariff) &&
                            double.TryParse(chargingGun.ChargerTariff, out double gunTariff))
                        {
                            actualTariff = gunTariff;
                        }

                        powerOutput = chargingGun.PowerOutput;
                    }
                }

                // The session is billed at the tariff locked in at start, so show that one
                if (double.TryParse(session.ChargingTariff, out double sessionTariff) && sessionTariff > 0)
                {
                    actualTariff = sessionTariff;
                }

                // Get user vehicle details for SOC calculation
                var userVehicle = await _dbContext.UserVehicles
                    // The vehicle picked for this session, else the user's default one
                    .Where(v => v.UserId == session.UserId && (!string.IsNullOrEmpty(session.VehicleId) ? v.RecId == session.VehicleId : v.DefaultConfig == 1) && v.Active == 1)
                    .FirstOrDefaultAsync();

                double? batteryCapacity = null;
                string batteryCapacityUnit = null;
                string vehicleModel = null;
                string vehicleManufacturer = null;

                if (userVehicle != null)
                {
                    // Get battery capacity
                    if (!string.IsNullOrEmpty(userVehicle.BatteryCapacityId))
                    {
                        var batteryCapacityMaster = await _dbContext.BatteryCapacityMasters
                            .FirstOrDefaultAsync(bc => bc.RecId == userVehicle.BatteryCapacityId && bc.Active == 1);

                        if (batteryCapacityMaster != null &&
                            double.TryParse(batteryCapacityMaster.BatteryCapcacity, out double capacity))
                        {
                            batteryCapacity = capacity;
                            batteryCapacityUnit = batteryCapacityMaster.BatteryCapcacityUnit;
                        }
                    }

                    // Get vehicle details
                    if (!string.IsNullOrEmpty(userVehicle.CarModelID))
                    {
                        var evModel = await _dbContext.EVModelMasters
                            .FirstOrDefaultAsync(ev => ev.RecId == userVehicle.CarModelID && ev.Active == 1);

                        if (evModel != null)
                        {
                            vehicleModel = evModel.ModelName;

                            if (!string.IsNullOrEmpty(evModel.ManufacturerId))
                            {
                                var manufacturer = await _dbContext.CarManufacturerMasters
                                    .FirstOrDefaultAsync(m => m.RecId == evModel.ManufacturerId && m.Active == 1);
                                vehicleManufacturer = manufacturer?.ManufacturerName;
                            }
                        }
                    }
                }

                // Initialize variables for real-time data
                double meterStart = 0;
                double meterCurrent = 0;
                double energyConsumed = 0;
                double calculatedCost = 0;
                double averageChargingSpeed = 0;
                double peakChargingSpeed = 0;
                string status = "Unknown";
                DateTime actualStartTime = session.StartTime;
                DateTime? actualEndTime = session.EndTime == DateTime.MinValue ? null : session.EndTime;
                bool isActiveSession = session.EndTime == DateTime.MinValue;

                // Get real-time connector meter reading for active sessions
                double? realtimeConnectorMeter = null;
                if (isActiveSession && chargingStation != null)
                {
                    int connectorId = 1;
                    connectorId = Convert.ToInt32(chargingGun.ConnectorId);

                    var connectorStatus = await _dbContext.ConnectorStatuses
                        .FirstOrDefaultAsync(cs => cs.ChargePointId == chargingStation.ChargingPointId
                            && cs.ConnectorId == connectorId && cs.Active == 1);

                    if (connectorStatus != null && connectorStatus.LastMeter.HasValue)
                    {
                        realtimeConnectorMeter = connectorStatus.LastMeter.Value;
                        _logger.LogInformation($"Fetched real-time connector meter for active session {sessionId}: {realtimeConnectorMeter:F3} kWh");
                    }
                }

                // Get real-time data from OCPP transaction if available
                if (session.TransactionId.HasValue)
                {
                    var transaction = await _dbContext.Transactions
                        .FirstOrDefaultAsync(t => t.TransactionId == session.TransactionId.Value);

                    if (transaction != null)
                    {
                        meterStart = transaction.MeterStart;

                        // For active sessions, use real-time connector meter if available
                        if (isActiveSession && realtimeConnectorMeter.HasValue)
                        {
                            meterCurrent = realtimeConnectorMeter.Value;
                            _logger.LogInformation($"Using real-time connector meter for active session: {meterCurrent:F3} kWh");
                        }
                        else if (transaction.StopTime.HasValue)
                        {
                            // Completed session - use transaction MeterStop
                            meterCurrent = transaction.MeterStop ?? transaction.MeterStart;
                        }
                        else
                        {
                            // Active session but no real-time meter - fallback to MeterStart
                            meterCurrent = transaction.MeterStart;
                            _logger.LogWarning($"No real-time meter available for active session {sessionId}. Using MeterStart.");
                        }

                        actualStartTime = transaction.StartTime;

                        if (transaction.StopTime.HasValue)
                        {
                            actualEndTime = transaction.StopTime.Value;
                            status = "Completed";
                        }
                        else
                        {
                            status = isActiveSession ? "Charging" : "Completed";
                        }

                        energyConsumed = Math.Max(0, meterCurrent - meterStart);
                        calculatedCost = energyConsumed * actualTariff;

                        var elapsedTime = (actualEndTime ?? DateTime.UtcNow) - actualStartTime;
                        if (elapsedTime.TotalHours > 0)
                        {
                            averageChargingSpeed = energyConsumed / elapsedTime.TotalHours;
                        }

                        if (isActiveSession)
                        {
                            _logger.LogInformation($"Real-time update for session {sessionId}: {energyConsumed:F2} kWh consumed, ₹{calculatedCost:F2} estimated");
                        }
                    }
                    else
                    {
                        // Transaction not found, use session data and real-time meter
                        if (double.TryParse(session.StartMeterReading, out meterStart))
                        {
                            meterCurrent = meterStart;
                        }

                        // For active sessions, try to use real-time connector meter
                        if (isActiveSession && realtimeConnectorMeter.HasValue)
                        {
                            meterCurrent = realtimeConnectorMeter.Value;
                            energyConsumed = Math.Max(0, meterCurrent - meterStart);
                            calculatedCost = energyConsumed * actualTariff;
                            _logger.LogInformation($"Using real-time connector meter (no transaction): {meterCurrent:F3} kWh");
                        }
                        else if (double.TryParse(session.EndMeterReading, out double endReading))
                        {
                            meterCurrent = endReading;
                            energyConsumed = Math.Max(0, endReading - meterStart);
                            calculatedCost = energyConsumed * actualTariff;
                        }

                        status = isActiveSession ? "Pending" : "Completed";
                    }
                }
                else
                {
                    // No transaction ID, use session data and real-time meter
                    if (double.TryParse(session.StartMeterReading, out meterStart))
                    {
                        meterCurrent = meterStart;
                    }

                    // For active sessions, try to use real-time connector meter
                    if (isActiveSession && realtimeConnectorMeter.HasValue)
                    {
                        meterCurrent = realtimeConnectorMeter.Value;
                        energyConsumed = Math.Max(0, meterCurrent - meterStart);
                        calculatedCost = energyConsumed * actualTariff;
                        _logger.LogInformation($"Using real-time connector meter (no transaction ID): {meterCurrent:F3} kWh");
                    }
                    else if (double.TryParse(session.EndMeterReading, out double endReading) && endReading > 0)
                    {
                        meterCurrent = endReading;
                        energyConsumed = Math.Max(0, endReading - meterStart);
                        calculatedCost = energyConsumed * actualTariff;
                    }

                    status = isActiveSession ? "Pending" : "Completed";
                }

                // Calculate SOC change if battery capacity is available
                double? socChange = null;
                double? socChangePercentage = null;
                double? estimatedRange = null;
                var duration = (actualEndTime ?? DateTime.UtcNow) - actualStartTime;

                // Handle negative durations - set to zero if negative
                if (duration.TotalSeconds < 0)
                {
                    duration = TimeSpan.Zero;
                    _logger.LogWarning($"Negative duration detected for session {sessionId}. Setting duration to zero.");
                }


                double? currentSoC = null;
                DateTime? currentSoCTime = null;
                if (isActiveSession && chargingGun.ConnectorId != null)
                {
                    var socResult = await GetCachedSoC(chargingStation.ChargingPointId, Convert.ToInt32(chargingGun.ConnectorId), maxAgeMinutes: 5);
                    if (socResult.Success && socResult.SoC.HasValue)
                    {
                        currentSoC = socResult.SoC.Value;
                        currentSoCTime = socResult.Timestamp;
                        _logger.LogTrace("GetChargingSessionDetails => Real-time SoC: {0}% at {1}", currentSoC, currentSoCTime);
                    }
                }

                // Calculate SoC gain
                double? socGain = null;
                if (session.SoCStart.HasValue && (session.SoCEnd.HasValue || currentSoC.HasValue))
                {
                    double endValue = session.SoCEnd ?? currentSoC.Value;
                    socGain = endValue - session.SoCStart.Value;
                }
                else if (!session.SoCStart.HasValue && currentSoC.HasValue)
                {
                    session.SoCStart = currentSoC;
                }

                // Battery impact: the SoC the car reported when there is one, else energy ÷ capacity (ignores losses)
                if (batteryCapacity.HasValue && batteryCapacity.Value > 0 && energyConsumed > 0)
                {
                    socChangePercentage = socGain.HasValue && socGain.Value > 0
                        ? socGain.Value
                        : (energyConsumed / batteryCapacity.Value) * 100;
                    socChange = batteryCapacity.Value * socChangePercentage.Value / 100;
                    estimatedRange = socChange.Value * 4.5;   // ~4.5 km per kWh stored
                }

                // Charging efficiency = energy that reached the battery (capacity × SoC gain) ÷ energy metered by the
                // charger. Needs real SoC readings: SoC is whole percents, so small gains are too coarse, and a value
                // outside 50–100% means the vehicle's battery capacity on file doesn't match the car.
                double? chargingEfficiency = null;
                if (batteryCapacity.HasValue && batteryCapacity.Value > 0 &&
                    socGain.HasValue && socGain.Value >= 5 && energyConsumed >= 1)
                {
                    double storedKwh = batteryCapacity.Value * socGain.Value / 100;
                    double efficiency = storedKwh / energyConsumed * 100;
                    if (efficiency >= 50 && efficiency <= 100)
                        chargingEfficiency = efficiency;
                }

                // Peak: the highest power the charger reported (or the steepest rise of its energy register) during
                // this session, from the meter values in MessageLog. Not the gun's rated output, which real
                // chargers routinely exceed slightly (an "11 kW" AC point delivers up to ~11.5 kW).
                double? measuredPeak = null;
                string peakSource = "Not available";
                if (chargingStation != null && chargingGun != null && int.TryParse(chargingGun.ConnectorId, out int peakConnectorId))
                {
                    try
                    {
                        var powerStats = await SessionPowerProfile.LoadAsync(_dbContext, chargingStation.ChargingPointId, peakConnectorId,
                            actualStartTime, (actualEndTime ?? DateTime.UtcNow).AddMinutes(1), session.TransactionId);
                        measuredPeak = powerStats.PeakKw;
                        if (powerStats.PeakReportedKw.HasValue && powerStats.PeakReportedKw >= (powerStats.PeakFromMeterKw ?? 0))
                            peakSource = "Charger reported";
                        else if (powerStats.PeakFromMeterKw.HasValue)
                            peakSource = "Meter readings";
                    }
                    catch (Exception peakEx)
                    {
                        _logger.LogWarning(peakEx, "GetChargingSessionDetails: could not read meter values for peak power of session {SessionId}", sessionId);
                    }
                }
                // The session-wide average can't be beaten by the peak; samples can miss the busiest stretch
                peakChargingSpeed = measuredPeak.HasValue ? Math.Max(measuredPeak.Value, averageChargingSpeed) : averageChargingSpeed;
                if (!measuredPeak.HasValue) peakSource = "No meter samples — showing average";

                var walletTransaction = new WalletTransactionDto();

                if (!isActiveSession && energyConsumed > 0)
                {
                    var walletTransactionLog = await _dbContext.WalletTransactionLogs
                        .Where(w => w.ChargingSessionId == session.RecId &&
                                    w.TransactionType == "Debit" &&
                                    w.Active == 1)
                        .OrderByDescending(w => w.CreatedOn)
                        .FirstOrDefaultAsync();

                    walletTransaction = new WalletTransactionDto
                    {
                        RecId = walletTransactionLog.RecId,
                        PreviousCreditBalance = walletTransactionLog.PreviousCreditBalance,
                        CurrentCreditBalance = walletTransactionLog.CurrentCreditBalance,
                        TransactionType = walletTransactionLog.TransactionType,
                        Amount = Math.Abs(decimal.Parse(walletTransactionLog.CurrentCreditBalance) - decimal.Parse(walletTransactionLog.PreviousCreditBalance)), // absolute amount
                        PaymentRecId = walletTransactionLog.PaymentRecId,
                        ChargingSessionId = walletTransactionLog.ChargingSessionId,
                        AdditionalInfo1 = walletTransactionLog.AdditionalInfo1,
                        AdditionalInfo2 = walletTransactionLog.AdditionalInfo2,
                        AdditionalInfo3 = walletTransactionLog.AdditionalInfo3,
                        CreatedOn = walletTransactionLog.CreatedOn
                    };

                    // Sessions ended before StopReason was recorded: infer from the debit text
                    sessionDto.StopReason ??= SessionStopReasonMapper.ForChargingSession(
                        session, walletTransactionLog.AdditionalInfo1, walletTransactionLog.AdditionalInfo3);
                }

                bool isActive = session.EndTime == DateTime.MinValue;

                // Calculate cost breakdown
                var energyCost = isActive ? calculatedCost : Convert.ToDouble(session.ChargingTotalFee)/1.18;
                var serviceFee = 0.0; // Can add service fee logic here
                var taxes = energyCost * 0.18; // Assuming 18% GST
                var totalCost = energyCost + serviceFee + taxes;

                await _dbContext.SaveChangesAsync();

                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = "Charging session details retrieved successfully",
                    Data = new
                    {
                        Session = sessionDto,
                        TransactionId = session.TransactionId,
                        Status = status,
                        IsActive = isActive,

                        // Meter Readings
                        MeterReadings = new
                        {
                            StartReading = Math.Round(meterStart, 3),
                            CurrentReading = Math.Round(meterCurrent, 3),
                            Unit = "kWh",
                            DataSource = isActiveSession && realtimeConnectorMeter.HasValue
                                ? "Real-time Connector (Live)"
                                : session.TransactionId.HasValue
                                    ? "OCPP Transaction"
                                    : "Session Data",
                            IsRealtime = isActiveSession && realtimeConnectorMeter.HasValue
                        },

                        // Energy Consumption
                        EnergyConsumption = new
                        {
                            TotalEnergy = Math.Round(energyConsumed, 3),
                            Unit = "kWh",
                            Description = $"{Math.Round(energyConsumed, 2)} kWh delivered to vehicle"
                        },

                        // State of Charge (SOC) Details
                        StateOfCharge = batteryCapacity.HasValue ? new
                        {
                            SocChange = socChange.HasValue ? Math.Round(socChange.Value, 2) : 0,
                            SocChangePercentage = socChangePercentage.HasValue ? Math.Round(socChangePercentage.Value, 1) : 0,
                            BatteryCapacity = Math.Round(batteryCapacity.Value, 1),
                            BatteryCapacityUnit = batteryCapacityUnit ?? "kWh",
                            EstimatedRangeAdded = estimatedRange.HasValue ? Math.Round(estimatedRange.Value, 0) : 0,
                            EstimatedRangeUnit = "km",
                            Description = socChangePercentage.HasValue
                                ? $"Battery charged by {Math.Round(socChangePercentage.Value, 1)}% (~{Math.Round(estimatedRange.Value, 0)} km range added)"
                                : "Battery capacity information available"
                        } : null,

                        // Vehicle Information
                        Vehicle = userVehicle != null ? new
                        {
                            Manufacturer = vehicleManufacturer,
                            Model = vehicleModel,
                            Variant = userVehicle.CarModelVariant,
                            RegistrationNumber = userVehicle.CarRegistrationNumber,
                            BatteryCapacity = batteryCapacity.HasValue ? $"{Math.Round(batteryCapacity.Value, 1)} {batteryCapacityUnit ?? "kWh"}" : "Not specified"
                        } : null,

                        // Charging Performance
                        ChargingPerformance = new
                        {
                            AverageChargingSpeed = Math.Round(averageChargingSpeed, 2),
                            PeakChargingSpeed = Math.Round(peakChargingSpeed, 2),
                            PeakSource = peakSource,
                            Unit = "kW",
                            // null = can't be measured for this session (no SoC readings / battery capacity on file)
                            ChargingEfficiency = chargingEfficiency.HasValue ? Math.Round(chargingEfficiency.Value, 1) : (double?)null,
                            EfficiencyUnit = "%",
                            Description = chargingEfficiency.HasValue
                                ? $"Average {Math.Round(averageChargingSpeed, 1)} kW over {(duration.Hours > 0 ? $"{duration.Hours}h {duration.Minutes}m" : $"{duration.Minutes}m")}; {Math.Round(chargingEfficiency.Value, 1)}% of the metered energy reached the battery (from the car's SoC readings)"
                                : $"Average {Math.Round(averageChargingSpeed, 1)} kW over {(duration.Hours > 0 ? $"{duration.Hours}h {duration.Minutes}m" : $"{duration.Minutes}m")}. Efficiency needs the car's start and end SoC and its battery capacity."
                        },

                        // Charger Information
                        ChargerDetails = chargingGun != null ? new
                        {
                            ChargerType = chargerType?.ChargerType ?? "Standard",
                            PowerOutput = powerOutput ?? "Not specified",
                            ChargerTariff = Math.Round(actualTariff, 2),
                            TariffUnit = "₹/kWh",
                            ConnectorId = chargingGun.ConnectorId,
                            ChargerStatus = chargingGun.ChargerStatus
                        } : null,

                        // Cost Breakdown
                        CostDetails = new
                        {
                            EnergyCost = Math.Round(energyCost, 2),
                            ServiceFee = Math.Round(serviceFee, 2),
                            Taxes = Math.Round(taxes, 2),
                            TotalCost = Math.Round(totalCost, 2),
                            CGST = Math.Round(taxes / 2, 2),
                            SGST = Math.Round(taxes / 2, 2),
                            Currency = "₹",
                            TariffApplied = Math.Round(actualTariff, 2),
                            TariffUnit = "₹/kWh",
                            Breakdown = $"Energy: ₹{Math.Round(energyCost, 2)} + Tax: ₹{Math.Round(taxes, 2)} = ₹{Math.Round(totalCost, 2)}"
                        },

                        // Session Timing
                        Timing = new
                        {
                            StartTime = actualStartTime,
                            EndTime = actualEndTime,
                            Duration = new
                            {
                                TotalMinutes = Math.Round(duration.TotalMinutes, 0),
                                Hours = duration.Hours,
                                Minutes = duration.Minutes,
                                TotalHours = Math.Round(duration.TotalHours, 2),
                                FormattedDuration = duration.Hours > 0
                                    ? $"{duration.Hours}h {duration.Minutes}m"
                                    : $"{duration.Minutes}m"
                            },
                            IsActive = isActive,
                            LastUpdate = DateTime.UtcNow
                        },

                        // Summary Statistics
                        Summary = new
                        {
                            EnergyDelivered = $"{Math.Round(energyConsumed, 2)} kWh",
                            SocGained = socChangePercentage.HasValue
                                ? $"{Math.Round(socChangePercentage.Value, 1)}%"
                                : "N/A",
                            RangeAdded = estimatedRange.HasValue
                                ? $"~{Math.Round(estimatedRange.Value, 0)} km"
                                : "N/A",
                            TotalCost = $"₹{Math.Round(totalCost, 2)}",
                            ChargingTime = duration.Hours > 0
                                ? $"{duration.Hours}h {duration.Minutes}m"
                                : $"{duration.Minutes}m",
                            AverageSpeed = $"{Math.Round(averageChargingSpeed, 1)} kW",
                            CostPerKwh = $"₹{Math.Round(actualTariff, 2)}"
                        },
                        BatteryStateOfCharge = new
                        {
                            StartSoC = session.SoCStart.HasValue ? Math.Round(session.SoCStart.Value, 1) : (double?)null,
                            EndSoC = session.SoCEnd.HasValue ? Math.Round(session.SoCEnd.Value, 1) : (double?)null,
                            CurrentSoC = currentSoC.HasValue ? Math.Round(currentSoC.Value, 1) : (double?)null,
                            SoCGain = socGain.HasValue ? Math.Round(socGain.Value, 1) : (double?)null,
                            LastUpdate = currentSoCTime ?? session.SoCLastUpdate,
                            Unit = "%",
                            IsRealtime = isActiveSession && currentSoC.HasValue,
                            DataSource = currentSoC.HasValue ? "OCPP Server Cache (Live)" : "Database (Historical)"
                        },
                        WalletTransaction = walletTransaction
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving charging session details");
                return StatusCode(500, new ChargingSessionResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving charging session details"
                });
            }
        }

        /// <summary>
        /// Unlock a charging connector
        /// </summary>
        [HttpPost("unlock-connector")]
        [Authorize]
        public async Task<IActionResult> UnlockConnector([FromBody] UnlockConnectorRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Verify charging station exists
                var chargingStation = await _dbContext.ChargingStations
                    .FirstOrDefaultAsync(cs => cs.RecId == request.ChargingStationId && cs.Active == 1);

                if (chargingStation == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charging station not found or inactive"
                    });
                }

                // Verify charge point exists
                var chargePoint = await _dbContext.ChargePoints
                    .FirstOrDefaultAsync(cp => cp.ChargePointId == chargingStation.ChargingPointId);

                if (chargePoint == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charge point not found"
                    });
                }

                var chargingGun = await _dbContext.ChargingGuns
                    .FirstOrDefaultAsync(cg => cg.ChargingStationId == request.ChargingStationId &&
                                               cg.ConnectorId == request.ConnectorId.ToString() &&
                                               cg.Active == 1);

                var stuckSessions = await _dbContext.ChargingSessions
    .Where(s => s.ChargingGunId == chargingGun.RecId &&
               s.ChargingStationID == request.ChargingStationId &&
               s.Active == 1 &&
               s.EndTime == DateTime.MinValue)
    .ToListAsync();

                var cleanedSessions = new System.Collections.Generic.List<string>();
                var warnings = new System.Collections.Generic.List<string>();

                // Clean up stuck sessions before unlocking
                if (stuckSessions.Any())
                {
                    _logger.LogWarning($"Found {stuckSessions.Count} stuck session(s) for connector {request.ConnectorId} at station {request.ChargingStationId}");

                    foreach (var stuckSession in stuckSessions)
                    {
                        try
                        {
                            // Mark session as force-ended
                            stuckSession.EndTime = DateTime.UtcNow;
                            stuckSession.UpdatedOn = DateTime.UtcNow;
                            stuckSession.StopReason ??= SessionStopReasons.SystemClosed;
                            stuckSession.StopReasonDetail ??= "Stuck session force-ended when the connector was unlocked.";

                            // Try to get final meter reading from transaction if available
                            if (stuckSession.TransactionId.HasValue)
                            {
                                var transaction = await _dbContext.Transactions
                                    .FirstOrDefaultAsync(t => t.TransactionId == stuckSession.TransactionId.Value);

                                if (transaction != null)
                                {
                                    double meterStop = transaction.MeterStop ?? transaction.MeterStart;
                                    stuckSession.EndMeterReading = meterStop.ToString("F2");

                                    double energyConsumed = Math.Max(0, meterStop - transaction.MeterStart);
                                    stuckSession.EnergyTransmitted = energyConsumed.ToString("F2");

                                    if (double.TryParse(stuckSession.ChargingTariff, out double tariff))
                                    {
                                        decimal fee = (decimal)(energyConsumed * tariff);
                                        stuckSession.ChargingTotalFee = fee.ToString("F2");
                                    }
                                }
                            }

                            cleanedSessions.Add(stuckSession.RecId);
                            _logger.LogInformation($"Force-ended stuck session: {stuckSession.RecId}");

                            warnings.Add($"Session {stuckSession.RecId} was automatically ended");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, $"Error cleaning up stuck session {stuckSession.RecId}");
                            warnings.Add($"Failed to clean session {stuckSession.RecId}: {ex.Message}");
                        }
                    }

                    var transactions = _dbContext.Transactions.Where(t => t.ChargePointId == chargingStation.ChargingPointId && t.ConnectorId.ToString() == chargingGun.ConnectorId && !t.StopTime.HasValue)
                            .ToList();
                    foreach (var t in transactions)
                    {
                        t.StopTime = DateTime.UtcNow;
                        t.StopReason = "Connector unlocked";
                        t.StartTagId = t.StartTagId ?? "unknown";
                    };


                    await _dbContext.SaveChangesAsync();
                }

                // Call OCPP server to unlock connector
                var ocppResult = await CallOCPPUnlockConnector(
                    chargePoint.ChargePointId,
                    request.ConnectorId);

                if (!ocppResult.Success)
                {
                    return Ok(new ChargingSessionResponseDto  // Changed from Ok to BadRequest
                    {
                        Success = false,
                        Message = ocppResult.Message,
                        Data = new
                        {
                            CleanedSessions = cleanedSessions,
                            Warnings = warnings
                        }
                    });
                }

                _logger.LogInformation($"Connector unlocked: Station {request.ChargingStationId}, Connector {request.ConnectorId}");

                var responseMessage = ocppResult.Message;
                if (cleanedSessions.Any())
                {
                    responseMessage += $". {cleanedSessions.Count} stuck session(s) automatically cleared.";
                }

                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = responseMessage,
                    Data = new
                    {
                        ChargingStationId = request.ChargingStationId,
                        ConnectorId = request.ConnectorId,
                        ChargePointId = chargePoint.ChargePointId,
                        Status = "Unlocked",
                        CleanedSessions = cleanedSessions,
                        SessionsCleared = cleanedSessions.Count,
                        Warnings = warnings
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error unlocking connector");
                return Ok(new ChargingSessionResponseDto  // Changed from Ok to StatusCode
                {
                    Success = false,
                    Message = "An error occurred while unlocking the connector"
                });
            }
        }

        /// <summary>
        /// Get all charging sessions (with optional filters)
        /// </summary>
        [HttpGet("charging-sessions")]
        [Authorize]
        public async Task<IActionResult> GetChargingSessions(
            [FromQuery] string stationId = null,
            [FromQuery] string status = null,
            [FromQuery] int pageSize = 50,
            [FromQuery] int page = 1,
            [FromQuery] bool excludeZeroEnergy = false)
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                var query = _dbContext.ChargingSessions.Where(s => s.Active == 1);
                if (excludeZeroEnergy)
                {
                    query = query.ExcludeZeroEnergy();
                }
                if (!(User.IsInRole("Administrator")))
                {
                    query = query.Where(s => s.UserId == userId);
                }

                if (!string.IsNullOrEmpty(stationId))
                {
                    query = query.Where(s => s.ChargingStationID == stationId);
                }

                if (!string.IsNullOrEmpty(status))
                {
                    if (status.Equals("active", StringComparison.OrdinalIgnoreCase))
                    {
                        query = query.Where(s => s.EndTime == DateTime.MinValue);
                    }
                    else if (status.Equals("completed", StringComparison.OrdinalIgnoreCase))
                    {
                        query = query.Where(s => s.EndTime != DateTime.MinValue);
                    }
                }

                var totalRecords = await query.CountAsync();

                // Use database aggregation for summary calculations - MUCH faster!
                var summaryData = await query.Select(s => new
                {
                    RecId = s.RecId,
                    EnergyTransmitted = s.EnergyTransmitted,
                    ChargingTotalFee = s.ChargingTotalFee,
                    StartTime = s.StartTime,
                    EndTime = s.EndTime
                }).ToListAsync();

                // Active sessions only get energy/fee when they are closed: use their running values instead of "0"
                var activeSessions = await query.AsNoTracking().Where(s => s.EndTime == DateTime.MinValue).ToListAsync();
                var liveValues = await ActiveSessionLiveValues.LoadAsync(_dbContext, activeSessions);

                double totalEnergyTransmitted = 0;
                decimal totalChargingTotalFee = 0;
                TimeSpan totalChargingTime = TimeSpan.Zero;

                foreach (var item in summaryData)
                {
                    if (liveValues.TryGetValue(item.RecId, out var live))
                    {
                        totalEnergyTransmitted += live.EnergyKwh;
                        totalChargingTotalFee += (decimal)live.FeeInr;
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(item.EnergyTransmitted) &&
                            double.TryParse(item.EnergyTransmitted, out double energy))
                        {
                            totalEnergyTransmitted += energy;
                        }

                        if (!string.IsNullOrEmpty(item.ChargingTotalFee) &&
                            decimal.TryParse(item.ChargingTotalFee, out decimal fee))
                        {
                            totalChargingTotalFee += fee;
                        }
                    }

                    if (item.EndTime != DateTime.MinValue)
                    {
                        var duration = item.EndTime - item.StartTime;
                        if (duration.TotalSeconds > 0)
                        {
                            totalChargingTime += duration;
                        }
                    }
                    else
                    {
                        var duration = DateTime.UtcNow - item.StartTime;
                        if (duration.TotalSeconds > 0)
                        {
                            totalChargingTime += duration;
                        }
                    }
                }

                // Get paginated sessions with related data in ONE query
                var pagedSessions = await query
                    .OrderByDescending(s => s.StartTime)
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize)
                    .ToListAsync();

                // Bulk load all related data to avoid N+1 queries
                var stationIds = pagedSessions.Select(s => s.ChargingStationID).Distinct().ToList();
                var stations = await _dbContext.ChargingStations
                    .Where(cs => stationIds.Contains(cs.RecId))
                    .ToDictionaryAsync(cs => cs.RecId, cs => cs);

                var hubIds = stations.Values.Select(s => s.ChargingHubId).Distinct().ToList();
                var hubs = await _dbContext.ChargingHubs
                    .Where(ch => hubIds.Contains(ch.RecId))
                    .ToDictionaryAsync(ch => ch.RecId, ch => ch);

                var gunKeys = pagedSessions.Select(s => new { s.ChargingStationID, s.ChargingGunId }).Distinct().ToList();
                var guns = await _dbContext.ChargingGuns
                    .Where(cg => stationIds.Contains(cg.ChargingStationId))
                    .ToListAsync();
                var gunsDict = guns.ToDictionary(g => $"{g.ChargingStationId}_{g.RecId}", g => g);

                var chargePointIds = stations.Values.Select(s => s.ChargingPointId).Distinct().ToList();
                var connectorStatuses = await _dbContext.ConnectorStatuses
                    .Where(cs => chargePointIds.Contains(cs.ChargePointId) && cs.Active == 1)
                    .ToListAsync();
                var connectorDict = connectorStatuses.ToDictionary(cs => $"{cs.ChargePointId}_{cs.ConnectorId}", cs => cs);

                // Map paginated sessions to DTOs using pre-loaded data
                var sessionDtos = new System.Collections.Generic.List<ChargingSessionDto>();
                foreach (var session in pagedSessions)
                {
                    liveValues.TryGetValue(session.RecId, out var live);
                    sessionDtos.Add(MapToChargingSessionDtoFast(session, stations, hubs, gunsDict, connectorDict, live));
                }

                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = "Charging sessions retrieved successfully",
                    Data = new
                    {
                        TotalRecords = totalRecords,
                        Page = page,
                        PageSize = pageSize,
                        TotalPages = (int)Math.Ceiling((double)totalRecords / pageSize),
                        Sessions = sessionDtos,
                        Summary = new
                        {
                            TotalEnergyTransmitted = Math.Round(totalEnergyTransmitted, 3),
                            TotalEnergyUnit = "kWh",
                            TotalChargingTotalFee = Math.Round(totalChargingTotalFee, 2),
                            TotalFeeUnit = "₹",
                            TotalChargingTime = new
                            {
                                TotalHours = Math.Round(totalChargingTime.TotalHours, 2),
                                TotalMinutes = Math.Round(totalChargingTime.TotalMinutes, 0),
                                FormattedDuration = totalChargingTime.Days > 0
                                    ? $"{totalChargingTime.Days}d {totalChargingTime.Hours}h {totalChargingTime.Minutes}m"
                                    : totalChargingTime.Hours > 0
                                        ? $"{totalChargingTime.Hours}h {totalChargingTime.Minutes}m"
                                        : $"{totalChargingTime.Minutes}m"
                            }
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving charging sessions");
                return Ok(new ChargingSessionResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving charging sessions"
                });
            }
        }

        /// <summary>
        /// Get real-time connector meter values
        /// </summary>
        [HttpGet("connector-meter-status/{chargePointId}/{connectorId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetConnectorMeterStatus(string chargePointId, int connectorId)
        {
            try
            {
                var connectorStatus = await _dbContext.ConnectorStatuses
                    .FirstOrDefaultAsync(cs => cs.ChargePointId == chargePointId
                        && cs.ConnectorId == connectorId && cs.Active == 1);

                if (connectorStatus == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Connector not found"
                    });
                }

                // Find active session for this connector
                var chargingStation = await _dbContext.ChargingStations
                    .FirstOrDefaultAsync(s => s.ChargingPointId == chargePointId && s.Active == 1);

                var chargingGun = await _dbContext.ChargingGuns
                    .FirstOrDefaultAsync(cg => cg.ChargingStationId == chargingStation.RecId &&
                                               cg.ConnectorId == connectorId.ToString() &&
                                               cg.Active == 1);

                var activeSession = chargingStation != null
                    ? await _dbContext.ChargingSessions
                        .FirstOrDefaultAsync(s => s.ChargingStationID == chargingStation.RecId
                            && s.ChargingGunId == chargingGun.RecId
                            && s.Active == 1
                            && s.EndTime == DateTime.MinValue)
                    : null;

                double? energySinceStart = null;
                double? estimatedCost = null;
                TimeSpan? duration = null;

                if (activeSession != null && connectorStatus.LastMeter.HasValue)
                {
                    if (double.TryParse(activeSession.StartMeterReading, out double startMeter))
                    {
                        energySinceStart = Math.Max(0, connectorStatus.LastMeter.Value - startMeter);

                        if (double.TryParse(activeSession.ChargingTariff, out double tariff))
                        {
                            estimatedCost = energySinceStart.Value * tariff;
                        }

                        duration = DateTime.UtcNow - activeSession.StartTime;
                    }
                }

                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = "Connector meter status retrieved successfully",
                    Data = new
                    {
                        ChargePointId = chargePointId,
                        ConnectorId = connectorId,
                        ConnectorName = connectorStatus.ConnectorName,
                        Status = connectorStatus.LastStatus,
                        StatusTime = connectorStatus.LastStatusTime,
                        MeterValue = connectorStatus.LastMeter.HasValue
                            ? Math.Round(connectorStatus.LastMeter.Value, 3)
                            : (double?)null,
                        MeterUnit = "kWh",
                        MeterTime = connectorStatus.LastMeterTime,
                        MeterAge = connectorStatus.LastMeterTime.HasValue
                            ? Math.Round((DateTime.UtcNow - connectorStatus.LastMeterTime.Value).TotalMinutes, 0) + " minutes ago"
                            : "Never updated",
                        HasActiveSession = activeSession != null,
                        ActiveSession = activeSession != null ? new
                        {
                            SessionId = activeSession.RecId,
                            StartTime = activeSession.StartTime,
                            StartMeter = activeSession.StartMeterReading,
                            EnergySinceStart = energySinceStart.HasValue ? Math.Round(energySinceStart.Value, 3) : (double?)null,
                            EstimatedCost = estimatedCost.HasValue ? Math.Round(estimatedCost.Value, 2) : (double?)null,
                            Duration = duration.HasValue
                                ? $"{duration.Value.Hours}h {duration.Value.Minutes}m"
                                : null,
                            Tariff = activeSession.ChargingTariff
                        } : null,
                        Recommendation = connectorStatus.LastMeter.HasValue && connectorStatus.LastMeterTime.HasValue
                            ? (DateTime.UtcNow - connectorStatus.LastMeterTime.Value).TotalMinutes < 5
                                ? "Meter values are up-to-date"
                                : "Warning: Meter values may be stale. Check charge point connection."
                            : "No meter values received yet"
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving connector meter status");
                return Ok(new ChargingSessionResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving connector meter status"
                });
            }
        }

        /// <summary>
        /// Check active sessions for limit violations (designed to be called periodically)
        /// </summary>
        [HttpGet("check-session-limits")]
        public async Task<IActionResult> CheckSessionLimits()
        {
            // One run at a time: a slow charger (OCPP stop can wait up to 60s) must not cause
            // overlapping runs that act on the same sessions/transactions twice.
            if (!await _sessionLimitCheckLock.WaitAsync(0))
            {
                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = "Previous session limit check is still running; skipped."
                });
            }

            try
            {
                // Load all active sessions ONCE
                var activeSessions = await _dbContext.ChargingSessions
                    .Where(s => s.Active == 1 && s.EndTime == DateTime.MinValue)
                    .ToListAsync();

                //if (!activeSessions.Any())
                //{
                //    return Ok(new ChargingSessionResponseDto
                //    {
                //        Success = true,
                //        Message = "No active sessions found",
                //        Data = new
                //        {
                //            TotalActiveSessions = 0,
                //            ViolatedSessions = new List<SessionLimitCheckDto>(),
                //            AutoStoppedSessionIds = new List<string>(),
                //            OrphanTransactionsStopped = new List<string>(),
                //            OrphanSessionsClosed = new List<string>(),
                //            ZeroEnergySessionsClosed = new List<string>(),
                //            CheckedAt = DateTime.UtcNow
                //        }
                //    });
                //}

                // BULK LOAD all required entities upfront to eliminate N+1 queries
                var stationIds = activeSessions.Select(s => s.ChargingStationID).Distinct().ToList();
                var gunIds = activeSessions.Select(s => s.ChargingGunId).Distinct().ToList();
                var transactionIds = activeSessions.Where(s => s.TransactionId.HasValue)
                    .Select(s => s.TransactionId.Value).Distinct().ToList();
                var userIds = activeSessions.Select(s => s.UserId).Distinct().ToList();

                // Create lookup dictionaries for O(1) access
                var stationsDict = await _dbContext.ChargingStations
                    //.Where(cs => stationIds.Contains(cs.RecId))
                    .ToDictionaryAsync(cs => cs.RecId, cs => cs);

                var gunsDict = await _dbContext.ChargingGuns
                    //.Where(cg => gunIds.Contains(cg.RecId))
                    .ToDictionaryAsync(cg => cg.RecId, cg => cg);

                var transactionsDict = await _dbContext.Transactions
                    .Where(t => transactionIds.Contains(t.TransactionId))
                    .ToDictionaryAsync(t => t.TransactionId, t => t);

                var chargePointIds = stationsDict.Values.Select(s => s.ChargingPointId).Distinct().ToList();
                var chargePointsDict = await _dbContext.ChargePoints
                    .Where(cp => chargePointIds.Contains(cp.ChargePointId))
                    .ToDictionaryAsync(cp => cp.ChargePointId, cp => cp);

                var connectorStatusesList = await _dbContext.ConnectorStatuses
                    .Where(cs => chargePointIds.Contains(cs.ChargePointId) && cs.Active == 1)
                    .ToListAsync();
                var connectorStatusesDict = connectorStatusesList
                    .ToDictionary(cs => $"{cs.ChargePointId}_{cs.ConnectorId}", cs => cs);

                // Wallet balances are NOT preloaded: this run can last minutes (each OCPP stop can wait 60s),
                // so every debit is posted through WalletLedger against the user's current balance instead.

                var violatedSessions = new List<SessionLimitCheckDto>();
                var autoStoppedSessions = new List<string>();
                // OCPP transaction -> session billed for it during this run
                var billedTxnsThisRun = new Dictionary<int, string>();

                foreach (var session in activeSessions)
                {
                    var limitCheck = await CheckSessionLimitViolations(session);

                    if (limitCheck.HasViolations)
                    {
                        violatedSessions.Add(limitCheck);

                        // Auto-stop the session if it violates limits
                        if (_logger.IsEnabled(LogLevel.Warning))
                        {
                            _logger.LogWarning("Session {SessionId} has violated limits: {Violations}",
                                session.RecId, string.Join(", ", limitCheck.ViolatedLimits));
                        }

                        try
                        {
                            // Use dictionary lookups instead of DB queries
                            if (!stationsDict.TryGetValue(session.ChargingStationID, out var chargingStation))
                                continue;

                            if (!gunsDict.TryGetValue(session.ChargingGunId, out var chargingGun))
                                continue;

                            int connectorId = Convert.ToInt32(chargingGun.ConnectorId);

                            if (!chargePointsDict.TryGetValue(chargingStation.ChargingPointId, out var chargePoint))
                                continue;

                            // `session` is from the snapshot taken at the start of this run — re-read it, the
                            // user may have ended (and paid for) it since.
                            var liveStateBeforeStop = await GetLiveSessionBillingStateAsync(session.RecId);
                            if (liveStateBeforeStop != LiveSessionBillingState.OpenNotBilled)
                            {
                                _logger.LogInformation("Auto-stop: skipping session {SessionId} — it is {State} in the DB",
                                    session.RecId, liveStateBeforeStop);
                                continue;
                            }

                            var ocppResult = await CallOCPPStopTransaction(chargingStation.ChargingPointId, connectorId, session.TransactionId);

                            if (ocppResult.Success)
                            {
                                // The stop can wait up to 60s on the charger: check again right before billing
                                var liveStateAfterStop = await GetLiveSessionBillingStateAsync(session.RecId);
                                if (liveStateAfterStop != LiveSessionBillingState.OpenNotBilled)
                                {
                                    _logger.LogInformation("Auto-stop: session {SessionId} was {State} while stopping the charger — not billing it here",
                                        session.RecId, liveStateAfterStop);
                                    continue;
                                }

                                // Update session status
                                session.EndTime = DateTime.UtcNow;
                                session.UpdatedOn = DateTime.UtcNow;
                                session.StopReason = SessionStopReasons.LimitReached;
                                session.StopReasonDetail = string.Join(", ", limitCheck.ViolatedLimits);

                                // Get final meter reading from pre-loaded data
                                connectorStatusesDict.TryGetValue($"{chargingStation.ChargingPointId}_{connectorId}", 
                                    out var connectorStatus);

                                double startMeter = 0;
                                double endMeter = 0;
                                double energyConsumed = 0;
                                decimal totalFee = 0;

                                if (connectorStatus?.LastMeter != null)
                                {
                                    endMeter = connectorStatus.LastMeter.Value;
                                    session.EndMeterReading = endMeter.ToString("F2");

                                    if (double.TryParse(session.StartMeterReading, out startMeter))
                                    {
                                        energyConsumed = Math.Max(0, endMeter - startMeter);
                                        session.EnergyTransmitted = energyConsumed.ToString("F2");

                                        if (double.TryParse(session.ChargingTariff, out double tariff))
                                        {
                                            totalFee = (decimal)(energyConsumed * tariff * 1.18);
                                            session.ChargingTotalFee = totalFee.ToString("F2");
                                        }
                                    }
                                }

                                // Same OCPP transaction already billed on another session — close this one at ₹0
                                string billedDuplicateOf = await FindSessionAlreadyBilledForTransactionAsync(session, billedTxnsThisRun);
                                if (billedDuplicateOf != null)
                                {
                                    _logger.LogWarning("Auto-stop: session {SessionId} shares OCPP transaction {TransactionId} with already-billed session {BilledSessionId}. Closing without charge.",
                                        session.RecId, session.TransactionId, billedDuplicateOf);
                                    totalFee = 0;
                                    energyConsumed = 0;
                                    session.EnergyTransmitted = "0.00";
                                    session.ChargingTotalFee = "0.00";
                                    session.StopReason = SessionStopReasons.SystemClosed;
                                    session.StopReasonDetail = $"Duplicate of session {billedDuplicateOf} (OCPP transaction {session.TransactionId}); not billed.";
                                }
                                else if (totalFee > 0 && session.TransactionId.HasValue)
                                {
                                    billedTxnsThisRun[session.TransactionId.Value] = session.RecId;
                                }

                                var socResult = await GetCachedSoC(chargingStation.ChargingPointId, int.Parse(chargingGun.ConnectorId), maxAgeMinutes: 5);
                                if (socResult.Success && socResult.SoC.HasValue)
                                {
                                    session.SoCEnd = socResult.SoC.Value;
                                    session.SoCLastUpdate = socResult.Timestamp;

                                    // Calculate SoC gain if we have both start and end
                                    if (session.SoCStart.HasValue)
                                    {
                                        var socGain = session.SoCEnd.Value - session.SoCStart.Value;
                                        _logger.LogInformation("EndChargingSession => SoC Gain: {SocGain}% (Start: {Start}%, End: {End}%)",
                                            socGain, session.SoCStart.Value, session.SoCEnd.Value);
                                    }

                                    // Clear cache after capturing
                                    await ClearCachedSoC(chargingStation.ChargingPointId, int.Parse(chargingGun.ConnectorId));
                                }
                                else
                                {
                                    _logger.LogInformation("EndChargingSession => No recent SoC data available for final capture");
                                }

                                session.UpdatedOn = DateTime.UtcNow;

                                // Always debit, even if balance goes negative. Posted against the user's CURRENT
                                // balance under the wallet lock and saved together with the session close.
                                var walletTransaction = await WalletLedger.PostAsync(_dbContext, session.UserId, -totalFee,
                                    new Database.EVCDTO.WalletTransactionLog
                                    {
                                        TransactionType = "Debit",
                                        ChargingSessionId = session.RecId,
                                        AdditionalInfo1 = billedDuplicateOf != null
                                            ? $"Duplicate session, not billed — already billed on session {billedDuplicateOf} (OCPP Txn: {session.TransactionId})"
                                            : $"Auto-stopped at {chargingStation.ChargingPointId} (OCPP Txn: {session.TransactionId})",
                                        AdditionalInfo2 = $"Energy: {energyConsumed:F3} kWh @ ₹{session.ChargingTariff}/kWh = ₹{totalFee:F2}",
                                        AdditionalInfo3 = $"Limit Violations: {string.Join(", ", limitCheck.ViolatedLimits)}"
                                    });

                                if (decimal.TryParse(walletTransaction.CurrentCreditBalance, out var newBalance) && newBalance < 0)
                                {
                                    _logger.LogWarning("Auto-stopped session {SessionId} - Balance went negative. Previous: ₹{Previous}, Fee: ₹{Fee:F2}, New: ₹{New:F2}",
                                        session.RecId, walletTransaction.PreviousCreditBalance, totalFee, newBalance);
                                }
                                _logger.LogInformation("Auto-stopped session {SessionId} - Debited ₹{Fee:F2}, New balance: ₹{Balance}",
                                    session.RecId, totalFee, walletTransaction.CurrentCreditBalance);

                                autoStoppedSessions.Add(session.RecId);

                                // Closed and billed above: tray item + session summary email (never throws)
                                await _notifications.NotifySessionCompletedAsync(session.RecId);

                                _logger.LogInformation("Auto-stopped session {SessionId} due to limit violations", session.RecId);
                            }
                            else
                            {
                                _logger.LogWarning("Failed to auto-stop session {SessionId}: {Message}",
                                    session.RecId, ocppResult.Message);
                            }
                        }
                        catch (Exception stopEx)
                        {
                            _logger.LogError(stopEx, "Error auto-stopping session {SessionId}", session.RecId);
                            // Don't let a later save persist this session's close without its wallet entry
                            await DiscardSessionChangesAsync(session);
                        }
                    }
                }

                var cutoffTime = DateTime.UtcNow.AddMinutes(-1);
                var orphanTransactionsStopped = new List<string>();
                var orphanSessionsClosed = new List<string>();
                var zeroEnergySessionsClosed = new List<string>();
                var noMeterSessionsClosed = new List<string>();

                if (_config.GetValue<string>("SLMBFFlag", "1") == "1")
                {
                    // After this many minutes of failed stop attempts, a transaction the charger never closes
                    // is closed in the DB so it stops being retried every cycle.
                    int staleCloseMinutes = _config.GetValue<int>("SessionLimits:StaleTransactionCloseMinutes", 15);

                    // Check 1: Sessions that are stopped but whose OCPP transaction is still running (for >= 1 minute)
                    var stoppedSessionsWithRunningTxns = await _dbContext.ChargingSessions
                        .Where(s => s.EndTime != DateTime.MinValue && s.TransactionId.HasValue && s.EndTime <= cutoffTime &&
                                    _dbContext.Transactions.Any(t => t.TransactionId == s.TransactionId && !t.StopTime.HasValue))
                        .ToListAsync();

                    // Bulk load transactions for stopped sessions
                    var stoppedSessionTxnIds = stoppedSessionsWithRunningTxns
                        .Where(s => s.TransactionId.HasValue)
                        .Select(s => s.TransactionId.Value)
                        .ToList();
                    var stoppedSessionTransactionsDict = await _dbContext.Transactions
                        .Where(t => stoppedSessionTxnIds.Contains(t.TransactionId) && !t.StopTime.HasValue)
                        .ToDictionaryAsync(t => t.TransactionId, t => t);

                    foreach (var session in stoppedSessionsWithRunningTxns)
                    {
                        try
                        {
                            if (!session.TransactionId.HasValue ||
                                !stoppedSessionTransactionsDict.TryGetValue(session.TransactionId.Value, out var transaction))
                                continue;

                            if (transaction.StopTime.HasValue)
                                continue;

                            // A newer transaction already runs on this connector => this one is stale.
                            // Close it in the DB only; never send a stop to the charger for it.
                            var supersededBy = await FindSupersedingTransaction(transaction);
                            if (supersededBy != null)
                            {
                                MarkTransactionStaleClosed(transaction, supersededBy.MeterStart, TransactionStopReasons.StaleSuperseded);
                                orphanTransactionsStopped.Add(session.RecId);
                                _logger.LogWarning("Closed stale OCPP transaction {TransactionId} for stopped session {SessionId}: superseded by transaction {NewTransactionId}",
                                    transaction.TransactionId, session.RecId, supersededBy.TransactionId);
                                continue;
                            }

                            // Transaction is still running but the session was stopped >= 1 minute ago — force-stop the transaction
                            if (!stationsDict.TryGetValue(session.ChargingStationID, out var chargingStation))
                                continue;

                            if (!gunsDict.TryGetValue(session.ChargingGunId, out var chargingGun))
                                continue;

                            int connectorId = Convert.ToInt32(chargingGun.ConnectorId);
                            var ocppResult = await CallOCPPStopTransaction(chargingStation.ChargingPointId, connectorId, transaction.TransactionId);

                            if (!ocppResult.Success && session.EndTime <= DateTime.UtcNow.AddMinutes(-staleCloseMinutes))
                            {
                                // Charger keeps failing to close it (offline / rejected / unknown txn) — stop retrying forever
                                connectorStatusesDict.TryGetValue($"{chargingStation.ChargingPointId}_{connectorId}", out var staleConnector);
                                MarkTransactionStaleClosed(transaction, staleConnector?.LastMeter, TransactionStopReasons.StaleAutoClosed);
                                orphanTransactionsStopped.Add(session.RecId);
                                _logger.LogWarning("Closed stale OCPP transaction {TransactionId} for session {SessionId} in DB after {Minutes} min of failed stops: {Message}",
                                    transaction.TransactionId, session.RecId, staleCloseMinutes, ocppResult.Message);
                                continue;
                            }

                            if (ocppResult.Success)
                            {
                                orphanTransactionsStopped.Add(session.RecId);
                                var socResult = await GetCachedSoC(chargingStation.ChargingPointId, int.Parse(chargingGun.ConnectorId), maxAgeMinutes: 5);
                                if (socResult.Success && socResult.SoC.HasValue)
                                {
                                    session.SoCEnd = socResult.SoC.Value;
                                    session.SoCLastUpdate = socResult.Timestamp;

                                    // Calculate SoC gain if we have both start and end
                                    if (session.SoCStart.HasValue)
                                    {
                                        var socGain = session.SoCEnd.Value - session.SoCStart.Value;
                                        _logger.LogInformation("EndChargingSession => SoC Gain: {SocGain}% (Start: {Start}%, End: {End}%)",
                                            socGain, session.SoCStart.Value, session.SoCEnd.Value);
                                    }

                                    // Clear cache after capturing
                                    await ClearCachedSoC(chargingStation.ChargingPointId, int.Parse(chargingGun.ConnectorId));
                                }
                                else
                                {
                                    _logger.LogInformation("EndChargingSession => No recent SoC data available for final capture");
                                }
                                _logger.LogInformation("Stopped orphan OCPP transaction {TransactionId} for already-stopped session {SessionId}",
                                    session.TransactionId, session.RecId);
                            }
                            else
                            {
                                _logger.LogWarning("Failed to stop orphan OCPP transaction {TransactionId} for session {SessionId}: {Message}",
                                    session.TransactionId, session.RecId, ocppResult.Message);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error stopping orphan OCPP transaction for session {SessionId}", session.RecId);
                        }
                    }

                    // Check 2: Sessions that are still active but whose OCPP transaction has already been stopped

                    foreach (var session in activeSessions.Where(s => s.TransactionId.HasValue && !autoStoppedSessions.Contains(s.RecId)))
                    {
                        try
                        {
                            if (!transactionsDict.TryGetValue(session.TransactionId.Value, out var transaction))
                                continue;

                            if (!transaction.StopTime.HasValue)
                                continue;

                            // `session` is from the snapshot taken at the start of this run — re-read it right
                            // before billing: the user may have ended (and paid for) it since.
                            var liveState = await GetLiveSessionBillingStateAsync(session.RecId);
                            if (liveState == LiveSessionBillingState.Closed)
                            {
                                _logger.LogInformation("Auto-close: session {SessionId} was already ended — skipping", session.RecId);
                                continue;
                            }
                            if (liveState == LiveSessionBillingState.OpenAlreadyBilled)
                            {
                                // Open but already charged (e.g. reopened by the old stale SoC write): close it
                                // without a second debit. Only these columns are written, the billed ones stay.
                                _logger.LogWarning("Auto-close: session {SessionId} is open but already billed — closing without charging again", session.RecId);
                                session.EndTime = transaction.StopTime.Value;
                                session.UpdatedOn = DateTime.UtcNow;
                                session.StopReason = SessionStopReasons.SystemClosed;
                                session.StopReasonDetail = "Already billed; closed without a second charge.";
                                orphanSessionsClosed.Add(session.RecId);
                                continue;
                            }

                            // Session is still active but the OCPP transaction has been stopped — close the session
                            _logger.LogWarning("Session {SessionId} is still active but its OCPP transaction {TransactionId} was stopped at {StopTime}. Auto-closing session.",
                                session.RecId, session.TransactionId, transaction.StopTime);

                            session.EndTime = transaction.StopTime.Value;
                            session.UpdatedOn = DateTime.UtcNow;
                            // The transaction ended without our app/limit stop: the charger ended it, or our
                            // backend closed the transaction record itself (stale / force-closed)
                            if (TransactionStopReasons.IsSystemClosed(transaction.StopReason))
                            {
                                session.StopReason = SessionStopReasons.SystemClosed;
                                session.StopReasonDetail = transaction.StopReason == TransactionStopReasons.AdminForceClosed
                                    ? "Transaction force-closed by an admin."
                                    : "Stale transaction closed by the backend.";
                            }
                            else
                            {
                                session.StopReason = SessionStopReasons.ChargerEnded;
                                session.StopReasonDetail = null;
                            }
                            double startMeter = transaction.MeterStart;
                            double endMeter = transaction.MeterStop ?? startMeter;
                            double energyConsumed = Math.Max(0, endMeter - startMeter);
                            session.EndMeterReading = endMeter.ToString("F2");
                            session.EnergyTransmitted = energyConsumed.ToString("F2");
                            decimal totalFee = 0;
                            double tariffValue = 0;
                            if (double.TryParse(session.ChargingTariff, out tariffValue) && tariffValue > 0)
                            {
                                totalFee = (decimal)(energyConsumed * tariffValue * 1.18);
                                session.ChargingTotalFee = totalFee.ToString("F2");
                            }

                            // Same OCPP transaction already billed on another session — close this one at ₹0
                            string billedDuplicateOf = await FindSessionAlreadyBilledForTransactionAsync(session, billedTxnsThisRun);
                            if (billedDuplicateOf != null)
                            {
                                _logger.LogWarning("Auto-close: session {SessionId} shares OCPP transaction {TransactionId} with already-billed session {BilledSessionId}. Closing without charge.",
                                    session.RecId, session.TransactionId, billedDuplicateOf);
                                totalFee = 0;
                                energyConsumed = 0;
                                session.EnergyTransmitted = "0.00";
                                session.ChargingTotalFee = "0.00";
                                session.StopReason = SessionStopReasons.SystemClosed;
                                session.StopReasonDetail = $"Duplicate of session {billedDuplicateOf} (OCPP transaction {session.TransactionId}); not billed.";
                            }
                            else if (totalFee > 0)
                            {
                                billedTxnsThisRun[session.TransactionId.Value] = session.RecId;
                            }

                            // Say why it closed. (This used to read "Balance Went Negative" on every entry,
                            // whatever the balance, which sent support looking for a wallet bug.)
                            string closedBecause = session.StopReason == SessionStopReasons.ChargerEnded
                                ? string.IsNullOrWhiteSpace(transaction.StopReason)
                                    ? "charger ended the transaction"
                                    : $"charger ended the transaction ({transaction.StopReason})"
                                : session.StopReasonDetail ?? "transaction closed by the system";
                            string closeNote = billedDuplicateOf != null
                                ? $"Duplicate session, not billed — already billed on session {billedDuplicateOf} (OCPP Txn: {session.TransactionId})"
                                : $"Session auto-closed - {closedBecause}{(energyConsumed <= 0 ? ", no energy delivered" : "")} (OCPP Txn: {session.TransactionId})";
                            if (closeNote.Length > 200)
                                closeNote = closeNote.Substring(0, 200);

                            // Posted against the user's CURRENT balance under the wallet lock, saved together
                            // with the session close
                            var walletTx = await WalletLedger.PostAsync(_dbContext, session.UserId, -totalFee,
                                new Database.EVCDTO.WalletTransactionLog
                                {
                                    TransactionType = "Debit",
                                    ChargingSessionId = session.RecId,
                                    AdditionalInfo1 = closeNote,
                                    AdditionalInfo2 = $"Energy: {energyConsumed:F3} kWh @ ₹{tariffValue}/kWh = ₹{totalFee:F2}",
                                    AdditionalInfo3 = $"Meter: {startMeter:F3} → {endMeter:F3} kWh"
                                });

                            if (decimal.TryParse(walletTx.CurrentCreditBalance, out var newBalance) && newBalance < 0)
                                _logger.LogWarning("Auto-closing orphan session {SessionId} - balance went negative. Previous: ₹{Previous}, Fee: ₹{Fee:F2}, New: ₹{New:F2}",
                                    session.RecId, walletTx.PreviousCreditBalance, totalFee, newBalance);

                            orphanSessionsClosed.Add(session.RecId);
                            _logger.LogInformation("Auto-closed orphan session {SessionId} (OCPP transaction {TransactionId} stopped at {StopTime})",
                                session.RecId, session.TransactionId, transaction.StopTime);

                            // Closed and billed above (charger ended it): tray item + session summary email (never throws)
                            await _notifications.NotifySessionCompletedAsync(session.RecId);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error auto-closing orphan active session {SessionId}", session.RecId);
                            await DiscardSessionChangesAsync(session);
                        }
                    }

                    // Save what isn't saved with a wallet entry: sessions closed without a charge above, and
                    // check 1's transaction updates
                    await _dbContext.SaveChangesAsync();

                    // Check 3: Active sessions (with or without a TransactionId) that have delivered zero energy for >= 3 minutes
                    var zeroEnergyThreshold = DateTime.UtcNow.AddMinutes(-3);
                    var candidatesForZeroEnergyCheck = activeSessions
                        .Where(s => s.StartTime <= zeroEnergyThreshold
                                    && !autoStoppedSessions.Contains(s.RecId)
                                    && !orphanSessionsClosed.Contains(s.RecId))
                        .ToList();

                    // Bulk load transactions for zero energy check
                    var zeroEnergyTxnIds = candidatesForZeroEnergyCheck
                        .Where(s => s.TransactionId.HasValue)
                        .Select(s => s.TransactionId.Value)
                        .ToList();
                    var zeroEnergyTransactionsDict = await _dbContext.Transactions
                        .Where(t => zeroEnergyTxnIds.Contains(t.TransactionId))
                        .ToDictionaryAsync(t => t.TransactionId, t => t);

                    foreach (var session in candidatesForZeroEnergyCheck)
                    {
                        try
                        {
                            if (!stationsDict.TryGetValue(session.ChargingStationID, out var chargingStation))
                                continue;

                            if (!gunsDict.TryGetValue(session.ChargingGunId, out var chargingGun))
                                continue;

                            int connectorId = Convert.ToInt32(chargingGun.ConnectorId);

                            connectorStatusesDict.TryGetValue($"{chargingStation.ChargingPointId}_{connectorId}", 
                                out var connectorStatus);

                            double meterBaseline;
                            double currentMeter;
                            string meterBaselineStr;

                            if (session.TransactionId.HasValue)
                            {
                                if (!zeroEnergyTransactionsDict.TryGetValue(session.TransactionId.Value, out var transaction))
                                    continue;

                                // Only act on sessions whose OCPP transaction is still running
                                if (transaction.StopTime.HasValue)
                                    continue;

                                meterBaseline = transaction.MeterStart;
                                currentMeter = connectorStatus?.LastMeter ?? transaction.MeterStart;
                                meterBaselineStr = transaction.MeterStart.ToString("F3");
                                double meterDelta = Math.Abs(currentMeter - meterBaseline);

                                // If meter has not moved (within a negligible 0.001 kWh rounding tolerance), treat as zero energy
                                if (meterDelta >= 0.001)
                                    continue;

                                // A newer transaction already runs on this connector => this one is stale.
                                // Close it in the DB only; sending a stop would hit the running transaction.
                                var zeroSupersededBy = await FindSupersedingTransaction(transaction);
                                if (zeroSupersededBy != null)
                                {
                                    MarkTransactionStaleClosed(transaction, transaction.MeterStart, TransactionStopReasons.StaleSuperseded);
                                    _logger.LogWarning("Closed stale OCPP transaction {TransactionId} of zero-energy session {SessionId}: superseded by transaction {NewTransactionId}",
                                        transaction.TransactionId, session.RecId, zeroSupersededBy.TransactionId);
                                }
                                else
                                {
                                    var ocppResult = await CallOCPPStopTransaction(chargingStation.ChargingPointId, connectorId, session.TransactionId);

                                    if (!ocppResult.Success)
                                    {
                                        // The charger can lose a transaction (e.g. it rebooted without sending StopTransaction)
                                        // and then rejects every stop for it. Without this the stop was retried every cycle
                                        // forever and the session never closed. No energy was delivered, so closing it in the
                                        // DB costs nothing.
                                        if (session.StartTime > DateTime.UtcNow.AddMinutes(-staleCloseMinutes))
                                        {
                                            // For sessions with a transaction we require a clean OCPP stop first; retried next cycle
                                            _logger.LogWarning("Failed to stop OCPP transaction for zero-energy session {SessionId}: {Message}",
                                                session.RecId, ocppResult.Message);
                                            continue;
                                        }

                                        MarkTransactionStaleClosed(transaction, transaction.MeterStart, TransactionStopReasons.StaleAutoClosed);
                                        _logger.LogWarning("Closed stale OCPP transaction {TransactionId} of zero-energy session {SessionId} in DB after {Minutes} min of failed stops: {Message}",
                                            transaction.TransactionId, session.RecId, staleCloseMinutes, ocppResult.Message);
                                    }
                                }
                            }
                            else
                            {
                                // No transaction — use the session's recorded start meter vs live connector meter
                                if (!double.TryParse(session.StartMeterReading, out meterBaseline))
                                    meterBaseline = 0;

                                // Without a live connector reading we cannot confirm zero energy — skip
                                if (connectorStatus?.LastMeter == null)
                                    continue;

                                currentMeter = connectorStatus.LastMeter.Value;
                                meterBaselineStr = meterBaseline.ToString("F3");
                            }

                            // `session` is from the snapshot taken at the start of this run — don't overwrite a
                            // session the user ended (and was billed for) meanwhile with a ₹0 close.
                            var liveZeroState = await GetLiveSessionBillingStateAsync(session.RecId);
                            if (liveZeroState != LiveSessionBillingState.OpenNotBilled)
                            {
                                _logger.LogInformation("Zero-energy close: skipping session {SessionId} — it is {State} in the DB",
                                    session.RecId, liveZeroState);
                                continue;
                            }

                            _logger.LogWarning("Session {SessionId} (OCPP Txn: {TransactionId}) has been running for {Duration:F1} min with zero energy delivered. Auto-closing.",
                                session.RecId, session.TransactionId?.ToString() ?? "none", (DateTime.UtcNow - session.StartTime).TotalMinutes);

                            session.EndTime = DateTime.UtcNow;
                            session.UpdatedOn = DateTime.UtcNow;
                            session.StopReason = SessionStopReasons.ZeroEnergy;
                            session.StopReasonDetail = $"No energy delivered after {(DateTime.UtcNow - session.StartTime).TotalMinutes:F0} min.";
                            session.EndMeterReading = meterBaseline.ToString("F2");
                            session.EnergyTransmitted = "0.00";
                            session.ChargingTotalFee = "0.00";

                            // No charge — balance stays the same; a zero-debit record for auditability, saved
                            // together with the session close against the user's current balance
                            await WalletLedger.PostAsync(_dbContext, session.UserId, 0m,
                                new Database.EVCDTO.WalletTransactionLog
                                {
                                    TransactionType = "Debit",
                                    ChargingSessionId = session.RecId,
                                    AdditionalInfo1 = $"Session auto-closed - zero energy delivered after {(DateTime.UtcNow - session.StartTime).TotalMinutes:F1} min at {chargingStation.ChargingPointId}",
                                    AdditionalInfo2 = $"Energy: 0.000 kWh | No charge applied",
                                    AdditionalInfo3 = $"Meter: {meterBaselineStr} → {meterBaselineStr} kWh | OCPP Txn: {session.TransactionId?.ToString() ?? "none"}"
                                });

                            zeroEnergySessionsClosed.Add(session.RecId);

                            // "No energy delivered, you weren't charged" tray item; no email (never throws)
                            await _notifications.NotifySessionCompletedAsync(session.RecId);
                            _logger.LogInformation("Auto-closed zero-energy session {SessionId} (OCPP Txn: {TransactionId})",
                                session.RecId, session.TransactionId?.ToString() ?? "none");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error auto-closing zero-energy session {SessionId}", session.RecId);
                            await DiscardSessionChangesAsync(session);
                        }
                    }

                    // Check 3 closes are saved with their wallet entries (WalletLedger.PostAsync)

                    // Check 5: Active sessions whose charger has sent no meter value for NoMeterAutoStopMinutes.
                    // Silence alone doesn't prove the session is dead (the car may have paused, or the charger may
                    // be charging offline and will send its readings later), so the charger is asked to stop first.
                    // Only if it can't be reached or doesn't know the transaction is the transaction closed in the
                    // DB with the last known reading. Either way the session is closed and billed for the energy we
                    // saw, so the user and the gun are freed in the app. A late StopTransaction still updates the
                    // transaction record, but the session is not re-billed. 0 turns this check off.
                    int noMeterMinutes = _config.GetValue<int>("SessionLimits:NoMeterAutoStopMinutes", 60);
                    if (noMeterMinutes > 0)
                    {
                        var noMeterCutoff = DateTime.UtcNow.AddMinutes(-noMeterMinutes);
                        var candidatesForNoMeterCheck = activeSessions
                            .Where(s => s.TransactionId.HasValue
                                        && s.StartTime <= noMeterCutoff
                                        && !autoStoppedSessions.Contains(s.RecId)
                                        && !orphanSessionsClosed.Contains(s.RecId)
                                        && !zeroEnergySessionsClosed.Contains(s.RecId))
                            .ToList();

                        foreach (var session in candidatesForNoMeterCheck)
                        {
                            try
                            {
                                if (!transactionsDict.TryGetValue(session.TransactionId.Value, out var transaction))
                                    continue;

                                // Only sessions whose OCPP transaction is still open (check 2 handles the rest)
                                if (transaction.StopTime.HasValue)
                                    continue;

                                if (!stationsDict.TryGetValue(session.ChargingStationID, out var chargingStation))
                                    continue;

                                if (!gunsDict.TryGetValue(session.ChargingGunId, out var chargingGun))
                                    continue;

                                int connectorId = Convert.ToInt32(chargingGun.ConnectorId);
                                connectorStatusesDict.TryGetValue($"{chargingStation.ChargingPointId}_{connectorId}", out var connectorStatus);

                                // A connector reading from before this transaction started says nothing about it
                                bool meterIsFromThisTxn = connectorStatus?.LastMeterTime != null
                                                          && connectorStatus.LastMeterTime.Value >= transaction.StartTime;
                                DateTime lastSignal = meterIsFromThisTxn ? connectorStatus.LastMeterTime.Value : transaction.StartTime;
                                if (lastSignal > noMeterCutoff)
                                    continue;

                                double? lastKnownMeter = meterIsFromThisTxn ? connectorStatus.LastMeter : null;
                                double silentMinutes = (DateTime.UtcNow - lastSignal).TotalMinutes;

                                // `session` is from the snapshot taken at the start of this run — re-read it, the
                                // user may have ended (and paid for) it since.
                                if (await GetLiveSessionBillingStateAsync(session.RecId) == LiveSessionBillingState.Closed)
                                    continue;

                                double endMeter;
                                string stopReason;
                                string stopReasonDetail;

                                var supersededBy = await FindSupersedingTransaction(transaction);
                                if (supersededBy != null)
                                {
                                    // A newer transaction runs on this connector: close this one in the DB only;
                                    // sending a stop would hit the running transaction.
                                    MarkTransactionStaleClosed(transaction, supersededBy.MeterStart, TransactionStopReasons.StaleSuperseded);
                                    endMeter = transaction.MeterStop ?? transaction.MeterStart;
                                    stopReason = SessionStopReasons.SystemClosed;
                                    stopReasonDetail = $"No meter updates for {silentMinutes:F0} min; a newer transaction ({supersededBy.TransactionId}) runs on this connector.";
                                }
                                else
                                {
                                    var ocppResult = await CallOCPPStopTransaction(chargingStation.ChargingPointId, connectorId, transaction.TransactionId);

                                    if (ocppResult.Success)
                                    {
                                        // The charger's own StopTransaction will record its final reading on the
                                        // transaction; the session is billed on the last reading we received.
                                        endMeter = lastKnownMeter.HasValue && lastKnownMeter.Value >= transaction.MeterStart
                                            ? lastKnownMeter.Value
                                            : transaction.MeterStart;
                                        stopReason = SessionStopReasons.SystemClosed;
                                        stopReasonDetail = $"No meter updates for {silentMinutes:F0} min; stopped at the charger.";
                                    }
                                    else if (ocppResult.Status == "Offline"
                                             || ocppResult.Status == "NoOpenTransaction"
                                             || ocppResult.Status == "Rejected"
                                             || ocppResult.Status == "Superseded"
                                             || (ocppResult.Status == "Timeout" && silentMinutes >= noMeterMinutes + staleCloseMinutes))
                                    {
                                        // The charger is offline, doesn't know the transaction, or keeps refusing or
                                        // timing out: it will never close it for us.
                                        MarkTransactionStaleClosed(transaction, lastKnownMeter, TransactionStopReasons.StaleAutoClosed);
                                        endMeter = transaction.MeterStop ?? transaction.MeterStart;
                                        if (ocppResult.Status == "Offline")
                                        {
                                            stopReason = SessionStopReasons.ChargerDisconnected;
                                            stopReasonDetail = $"Charger offline with no meter updates for {silentMinutes:F0} min; closed with the last known reading.";
                                        }
                                        else
                                        {
                                            stopReason = SessionStopReasons.SystemClosed;
                                            stopReasonDetail = $"No meter updates for {silentMinutes:F0} min and the charger did not stop it ({ocppResult.Status}); closed with the last known reading.";
                                        }
                                        _logger.LogWarning("Closed silent OCPP transaction {TransactionId} of session {SessionId} in DB after {Minutes:F0} min without meter updates: {Message}",
                                            transaction.TransactionId, session.RecId, silentMinutes, ocppResult.Message);
                                    }
                                    else
                                    {
                                        // Charger slow to answer, or an error on our side (e.g. OCPP server
                                        // unreachable): don't close a transaction that may still be running.
                                        _logger.LogWarning("No-meter stop of session {SessionId} (OCPP Txn {TransactionId}) failed: {Message}; will retry",
                                            session.RecId, transaction.TransactionId, ocppResult.Message);
                                        continue;
                                    }
                                }

                                // The stop can wait up to 60s on the charger: check again right before billing
                                var liveState = await GetLiveSessionBillingStateAsync(session.RecId);
                                if (liveState == LiveSessionBillingState.Closed)
                                {
                                    _logger.LogInformation("No-meter close: session {SessionId} was ended meanwhile — not closing it here", session.RecId);
                                    await _dbContext.SaveChangesAsync(); // keep the transaction close above
                                    continue;
                                }

                                _logger.LogWarning("Session {SessionId} (OCPP Txn {TransactionId}) had no meter updates for {Minutes:F0} min. Auto-closing: {Detail}",
                                    session.RecId, transaction.TransactionId, silentMinutes, stopReasonDetail);

                                session.EndTime = DateTime.UtcNow;
                                session.UpdatedOn = DateTime.UtcNow;

                                if (liveState == LiveSessionBillingState.OpenAlreadyBilled)
                                {
                                    // Open but already charged: close it without a second debit
                                    session.StopReason = SessionStopReasons.SystemClosed;
                                    session.StopReasonDetail = "Already billed; closed without a second charge.";
                                    await _dbContext.SaveChangesAsync();
                                    noMeterSessionsClosed.Add(session.RecId);
                                    continue;
                                }

                                session.StopReason = stopReason;
                                session.StopReasonDetail = stopReasonDetail;

                                double startMeter = transaction.MeterStart;
                                double energyConsumed = Math.Max(0, endMeter - startMeter);
                                session.EndMeterReading = endMeter.ToString("F2");
                                session.EnergyTransmitted = energyConsumed.ToString("F2");
                                decimal totalFee = 0;
                                double tariffValue = 0;
                                if (double.TryParse(session.ChargingTariff, out tariffValue) && tariffValue > 0)
                                {
                                    totalFee = (decimal)(energyConsumed * tariffValue * 1.18);
                                    session.ChargingTotalFee = totalFee.ToString("F2");
                                }

                                // Same OCPP transaction already billed on another session — close this one at ₹0
                                string billedDuplicateOf = await FindSessionAlreadyBilledForTransactionAsync(session, billedTxnsThisRun);
                                if (billedDuplicateOf != null)
                                {
                                    _logger.LogWarning("No-meter close: session {SessionId} shares OCPP transaction {TransactionId} with already-billed session {BilledSessionId}. Closing without charge.",
                                        session.RecId, session.TransactionId, billedDuplicateOf);
                                    totalFee = 0;
                                    energyConsumed = 0;
                                    session.EnergyTransmitted = "0.00";
                                    session.ChargingTotalFee = "0.00";
                                    session.StopReason = SessionStopReasons.SystemClosed;
                                    session.StopReasonDetail = $"Duplicate of session {billedDuplicateOf} (OCPP transaction {session.TransactionId}); not billed.";
                                }
                                else if (totalFee > 0)
                                {
                                    billedTxnsThisRun[session.TransactionId.Value] = session.RecId;
                                }

                                // Posted against the user's CURRENT balance under the wallet lock, saved together
                                // with the session close (and the transaction close above)
                                var walletTx = await WalletLedger.PostAsync(_dbContext, session.UserId, -totalFee,
                                    new Database.EVCDTO.WalletTransactionLog
                                    {
                                        TransactionType = "Debit",
                                        ChargingSessionId = session.RecId,
                                        AdditionalInfo1 = $"Session auto-closed - no meter updates for {silentMinutes:F0} min at {chargingStation.ChargingPointId} (OCPP Txn: {session.TransactionId})",
                                        AdditionalInfo2 = $"Energy: {energyConsumed:F3} kWh @ ₹{tariffValue}/kWh = ₹{totalFee:F2}",
                                        AdditionalInfo3 = $"Meter: {startMeter:F3} → {endMeter:F3} kWh (last known reading)"
                                    });

                                if (decimal.TryParse(walletTx.CurrentCreditBalance, out var newBalance) && newBalance < 0)
                                    _logger.LogWarning("No-meter close of session {SessionId} - balance went negative. Previous: ₹{Previous}, Fee: ₹{Fee:F2}, New: ₹{New:F2}",
                                        session.RecId, walletTx.PreviousCreditBalance, totalFee, newBalance);

                                noMeterSessionsClosed.Add(session.RecId);

                                // Closed and billed above: tray item + session summary email (never throws)
                                await _notifications.NotifySessionCompletedAsync(session.RecId);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "Error auto-closing no-meter session {SessionId}", session.RecId);
                                await DiscardSessionChangesAsync(session);
                            }
                        }
                    }

                    // Check 4: Transactions that are active that do not have a session linked to them.
                    // Grace period: StartChargingSession polls up to ~60s for the new transaction before it
                    // creates and links the session, so a brand-new transaction must not be treated as orphan.
                    int orphanGraceMinutes = _config.GetValue<int>("SessionLimits:OrphanTransactionGraceMinutes", 5);
                    var orphanGraceCutoff = DateTime.UtcNow.AddMinutes(-orphanGraceMinutes);
                    var candidatesForTransactionCheck = await _dbContext.Transactions
                        .Where(t =>
                        (!t.StopTime.HasValue || t.StopTime == DateTime.MinValue || t.StopTime == null) &&
                        t.StartTime <= orphanGraceCutoff &&
                        !_dbContext.ChargingSessions.Any(s => s.TransactionId == t.TransactionId))
                        .ToListAsync();

                    // Bulk load charging stations and guns for orphan transactions
                    var orphanTxnChargePointIds = candidatesForTransactionCheck
                        .Select(t => t.ChargePointId)
                        .Distinct()
                        .ToList();
                    // Several station rows can share a ChargingPointId (e.g. a deactivated old one) —
                    // prefer the active one instead of letting ToDictionary throw and fail the whole check.
                    var orphanTxnStationsDict = (await _dbContext.ChargingStations
                        .Where(cs => orphanTxnChargePointIds.Contains(cs.ChargingPointId))
                        .ToListAsync())
                        .GroupBy(cs => cs.ChargingPointId)
                        .ToDictionary(g => g.Key, g => g.OrderByDescending(cs => cs.Active).First());

                    // Bulk load OCPI hosted sessions for the check
                    // Matched by TransactionId (or charge point + connector while the hosted session has no
                    // TransactionId yet) — not by station RecId, which can differ when several station
                    // rows share a ChargingPointId.
                    var activeOcpiHostedSessions = await _dbContext.OcpiHostedSessions
                        .AsNoTracking()
                        .Where(s => s.Status == "ACTIVE" && orphanTxnChargePointIds.Contains(s.ChargePointId))
                        .Select(s => new { s.SessionId, s.TransactionId, s.ChargePointId, s.ConnectorNumber })
                        .ToListAsync();

                    foreach (var transaction in candidatesForTransactionCheck)
                    {
                        try
                        {
                            if (!orphanTxnStationsDict.TryGetValue(transaction.ChargePointId, out var chargingStation))
                                continue;

                            // If an active OCPI hosted session owns this transaction, leave it running —
                            // it was started by an external eMSP, not by one of our own app sessions.
                            var ocpiOwner = activeOcpiHostedSessions.FirstOrDefault(s =>
                                s.TransactionId == transaction.TransactionId ||
                                (!s.TransactionId.HasValue &&
                                 s.ChargePointId == transaction.ChargePointId &&
                                 s.ConnectorNumber == transaction.ConnectorId));
                            if (ocpiOwner != null)
                            {
                                _logger.LogInformation(
                                    "Check 4: Skipping orphan transaction {TransactionId} — owned by active OCPI hosted session {OcpiSessionId}",
                                    transaction.TransactionId, ocpiOwner.SessionId);
                                continue;
                            }

                            // A newer transaction already runs on this connector => this one is stale.
                            // Close it in the DB only; sending a stop would hit the running transaction.
                            var supersededBy = await FindSupersedingTransaction(transaction);
                            if (supersededBy != null)
                            {
                                MarkTransactionStaleClosed(transaction, supersededBy.MeterStart, TransactionStopReasons.StaleSuperseded);
                                orphanTransactionsStopped.Add($"Stale Txn {transaction.TransactionId} at {transaction.ChargePointId} (superseded by {supersededBy.TransactionId})");
                                _logger.LogWarning("Closed stale orphan OCPP transaction {TransactionId} at {ChargePointId}: superseded by transaction {NewTransactionId}",
                                    transaction.TransactionId, transaction.ChargePointId, supersededBy.TransactionId);
                                continue;
                            }

                            var ocppResult = await CallOCPPStopTransaction(transaction.ChargePointId, transaction.ConnectorId, transaction.TransactionId);
                            if (ocppResult.Success)
                            {
                                orphanTransactionsStopped.Add($"Orphan Txn {transaction.TransactionId} at {chargingStation.ChargingPointId}");
                                _logger.LogInformation("Stopped orphan OCPP transaction {TransactionId} with no linked session at {ChargePointId}",
                                    transaction.TransactionId, chargingStation.ChargingPointId);
                            }
                            else if (ocppResult.Status == "Timeout" && transaction.StartTime > DateTime.UtcNow.AddMinutes(-staleCloseMinutes))
                            {
                                // Charger is online but slow — retry next cycle rather than closing a possibly running transaction
                                _logger.LogWarning("Stop of orphan OCPP transaction {TransactionId} at {ChargePointId} timed out; will retry",
                                    transaction.TransactionId, chargingStation.ChargingPointId);
                            }
                            else
                            {
                                connectorStatusesDict.TryGetValue($"{transaction.ChargePointId}_{transaction.ConnectorId}", out var orphanConnector);
                                MarkTransactionStaleClosed(transaction, orphanConnector?.LastMeter, TransactionStopReasons.StaleAutoClosed);
                                _logger.LogWarning("Failed to stop orphan OCPP transaction {TransactionId} with no linked session at {ChargePointId}: {Message}. Closed in DB.",
                                    transaction.TransactionId, chargingStation.ChargingPointId, ocppResult.Message);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error stopping orphan OCPP transaction with no linked session for transaction {TransactionId}",
                                transaction.TransactionId);
                        }
                    }

                    // Batch save any transaction updates from Check 4
                    await _dbContext.SaveChangesAsync();
                }
                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = $"Checked {activeSessions.Count} active sessions. Found {violatedSessions.Count} with limit violations. Auto-stopped {autoStoppedSessions.Count} sessions. Stopped {orphanTransactionsStopped.Count} orphan OCPP transactions. Closed {orphanSessionsClosed.Count} orphan active sessions. Closed {zeroEnergySessionsClosed.Count} zero-energy sessions. Closed {noMeterSessionsClosed.Count} sessions with no meter updates.",
                    Data = new
                    {
                        TotalActiveSessions = activeSessions.Count,
                        ViolatedSessions = violatedSessions,
                        AutoStoppedSessionIds = autoStoppedSessions,
                        OrphanTransactionsStopped = orphanTransactionsStopped,
                        OrphanSessionsClosed = orphanSessionsClosed,
                        ZeroEnergySessionsClosed = zeroEnergySessionsClosed,
                        NoMeterSessionsClosed = noMeterSessionsClosed,
                        CheckedAt = DateTime.UtcNow
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking session limits");
                return StatusCode(500, new ChargingSessionResponseDto
                {
                    Success = false,
                    Message = "An error occurred while checking session limits"
                });
            }
            finally
            {
                _sessionLimitCheckLock.Release();
            }
        }

        /// <summary>
        /// Get limit status for a specific session
        /// </summary>
        [HttpGet("session-limit-status/{sessionId}")]
        [Authorize]
        public async Task<IActionResult> GetSessionLimitStatus(string sessionId)
        {
            try
            {
                var session = await _dbContext.ChargingSessions
                    .FirstOrDefaultAsync(s => s.RecId == sessionId);

                if (session == null)
                {
                    return NotFound(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Session not found"
                    });
                }

                var limitCheck = await CheckSessionLimitViolations(session);

                return Ok(new ChargingSessionResponseDto
                {
                    Success = true,
                    Message = limitCheck.HasViolations
                        ? "Session has violated one or more limits"
                        : "Session is within all configured limits",
                    Data = limitCheck
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error checking limit status for session {sessionId}");
                return StatusCode(500, new ChargingSessionResponseDto
                {
                    Success = false,
                    Message = "An error occurred while checking session limit status"
                });
            }
        }

        /// <summary>
        /// Reset a charge point (soft reset via OCPP)
        /// </summary>
        [HttpPost("reset-charge-point")]
        [Authorize]
        public async Task<IActionResult> ResetChargePoint([FromBody] ResetChargePointRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                var chargingStation = await _dbContext.ChargingStations
                    .FirstOrDefaultAsync(cs => cs.RecId == request.ChargingStationId && cs.Active == 1);

                if (chargingStation == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charging station not found or inactive"
                    });
                }

                var chargePoint = await _dbContext.ChargePoints
                    .FirstOrDefaultAsync(cp => cp.ChargePointId == chargingStation.ChargingPointId);

                if (chargePoint == null)
                {
                    return Ok(new ChargingSessionResponseDto
                    {
                        Success = false,
                        Message = "Charge point not found"
                    });
                }

                var ocppResult = await CallOCPPReset(chargePoint.ChargePointId);

                return Ok(new ChargingSessionResponseDto
                {
                    Success = ocppResult.Success,
                    Message = ocppResult.Message,
                    Data = new
                    {
                        ChargingStationId = request.ChargingStationId,
                        ChargePointId = chargePoint.ChargePointId
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error resetting charge point");
                return Ok(new ChargingSessionResponseDto
                {
                    Success = false,
                    Message = "An error occurred while resetting the charge point"
                });
            }
        }



        #region Helper Methods

        private async Task<(bool Success, bool IsOnline, string Message)> GetChargePointConnectionStatus(string chargePointId)
        {
            try
            {
                string serverApiUrl = _config.GetValue<string>("ServerApiUrl");
                if (string.IsNullOrEmpty(serverApiUrl))
                {
                    _logger.LogWarning("GetChargePointConnectionStatus: ServerApiUrl not configured");
                    return (false, false, "OCPP server URL not configured");
                }

                string apiKeyConfig = _config.GetValue<string>("ApiKey");

                using (var httpClient = new HttpClient())
                {
                    if (!serverApiUrl.EndsWith('/'))
                        serverApiUrl += "/";

                    Uri uri = new Uri(new Uri(serverApiUrl), $"ConnectionStatus/{Uri.EscapeDataString(chargePointId)}");
                    httpClient.Timeout = TimeSpan.FromSeconds(5);

                    if (!string.IsNullOrWhiteSpace(apiKeyConfig))
                        httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKeyConfig);

                    HttpResponseMessage response = await httpClient.GetAsync(uri);

                    if (response.IsSuccessStatusCode)
                    {
                        string json = await response.Content.ReadAsStringAsync();
                        dynamic result = JsonConvert.DeserializeObject(json);
                        bool isOnline = result?.isOnline == true;
                        return (true, isOnline, "OK");
                    }
                    else
                    {
                        _logger.LogWarning("GetChargePointConnectionStatus => HTTP {0} for chargepoint {1}", response.StatusCode, chargePointId);
                        return (false, false, $"Server returned: {response.StatusCode}");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetChargePointConnectionStatus => Exception for chargepoint {0}: {1}", chargePointId, ex.Message);
                return (false, false, ex.Message);
            }
        }

        private async Task<ChargingSessionDto> MapToChargingSessionDto(Database.EVCDTO.ChargingSession session)
        {
            var chargingStation = await _dbContext.ChargingStations
                .FirstOrDefaultAsync(cs => cs.RecId == session.ChargingStationID);

            var chargingGun = await _dbContext.ChargingGuns
                .FirstOrDefaultAsync(cg => cg.ChargingStationId == session.ChargingStationID && cg.RecId == session.ChargingGunId);

            var connectorStatus = await _dbContext.ConnectorStatuses
                    .FirstOrDefaultAsync(cs => cs.ChargePointId == chargingStation.ChargingPointId
                        && cs.ConnectorId == int.Parse(chargingGun.ConnectorId) && cs.Active == 1);

            string chargingHubName = null;
            var chargingHub = await _dbContext.ChargingHubs
                    .FirstOrDefaultAsync(ch => ch.RecId == chargingStation.ChargingHubId);
            chargingHubName = chargingHub?.ChargingHubName;

            var isActive = session.EndTime == DateTime.MinValue;
            var endTime = session.EndTime == DateTime.MinValue ? (DateTime?)null : session.EndTime;
            var duration = isActive
                ? DateTime.UtcNow - session.StartTime
                : (endTime.HasValue ? endTime.Value - session.StartTime : TimeSpan.Zero);

            // Handle negative durations - set to zero if negative
            if (duration.TotalSeconds < 0)
            {
                duration = TimeSpan.Zero;
            }

            return new ChargingSessionDto
            {
                RecId = session.RecId,
                ChargingGunId = session.ChargingGunId,
                ChargingStationId = session.ChargingStationID,
                ChargingStationName = chargingStation?.ChargingPointId,
                ChargingHubName = chargingHubName,
                ChargingHub = chargingHub != null ? new ChargingHubDto
                {
                    RecId = chargingHub.RecId,
                    ChargingHubName = chargingHub.ChargingHubName,
                    Latitude = chargingHub.Latitude,
                    Active = chargingHub.Active,
                    CreatedOn = chargingHub.CreatedOn,
                    UpdatedOn = chargingHub.UpdatedOn
                } : new ChargingHubDto(),
                ChargingGun = chargingGun,
                ConnectorName = connectorStatus.ConnectorName,
                StartMeterReading = session.StartMeterReading,
                EndMeterReading = session.EndMeterReading,
                EnergyTransmitted = session.EnergyTransmitted,
                StartTime = session.StartTime,
                EndTime = endTime,
                ChargingSpeed = session.ChargingSpeed,
                ChargingTariff = session.ChargingTariff,
                ChargingTotalFee = session.ChargingTotalFee,
                Status = isActive ? "Active" : "Completed",
                Duration = duration,
                Active = session.Active,
                CreatedOn = session.CreatedOn,
                UpdatedOn = session.UpdatedOn,
                SoCStart = session.SoCStart,
                SoCEnd = session.SoCEnd,
                SoCLastUpdate = session.SoCLastUpdate,
                // Session Limits
                EnergyLimit = session.EnergyLimit,
                CostLimit = session.CostLimit,
                TimeLimit = session.TimeLimit,
                BatteryIncreaseLimit = session.BatteryIncreaseLimit,
                UserId = session.UserId,
                StartSource = session.StartSource ?? Database.Autocharge.StartSourceApp,
                // Recorded reason only; the details endpoint adds the wallet fallback for legacy rows
                StopReason = SessionStopReasonMapper.ForChargingSession(session)
            };
        }

        // Fast mapping using pre-loaded data to avoid N+1 queries
        private ChargingSessionDto MapToChargingSessionDtoFast(
            Database.EVCDTO.ChargingSession session,
            Dictionary<string, Database.EVCDTO.ChargingStation> stations,
            Dictionary<string, Database.EVCDTO.ChargingHub> hubs,
            Dictionary<string, Database.EVCDTO.ChargingGuns> guns,
            Dictionary<string, Database.ConnectorStatus> connectorStatuses,
            LiveSessionValues live = null)
        {
            Database.EVCDTO.ChargingStation chargingStation = null;
            stations.TryGetValue(session.ChargingStationID, out chargingStation);

            Database.EVCDTO.ChargingGuns chargingGun = null;
            guns.TryGetValue($"{session.ChargingStationID}_{session.ChargingGunId}", out chargingGun);

            Database.ConnectorStatus connectorStatus = null;
            if (chargingStation != null && chargingGun != null)
            {
                connectorStatuses.TryGetValue($"{chargingStation.ChargingPointId}_{chargingGun.ConnectorId}", out connectorStatus);
            }

            string chargingHubName = null;
            var hub = new ChargingHub();
            if (chargingStation != null && hubs.TryGetValue(chargingStation.ChargingHubId, out hub))
            {
                chargingHubName = hub.ChargingHubName;
            }

            var isActive = session.EndTime == DateTime.MinValue;
            var endTime = session.EndTime == DateTime.MinValue ? (DateTime?)null : session.EndTime;
            var duration = isActive
                ? DateTime.UtcNow - session.StartTime
                : (endTime.HasValue ? endTime.Value - session.StartTime : TimeSpan.Zero);

            // Handle negative durations - set to zero if negative
            if (duration.TotalSeconds < 0)
            {
                duration = TimeSpan.Zero;
            }

            return new ChargingSessionDto
            {
                RecId = session.RecId,
                ChargingGunId = session.ChargingGunId,
                ChargingStationId = session.ChargingStationID,
                ChargingStationName = chargingStation?.ChargingPointId,
                ChargingHubName = chargingHubName,
                ChargingHub = chargingStation != null && hub != null
                    ? new ChargingHubDto
                    {
                        RecId = hub.RecId,
                        ChargingHubName = hub.ChargingHubName,
                        Latitude = hub.Latitude,
                        Longitude = hub.Longitude,
                        AddressLine1 = hub.AddressLine1, // add more
                        Active = hub.Active,
                        CreatedOn = hub.CreatedOn,
                        UpdatedOn = hub.UpdatedOn
                    }
                    : new ChargingHubDto(),
                ChargingGun = chargingGun,
                ConnectorName = connectorStatus?.ConnectorName,
                StartMeterReading = session.StartMeterReading,
                EndMeterReading = session.EndMeterReading,
                CurrentMeterReading = isActive ? (live?.MeterKwh ?? connectorStatus?.LastMeter) : null,
                // Active: running values (fee incl. GST, as it will be billed); completed: what was billed
                EnergyTransmitted = live != null ? live.EnergyKwh.ToString("F3", CultureInfo.InvariantCulture) : session.EnergyTransmitted,
                StartTime = session.StartTime,
                EndTime = endTime,
                ChargingSpeed = live != null ? live.AverageKw.ToString("F2", CultureInfo.InvariantCulture) : session.ChargingSpeed,
                ChargingTariff = session.ChargingTariff,
                ChargingTotalFee = live != null ? live.FeeInr.ToString("F2", CultureInfo.InvariantCulture) : session.ChargingTotalFee,
                IsLiveEstimate = live != null,
                Status = isActive ? "Active" : "Completed",
                Duration = duration,
                Active = session.Active,
                CreatedOn = session.CreatedOn,
                UpdatedOn = session.UpdatedOn,
                SoCStart = session.SoCStart,
                SoCEnd = session.SoCEnd,
                SoCLastUpdate = session.SoCLastUpdate,
                // Session Limits
                EnergyLimit = session.EnergyLimit,
                CostLimit = session.CostLimit,
                TimeLimit = session.TimeLimit,
                BatteryIncreaseLimit = session.BatteryIncreaseLimit,
                UserId = session.UserId,
                StartSource = session.StartSource ?? Database.Autocharge.StartSourceApp,
                // Recorded reason only; the details endpoint adds the wallet fallback for legacy rows
                StopReason = SessionStopReasonMapper.ForChargingSession(session)
            };
        }

        /// <summary>
        /// Returns the RecId of another session on the same OCPP transaction that has already been
        /// charged (in the DB, or earlier in the current batch via <paramref name="billedInThisRun"/>),
        /// or null. One charge must only be billed once, even if several sessions point at it.
        /// Zero-amount debit rows (zero-energy closes, earlier duplicates) do not count as billed.
        /// </summary>
        private async Task<string> FindSessionAlreadyBilledForTransactionAsync(
            Database.EVCDTO.ChargingSession session,
            IReadOnlyDictionary<int, string> billedInThisRun = null)
        {
            if (!session.TransactionId.HasValue)
                return null;

            int txnId = session.TransactionId.Value;
            if (billedInThisRun != null && billedInThisRun.TryGetValue(txnId, out var billedSessionId) &&
                billedSessionId != session.RecId)
                return billedSessionId;

            return await (from w in _dbContext.WalletTransactionLogs
                          join s in _dbContext.ChargingSessions on w.ChargingSessionId equals s.RecId
                          where s.TransactionId == txnId &&
                                s.RecId != session.RecId &&
                                w.TransactionType == "Debit" &&
                                w.Active == 1 &&
                                w.PreviousCreditBalance != w.CurrentCreditBalance
                          orderby w.CreatedOn
                          select s.RecId)
                         .FirstOrDefaultAsync();
        }

        private enum LiveSessionBillingState
        {
            /// <summary>Still open in the DB and not charged yet: safe to close and bill.</summary>
            OpenNotBilled,
            /// <summary>Still open in the DB but a debit already exists: close it without charging again.</summary>
            OpenAlreadyBilled,
            /// <summary>Already ended / deactivated in the DB (e.g. the user stopped it meanwhile): leave it alone.</summary>
            Closed
        }

        /// <summary>
        /// Reads the session's CURRENT state from the DB, bypassing the snapshot CheckSessionLimits loaded at
        /// the start of its run (which can be minutes old while it waits on chargers). Background closes
        /// must call this right before billing so they never bill a session the user already ended and paid.
        /// </summary>
        private async Task<LiveSessionBillingState> GetLiveSessionBillingStateAsync(string sessionId)
        {
            var live = await _dbContext.ChargingSessions
                .AsNoTracking()
                .Where(s => s.RecId == sessionId)
                .Select(s => new { s.Active, s.EndTime })
                .FirstOrDefaultAsync();

            if (live == null || live.Active != 1 || live.EndTime != DateTime.MinValue)
                return LiveSessionBillingState.Closed;

            bool hasDebit = await _dbContext.WalletTransactionLogs
                .AnyAsync(w => w.ChargingSessionId == sessionId && w.TransactionType == "Debit" && w.Active == 1);

            return hasDebit ? LiveSessionBillingState.OpenAlreadyBilled : LiveSessionBillingState.OpenNotBilled;
        }

        /// <summary>
        /// After a failed close/bill in a CheckSessionLimits run: reload the session from the DB so its pending
        /// in-memory changes (EndTime, fee, ...) can't be persisted by a later SaveChanges in the same run without
        /// the matching wallet entry. The next run retries it.
        /// </summary>
        private async Task DiscardSessionChangesAsync(Database.EVCDTO.ChargingSession session)
        {
            try
            {
                var entry = _dbContext.Entry(session);
                if (entry.State != EntityState.Detached)
                    await entry.ReloadAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not discard pending changes of session {SessionId}", session.RecId);
            }
        }

        private async Task<(bool Success, string Message)> CallOCPPStartTransaction(string chargePointId, int connectorId, string chargeTagId)
        {
            string serverApiUrl = _config.GetValue<string>("ServerApiUrl");
            string apiKeyConfig = _config.GetValue<string>("ApiKey");

            if (string.IsNullOrEmpty(serverApiUrl))
            {
                _logger.LogWarning("CallOCPPStartTransaction: ServerApiUrl not configured");
                return (false, "OCPP server URL not configured");
            }

            try
            {
                using (var httpClient = new HttpClient())
                {
                    if (!serverApiUrl.EndsWith('/'))
                    {
                        serverApiUrl += "/";
                    }
                    Uri uri = new Uri(serverApiUrl);
                    uri = new Uri(uri, $"StartTransaction/{Uri.EscapeDataString(chargePointId)}/{connectorId}/{Uri.EscapeDataString(chargeTagId)}");
                    httpClient.Timeout = new TimeSpan(0, 0, 60);

                    if (!string.IsNullOrWhiteSpace(apiKeyConfig))
                    {
                        httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKeyConfig);
                    }

                    HttpResponseMessage response = await httpClient.GetAsync(uri);

                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        string jsonResult = await response.Content.ReadAsStringAsync();
                        if (!string.IsNullOrEmpty(jsonResult))
                        {
                            dynamic jsonObject = JsonConvert.DeserializeObject(jsonResult);
                            string status = jsonObject.status;

                            _logger.LogInformation($"OCPP StartTransaction result: {status}");

                            switch (status)
                            {
                                case "Accepted":
                                    return (true, "Transaction accepted by charge point");
                                case "Rejected":
                                    return (false, "Transaction rejected by charge point");
                                case "Timeout":
                                    return (false, "Charge point did not respond in time");
                                default:
                                    return (false, $"Unknown status: {status}");
                            }
                        }
                        return (false, "Empty response from OCPP server");
                    }
                    else if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        return (false, "Charge point is offline");
                    }
                    else
                    {
                        _logger.LogError($"OCPP API returned status: {response.StatusCode}");
                        return (false, "OCPP server returned error");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error calling OCPP StartTransaction API");
                return (false, $"Error communicating with OCPP server: {ex.Message}");
            }
        }

        /// <summary>
        /// Stops a transaction via the OCPP server. Pass transactionId whenever it is known so a
        /// stale transaction can never cause a different (running) transaction to be stopped.
        /// </summary>
        private Task<OcppStopResult> CallOCPPStopTransaction(string chargePointId, int connectorId, int? transactionId = null, int timeoutSeconds = 60)
        {
            return OcppStopTransactionClient.StopAsync(_config, _logger, chargePointId, connectorId, transactionId, timeoutSeconds);
        }

        /// <summary>
        /// Returns the first transaction started on the same charge point/connector after the given one,
        /// or null if the given transaction is still the latest on its connector.
        /// </summary>
        private Task<Database.Transaction> FindSupersedingTransaction(Database.Transaction transaction)
        {
            return _dbContext.Transactions
                .AsNoTracking()
                .Where(t => t.ChargePointId == transaction.ChargePointId &&
                            t.ConnectorId == transaction.ConnectorId &&
                            t.TransactionId > transaction.TransactionId)
                .OrderBy(t => t.TransactionId)
                .FirstOrDefaultAsync();
        }

        /// <summary>
        /// Closes a transaction record that the charger will never close on its own
        /// (charger offline/rejecting, or a newer transaction already runs on the connector).
        /// </summary>
        private static void MarkTransactionStaleClosed(Database.Transaction transaction, double? lastKnownMeter, string reason)
        {
            transaction.StopTime = DateTime.UtcNow;
            transaction.MeterStop = lastKnownMeter.HasValue && lastKnownMeter.Value >= transaction.MeterStart
                ? lastKnownMeter.Value
                : transaction.MeterStart;
            transaction.StopReason = reason;
        }

        private async Task<(bool Success, string Message)> CallOCPPUnlockConnector(string chargePointId, int connectorId)
        {
            string serverApiUrl = _config.GetValue<string>("ServerApiUrl");
            string apiKeyConfig = _config.GetValue<string>("ApiKey");

            if (string.IsNullOrEmpty(serverApiUrl))
            {
                _logger.LogWarning("CallOCPPUnlockConnector: ServerApiUrl not configured");
                return (false, "OCPP server URL not configured");
            }

            try
            {
                using (var httpClient = new HttpClient())
                {
                    if (!serverApiUrl.EndsWith('/'))
                    {
                        serverApiUrl += "/";
                    }
                    Uri uri = new Uri(serverApiUrl);
                    uri = new Uri(uri, $"UnlockConnector/{Uri.EscapeDataString(chargePointId)}/{connectorId}");
                    httpClient.Timeout = new TimeSpan(0, 0, 60);

                    if (!string.IsNullOrWhiteSpace(apiKeyConfig))
                    {
                        httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKeyConfig);
                    }

                    HttpResponseMessage response = await httpClient.GetAsync(uri);

                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        string jsonResult = await response.Content.ReadAsStringAsync();
                        if (!string.IsNullOrEmpty(jsonResult))
                        {
                            dynamic jsonObject = JsonConvert.DeserializeObject(jsonResult);
                            string status = jsonObject.status;

                            _logger.LogInformation($"OCPP UnlockConnector result: {status}");

                            switch (status)
                            {
                                case "Unlocked":
                                    return (true, "Connector unlocked successfully");
                                case "UnlockFailed":
                                    return (false, "Failed to unlock connector");
                                case "OngoingAuthorizedTransaction":
                                    return (false, "Cannot unlock - ongoing authorized transaction");
                                case "UnknownConnector":
                                    return (false, "Unknown connector");
                                case "NotSupported":
                                    return (false, "Unlock not supported by charge point");
                                case "Timeout":
                                    return (false, "Charge point did not respond in time");
                                default:
                                    return (false, $"Unknown status: {status}");
                            }
                        }
                        return (false, "Empty response from OCPP server");
                    }
                    else if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        return (false, "Charge point is offline");
                    }
                    else
                    {
                        _logger.LogError($"OCPP API returned status: {response.StatusCode}");
                        return (false, "OCPP server returned error");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error calling OCPP UnlockConnector API");
                return (false, $"Error communicating with OCPP server: {ex.Message}");
            }
        }

        private async Task<(bool Success, string Message)> CallOCPPReset(string chargePointId)
        {
            string serverApiUrl = _config.GetValue<string>("ServerApiUrl");
            string apiKeyConfig = _config.GetValue<string>("ApiKey");

            if (string.IsNullOrEmpty(serverApiUrl))
            {
                _logger.LogWarning("CallOCPPReset: ServerApiUrl not configured");
                return (false, "OCPP server URL not configured");
            }

            try
            {
                using (var httpClient = new HttpClient())
                {
                    if (!serverApiUrl.EndsWith('/'))
                    {
                        serverApiUrl += "/";
                    }
                    Uri uri = new Uri(serverApiUrl);
                    uri = new Uri(uri, $"Reset/{Uri.EscapeDataString(chargePointId)}");
                    httpClient.Timeout = new TimeSpan(0, 0, 60);

                    if (!string.IsNullOrWhiteSpace(apiKeyConfig))
                    {
                        httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKeyConfig);
                    }

                    HttpResponseMessage response = await httpClient.GetAsync(uri);

                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        string jsonResult = await response.Content.ReadAsStringAsync();
                        if (!string.IsNullOrEmpty(jsonResult))
                        {
                            dynamic jsonObject = JsonConvert.DeserializeObject(jsonResult);
                            string status = jsonObject.status;

                            _logger.LogInformation($"OCPP Reset result: {status}");

                            switch (status)
                            {
                                case "Accepted":
                                    return (true, "Reset accepted by charge point");
                                case "Rejected":
                                    return (false, "Reset rejected by charge point");
                                case "Scheduled":
                                    return (true, "Reset scheduled by charge point");
                                case "Timeout":
                                    return (false, "Charge point did not respond in time");
                                default:
                                    return (false, $"Unknown status: {status}");
                            }
                        }
                        return (false, "Empty response from OCPP server");
                    }
                    else if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        return (false, "Charge point is offline");
                    }
                    else
                    {
                        _logger.LogError($"OCPP API returned status: {response.StatusCode}");
                        return (false, "OCPP server returned error");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error calling OCPP Reset API");
                return (false, $"Error communicating with OCPP server: {ex.Message}");
            }
        }

        private async Task<(bool Success, double? SoC, DateTime? Timestamp, int? TransactionId, string Message)> GetCachedSoC(string chargePointId, int connectorId, int maxAgeMinutes = 5)
        {
            try
            {
                string serverApiUrl = _config.GetValue<string>("ServerApiUrl");
                if (string.IsNullOrEmpty(serverApiUrl))
                {
                    _logger.LogError("GetCachedSoC => ServerApiUrl not configured");
                    return (false, null, null, null, "Server API URL not configured");
                }

                string apiKeyConfig = _config.GetValue<string>("ApiKey");
                string apiKey = (apiKeyConfig != null) ? apiKeyConfig : string.Empty;

                using (var httpClient = new HttpClient())
                {
                    if (!serverApiUrl.EndsWith('/'))
                    {
                        serverApiUrl += '/';
                    }

                    httpClient.BaseAddress = new Uri(serverApiUrl);
                    httpClient.Timeout = TimeSpan.FromSeconds(10);

                    if (!string.IsNullOrEmpty(apiKey))
                    {
                        httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKey);
                    }

                    string url = $"SoC/GetSoC?chargePointId={Uri.EscapeDataString(chargePointId)}&connectorId={connectorId}&maxAgeMinutes={maxAgeMinutes}";

                    _logger.LogTrace("GetCachedSoC => Calling: {0}", url);

                    HttpResponseMessage response = await httpClient.GetAsync(url);
                    string jsonResponse = await response.Content.ReadAsStringAsync();

                    if (response.IsSuccessStatusCode)
                    {
                        var apiResponse = JsonConvert.DeserializeObject<dynamic>(jsonResponse);

                        if (apiResponse?.success == true && apiResponse?.data != null)
                        {
                            double? soc = apiResponse.data.soC;
                            DateTime? timestamp = apiResponse.data.timestamp;
                            int? transactionId = apiResponse.data.transactionId;

                            _logger.LogInformation("GetCachedSoC => Retrieved SoC: {0}% for {1}/{2}",
                                soc, chargePointId, connectorId);

                            return (true, soc, timestamp, transactionId, "SoC retrieved successfully");
                        }
                        else
                        {
                            _logger.LogInformation("GetCachedSoC => No cached SoC data available");
                            return (true, null, null, null, "No recent SoC data available");
                        }
                    }
                    else
                    {
                        _logger.LogError("GetCachedSoC => HTTP error: {0} - {1}", response.StatusCode, jsonResponse);
                        return (false, null, null, null, $"Server returned: {response.StatusCode}");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetCachedSoC => Exception: {0}", ex.Message);
                return (false, null, null, null, ex.Message);
            }
        }

        /// <summary>
        /// Clear cached SoC on OCPP Server
        /// </summary>
        private async Task<(bool Success, string Message)> ClearCachedSoC(string chargePointId, int connectorId)
        {
            try
            {
                string serverApiUrl = _config.GetValue<string>("ServerApiUrl");
                if (string.IsNullOrEmpty(serverApiUrl))
                {
                    _logger.LogError("ClearCachedSoC => ServerApiUrl not configured");
                    return (false, "Server API URL not configured");
                }

                string apiKeyConfig = _config.GetValue<string>("ApiKey");
                string apiKey = (apiKeyConfig != null) ? apiKeyConfig : string.Empty;

                using (var httpClient = new HttpClient())
                {
                    if (!serverApiUrl.EndsWith('/'))
                    {
                        serverApiUrl += '/';
                    }

                    httpClient.BaseAddress = new Uri(serverApiUrl);
                    httpClient.Timeout = TimeSpan.FromSeconds(10);

                    if (!string.IsNullOrEmpty(apiKey))
                    {
                        httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKey);
                    }

                    var requestBody = new
                    {
                        ChargePointId = chargePointId,
                        ConnectorId = connectorId
                    };

                    var content = new StringContent(
                        JsonConvert.SerializeObject(requestBody),
                        System.Text.Encoding.UTF8,
                        "application/json");

                    // ServerApiUrl already ends in ".../API/" (same as GetCachedSoC) - "API/SoC/ClearSoC" used to
                    // resolve to /API/API/SoC/ClearSoC => 404, so the cache was never cleared after a session.
                    HttpResponseMessage response = await httpClient.PostAsync("SoC/ClearSoC", content);
                    string jsonResponse = await response.Content.ReadAsStringAsync();

                    if (response.IsSuccessStatusCode)
                    {
                        _logger.LogInformation("ClearCachedSoC => SoC cache cleared for {0}/{1}", chargePointId, connectorId);
                        return (true, "SoC cache cleared");
                    }
                    else
                    {
                        _logger.LogError("ClearCachedSoC => HTTP error: {0} - {1}", response.StatusCode, jsonResponse);
                        return (false, $"Server returned: {response.StatusCode}");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ClearCachedSoC => Exception: {0}", ex.Message);
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// Check if a session has violated any of its configured limits
        /// </summary>
        private async Task<SessionLimitCheckDto> CheckSessionLimitViolations(Database.EVCDTO.ChargingSession session)
        {
            var result = new SessionLimitCheckDto
            {
                SessionId = session.RecId,
                ChargingStationId = session.ChargingStationID,
                UserId = session.UserId,
                HasViolations = false,
                LimitStatus = new SessionLimitStatus()
            };

            // Get charging station and connector status for real-time data
            var chargingStation = await _dbContext.ChargingStations
                .FirstOrDefaultAsync(cs => cs.RecId == session.ChargingStationID);

            var chargingGun = await _dbContext.ChargingGuns
                .FirstOrDefaultAsync(cg => cg.ChargingStationId == session.ChargingStationID && cg.RecId == session.ChargingGunId);

            ConnectorStatus connectorStatus = null;
            int connectorId = Convert.ToInt32(chargingGun.ConnectorId);
            if (chargingStation != null)
            {
                connectorStatus = await _dbContext.ConnectorStatuses
                    .FirstOrDefaultAsync(cs => cs.ChargePointId == chargingStation.ChargingPointId
                        && cs.ConnectorId == connectorId && cs.Active == 1);
            }

            // Calculate current session metrics
            double energyConsumed = 0;
            double currentCost = 0;
            double.TryParse(session.StartMeterReading, out double startMeter);

            if (connectorStatus?.LastMeter != null)
            {
                energyConsumed = connectorStatus.LastMeter.Value - startMeter;
                result.LimitStatus.EnergyConsumed = Math.Round(energyConsumed, 2);
            }
            else if (double.TryParse(session.EnergyTransmitted, out double storedEnergy))
            {
                energyConsumed = storedEnergy;
                result.LimitStatus.EnergyConsumed = Math.Round(energyConsumed, 2);
            }

            // Same tariff the session is billed at: the one locked at start (gun's current tariff only as fallback)
            if ((double.TryParse(session.ChargingTariff, out double tariff) && tariff > 0) ||
                double.TryParse(chargingGun.ChargerTariff, out tariff))
            {
                currentCost = energyConsumed * tariff * 1.18;
                result.LimitStatus.CurrentCost = Math.Round(currentCost, 2);
            }

            var elapsedTime = DateTime.UtcNow - session.StartTime;
            int elapsedMinutes = (int)elapsedTime.TotalMinutes;
            result.LimitStatus.ElapsedMinutes = elapsedMinutes;

            double? batteryIncrease = null;

            // Try to get current SoC
            if (chargingStation != null && connectorId > 0)
            {
                var socResult = await GetCachedSoC(chargingStation.ChargingPointId, connectorId, maxAgeMinutes: 5);

                if (socResult.Success && socResult.SoC.HasValue)
                {
                    if (!session.SoCStart.HasValue)
                    {
                        session.SoCStart = socResult.SoC;
                        session.SoCLastUpdate = socResult.Timestamp;
                    }
                    else
                    {
                        session.SoCLastUpdate = socResult.Timestamp;
                        session.SoCEnd = socResult.SoC;
                    }
                    // Write ONLY the SoC columns. `session` can be a snapshot loaded at the start of a
                    // CheckSessionLimits run; Update() would write every column back and could reopen a
                    // session the user ended meanwhile (EndTime → MinValue), which then got billed twice.
                    if (_dbContext.Entry(session).State == EntityState.Detached)
                        _dbContext.ChargingSessions.Attach(session);
                    var sessionEntry = _dbContext.Entry(session);
                    sessionEntry.Property(s => s.SoCStart).IsModified = true;
                    sessionEntry.Property(s => s.SoCEnd).IsModified = true;
                    sessionEntry.Property(s => s.SoCLastUpdate).IsModified = true;
                    await _dbContext.SaveChangesAsync();
                    batteryIncrease = socResult.SoC.Value - session.SoCStart.Value;
                    result.LimitStatus.BatteryIncrease = Math.Round(batteryIncrease.Value, 1);
                }
            }
            else if (session.SoCEnd.HasValue)
            {
                batteryIncrease = session.SoCEnd.Value - session.SoCStart.Value;
                result.LimitStatus.BatteryIncrease = Math.Round(batteryIncrease.Value, 1);
            }

            // Check Energy Limit
            if (session.EnergyLimit.HasValue && energyConsumed > 0)
            {
                result.LimitStatus.EnergyLimit = session.EnergyLimit.Value;
                result.LimitStatus.EnergyPercentage = Math.Round((energyConsumed / session.EnergyLimit.Value) * 100, 1);

                if (energyConsumed >= session.EnergyLimit.Value)
                {
                    result.HasViolations = true;
                    result.ViolatedLimits.Add($"Energy: {energyConsumed:F2} kWh >= {session.EnergyLimit.Value:F2} kWh limit");
                }
            }

            // Check Cost Limit
            if (session.CostLimit.HasValue && currentCost > 0)
            {
                result.LimitStatus.CostLimit = session.CostLimit.Value;
                result.LimitStatus.CostPercentage = Math.Round((currentCost / session.CostLimit.Value) * 100, 1);

                if (currentCost >= session.CostLimit.Value)
                {
                    result.HasViolations = true;
                    result.ViolatedLimits.Add($"Cost: {currentCost:F2} >= {session.CostLimit.Value:F2} limit");
                }
            }

            // Check Wallet Balance — stop session if current cost has exceeded the user's available balance
            if (currentCost > 0)
            {
                var lastWalletTx = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == session.UserId && w.Active == 1)
                    .OrderByDescending(w => w.CreatedOn)
                    .FirstOrDefaultAsync();

                if (lastWalletTx != null && decimal.TryParse(lastWalletTx.CurrentCreditBalance, out var walletBalance))
                {
                    if ((decimal)currentCost >= walletBalance)
                    {
                        result.HasViolations = true;
                        result.ViolatedLimits.Add($"Balance: cost ₹{currentCost:F2} >= wallet balance ₹{walletBalance:F2}");
                    }
                }
            }

            // Check Time Limit
            if (session.TimeLimit.HasValue)
            {
                result.LimitStatus.TimeLimit = session.TimeLimit.Value;
                result.LimitStatus.TimePercentage = Math.Round((elapsedMinutes / (double)session.TimeLimit.Value) * 100, 1);

                if (elapsedMinutes >= session.TimeLimit.Value)
                {
                    result.HasViolations = true;
                    result.ViolatedLimits.Add($"Time: {elapsedMinutes} min >= {session.TimeLimit.Value} min limit");
                }
            }

            // Check Battery Increase Limit
            if (session.BatteryIncreaseLimit.HasValue && batteryIncrease.HasValue)
            {
                result.LimitStatus.BatteryIncreaseLimit = session.BatteryIncreaseLimit.Value;
                result.LimitStatus.BatteryPercentage = Math.Round((batteryIncrease.Value / session.BatteryIncreaseLimit.Value) * 100, 1);

                if (batteryIncrease.Value >= session.BatteryIncreaseLimit.Value)
                {
                    result.HasViolations = true;
                    result.ViolatedLimits.Add($"Battery: +{batteryIncrease.Value:F1}% >= +{session.BatteryIncreaseLimit.Value:F1}% limit");
                }
            }

            return result;
        }
        #endregion

        #region Charging Estimation
        /// <summary>
        /// Get charging estimation for energy, cost, time, kilometres, and battery increase
        /// </summary>
        [HttpPost("estimate-charging")]
        public async Task<IActionResult> EstimateCharging([FromBody] ChargingEstimationRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new ChargingEstimationResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Get charging gun details
                var chargingGun = await _dbContext.ChargingGuns
                    .FirstOrDefaultAsync(g => g.RecId == request.ChargingGunId
                        && g.ChargingStationId == request.ChargingStationId
                        && g.ConnectorId == request.ConnectorId
                        && g.Active == 1);

                if (chargingGun == null)
                {
                    return Ok(new ChargingEstimationResponseDto
                    {
                        Success = false,
                        Message = "Charging gun not found or inactive"
                    });
                }

                // Parse charger capacity (power output)
                if (!double.TryParse(chargingGun.PowerOutput, out double powerOutputKw) || powerOutputKw <= 0)
                {
                    return Ok(new ChargingEstimationResponseDto
                    {
                        Success = false,
                        Message = "Invalid charger power output"
                    });
                }

                // Parse tariff
                if (!double.TryParse(chargingGun.ChargerTariff, out double tariff) || tariff < 0)
                {
                    tariff = 0; // Default to 0 if not available
                }

                // Get charger type if available
                string chargerType = "Unknown";
                if (!string.IsNullOrEmpty(chargingGun.ChargerTypeId))
                {
                    var chargerTypeMaster = await _dbContext.ChargerTypeMasters
                        .FirstOrDefaultAsync(ct => ct.RecId == chargingGun.ChargerTypeId && ct.Active == 1);
                    if (chargerTypeMaster != null)
                    {
                        chargerType = chargerTypeMaster.ChargerType;
                    }
                }

                // Default car assumptions (typical electric vehicle in India)
                double batteryCapacity = request.BatteryCapacity ?? 40.0; // Default 40 kWh
                double efficiencyKmPerKwh = 4.5; // Average efficiency: 4.5 km/kWh
                double chargingEfficiency = 0.90; // 90% charging efficiency (accounting for losses)

                // Adjust charging efficiency based on charger type
                if (chargerType.ToLower().Contains("dc") || chargerType.ToLower().Contains("fast"))
                {
                    chargingEfficiency = 0.87; // DC fast charging slightly less efficient
                }

                // Determine energy to be charged
                double energyKwh = 0;
                double timeHours = 0;

                // Priority order for energy calculation:
                // 1. Specific energy request (DesiredEnergy)
                // 2. Budget/cost-based request (DesiredCost)
                // 3. Time-based request (DesiredDuration)
                // 4. Default to 1 hour

                if (request.DesiredEnergy.HasValue && request.DesiredEnergy.Value > 0)
                {
                    // User specified exact energy amount
                    energyKwh = request.DesiredEnergy.Value;
                }
                else if (request.DesiredCost.HasValue && request.DesiredCost.Value > 0 && tariff > 0)
                {
                    // Calculate energy based on budget: Energy = Cost / (Tariff × 1.18)
                    // The 1.18 accounts for 18% GST on the energy cost
                    double costBeforeTax = request.DesiredCost.Value / 1.18;
                    energyKwh = costBeforeTax / tariff;
                }
                else if (request.DesiredDuration.HasValue && request.DesiredDuration.Value > 0)
                {
                    // Calculate energy based on duration: Energy = Power × Time × Efficiency
                    timeHours = request.DesiredDuration.Value / 60.0;
                    energyKwh = powerOutputKw * timeHours * chargingEfficiency;
                }
                else
                {
                    // Default: Estimate for 1 hour of charging
                    energyKwh = powerOutputKw * 1.0 * chargingEfficiency;
                }

                // Cap energy at battery capacity if battery info is provided
                if (request.CurrentBatteryPercentage.HasValue && request.CurrentBatteryPercentage.Value >= 0)
                {
                    double currentSoC = request.CurrentBatteryPercentage.Value;
                    double availableCapacity = batteryCapacity * ((100 - currentSoC) / 100.0);
                    energyKwh = Math.Min(energyKwh, availableCapacity);
                }
                else
                {
                    // If no current SoC, assume we can charge up to 80% of battery (20% to 100%)
                    double maxChargeable = batteryCapacity;
                    energyKwh = Math.Min(energyKwh, maxChargeable);
                }

                // Calculate time required
                timeHours = energyKwh / (powerOutputKw * chargingEfficiency);
                double timeMinutes = timeHours * 60;

                // Calculate cost
                double energyCost = energyKwh * tariff;
                double taxAmount = energyCost * 0.18; // 18% GST
                double totalCostWithTax = energyCost + taxAmount;

                // Calculate kilometres that can be added
                double kilometres = energyKwh * efficiencyKmPerKwh;

                // Calculate battery increase percentage
                double batteryIncrease = (energyKwh / batteryCapacity) * 100;

                // Calculate cost per kilometre
                double costPerKm = kilometres > 0 ? totalCostWithTax / kilometres : 0;

                var response = new ChargingEstimationResponseDto
                {
                    Success = true,
                    Message = "Estimation calculated successfully",
                    EstimatedEnergy = Math.Round(energyKwh, 2),
                    EstimatedCost = Math.Round(energyCost, 2),
                    EstimatedCostWithTax = Math.Round(totalCostWithTax, 2),
                    EstimatedTimeMinutes = Math.Round(timeMinutes, 1),
                    EstimatedTimeHours = Math.Round(timeHours, 2),
                    EstimatedKilometres = Math.Round(kilometres, 1),
                    EstimatedBatteryIncrease = Math.Round(batteryIncrease, 1),
                    Charger = new ChargerDetails
                    {
                        PowerOutput = powerOutputKw,
                        Tariff = tariff,
                        ChargerType = chargerType,
                        ConnectorId = chargingGun.ConnectorId
                    },
                    Car = new CarAssumptions
                    {
                        BatteryCapacity = batteryCapacity,
                        Efficiency = efficiencyKmPerKwh,
                        CurrentBatteryPercentage = request.CurrentBatteryPercentage,
                        ChargingEfficiency = chargingEfficiency
                    },
                    CostDetails = new CostBreakdown
                    {
                        EnergyCost = Math.Round(energyCost, 2),
                        TaxAmount = Math.Round(taxAmount, 2),
                        TotalCost = Math.Round(totalCostWithTax, 2),
                        CostPerKm = Math.Round(costPerKm, 2),
                        TariffApplied = tariff,
                        Currency = "₹",
                        CGST = Math.Round(taxAmount / 2, 2),
                        SGST = Math.Round(taxAmount / 2, 2)
                    }
                };

                _logger.LogInformation($"Charging estimation calculated: {energyKwh:F2} kWh, ₹{totalCostWithTax:F2}, {timeMinutes:F1} min, {kilometres:F1} km, +{batteryIncrease:F1}%");

                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error calculating charging estimation");
                return Ok(new ChargingEstimationResponseDto
                {
                    Success = false,
                    Message = $"Error calculating estimation: {ex.Message}"
                });
            }
        }

        #endregion
    }
}
