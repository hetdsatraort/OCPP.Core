using System;
using System.Collections.Generic;

namespace OCPP.Core.Management.Models.UnifiedCharging
{
    public class UnifiedChargingResponseDto
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public object Data { get; set; }
    }

    public class UnifiedConnectorDto
    {
        public string Id { get; set; }
        public ProviderType ProviderType { get; set; }
        /// <summary>
        /// Raw native connector id — the OCPP connector number for Local, the CPO-assigned OCPI
        /// connector id for Partner (free text, often a GUID). Not meant for display; use
        /// <see cref="ConnectorNumber"/> / <see cref="DisplayName"/>.
        /// </summary>
        public string ConnectorId { get; set; }
        /// <summary>
        /// Human-friendly 1-based number within the connector's station. Equals ConnectorId when
        /// every connector on the station has a distinct positive-integer id; otherwise the
        /// connectors are numbered 1..n in a stable order.
        /// </summary>
        public int ConnectorNumber { get; set; }
        /// <summary>"Connector {ConnectorNumber}" — what to show users.</summary>
        public string DisplayName { get; set; }
        /// <summary>Optional admin-set connector name from OCPP ConnectorStatus; Local only.</summary>
        public string ConnectorName { get; set; }
        public string ChargerTypeName { get; set; }
        public string PowerOutput { get; set; }
        /// <summary>Last meter reading in kWh; Local only.</summary>
        public double? LastMeter { get; set; }
        /// <summary>
        /// For Partner connectors, the partner CPO's own energy price resolved from their locally
        /// cached OCPI tariff (see OcpiPartnerHubController.BuildConnectorTariffLookupAsync); null
        /// when no tariff has been synced/cached yet for that connector.
        /// </summary>
        public string Tariff { get; set; }
        public string Status { get; set; }
        public DateTime? LastUpdated { get; set; }
    }

    public class UnifiedStationDto
    {
        public string Id { get; set; }
        public ProviderType ProviderType { get; set; }
        public string Name { get; set; }
        /// <summary>OCPP charge point identity the charger connects with; Local only.</summary>
        public string ChargePointId { get; set; }
        /// <summary>Station image file id; Local only.</summary>
        public string ImageId { get; set; }
        /// <summary>Last-synced OCPI EVSE status; Partner only.</summary>
        public string Status { get; set; }
        /// <summary>
        /// "AC" or "DC". Local: the station's setting. Partner: "DC" if any connector's OCPI
        /// power_type is DC, "AC" if all are AC, null when the partner sent none.
        /// </summary>
        public string CurrentType { get; set; }
        /// <summary>"Car" or "Bike"; Local only (OCPI doesn't say, so null for Partner).</summary>
        public string VehicleType { get; set; }
        public int TotalConnectors { get; set; }
        public int AvailableConnectors { get; set; }
        public List<UnifiedConnectorDto> Connectors { get; set; } = new List<UnifiedConnectorDto>();
    }

    public class UnifiedLocationDto
    {
        public string Id { get; set; }
        public ProviderType ProviderType { get; set; }
        public string Name { get; set; }
        public string AddressLine1 { get; set; }
        public string City { get; set; }
        public string State { get; set; }
        public string Pincode { get; set; }
        public string Latitude { get; set; }
        public string Longitude { get; set; }
        public double? DistanceKm { get; set; }
        public double? AverageRating { get; set; }
        /// <summary>Number of reviews behind AverageRating; Local only.</summary>
        public int? TotalReviews { get; set; }
        public int TotalStations { get; set; }
        public int AvailableStations { get; set; }
        public int TotalConnectors { get; set; }
        public int AvailableConnectors { get; set; }
        /// <summary>Null for Local hubs.</summary>
        public string PartnerName { get; set; }
        /// <summary>Hub image file id; Local only.</summary>
        public string ImageId { get; set; }
        /// <summary>"HH:mm"; Local only.</summary>
        public string OpeningTime { get; set; }
        /// <summary>"HH:mm"; Local only.</summary>
        public string ClosingTime { get; set; }
        /// <summary>Local only.</summary>
        public string Amenities { get; set; }
        public List<UnifiedStationDto> Stations { get; set; } = new List<UnifiedStationDto>();
    }

    public class UnifiedLocationListResponseDto
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public List<UnifiedLocationDto> Locations { get; set; } = new List<UnifiedLocationDto>();
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public int TotalPages { get; set; }
    }

    public class UnifiedLimitProgressDto
    {
        public double? EnergyPct { get; set; }
        public double? CostPct { get; set; }
        public double? TimePct { get; set; }
    }

    public class UnifiedBatteryStateOfChargeDto
    {
        public double? StartSoC { get; set; }
        public double? EndSoC { get; set; }
        public double? CurrentSoC { get; set; }
        public double? SoCGain { get; set; }
        public DateTime? LastUpdate { get; set; }
        public string Unit { get; set; } = "%";
        public bool IsRealtime { get; set; }
        public string DataSource { get; set; }
    }

    public class UnifiedSessionDto
    {
        public string Id { get; set; }
        public ProviderType ProviderType { get; set; }
        public string Status { get; set; }
        public bool IsActive { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public double? MeterStart { get; set; }
        public double? MeterCurrent { get; set; }
        public double EnergyDelivered { get; set; }
        public decimal Cost { get; set; }
        public string Currency { get; set; } = "INR";
        /// <summary>Price per kWh used for Cost; Local only.</summary>
        public double? Tariff { get; set; }
        public int DurationMinutes { get; set; }
        public string LocationName { get; set; }
        public string LocationAddress { get; set; }
        public string PartnerName { get; set; }
        public string StationId { get; set; }
        public string StationName { get; set; }
        public string ConnectorId { get; set; }
        public string ConnectorName { get; set; }
        /// <summary>OCPP charge point identity of the station; Local only.</summary>
        public string ChargePointId { get; set; }
        /// <summary>
        /// Human-friendly connector number (1, 2, …). Local: the OCPP connector number. Partner: the
        /// same number the location listing shows for that connector (UnifiedConnectorDto.ConnectorNumber).
        /// </summary>
        public string ConnectorNumber { get; set; }

        /// <summary>
        /// Current output power in kW while the session is active (session-details only); null when
        /// unknown or the session has ended. See <see cref="PowerSource"/> for where it came from.
        /// </summary>
        public double? CurrentPowerKw { get; set; }
        /// <summary>
        /// "Charger": live OCPP MeterValues power (reported by the charger, or derived by the OCPP
        /// server from its meter samples). "Calculated": derived from successive energy readings.
        /// "Average": energy delivered ÷ elapsed time, used until a rate can be calculated.
        /// Null when CurrentPowerKw is null.
        /// </summary>
        public string PowerSource { get; set; }
        /// <summary>Why the session ended (SessionStopReasonDto shape); null while active.</summary>
        public object StopReason { get; set; }
        /// <summary>Local: "App" or "Autocharge" (started by the charger from the plugged-in car). Partner: null.</summary>
        public string StartSource { get; set; }

        // Limits
        public double? EnergyLimit { get; set; }
        public double? CostLimit { get; set; }
        public int? TimeLimit { get; set; }
        public double? BatteryIncreaseLimit { get; set; }
        public UnifiedLimitProgressDto LimitProgress { get; set; }

        public UnifiedBatteryStateOfChargeDto BatteryStateOfCharge { get; set; }
        public object WalletTransaction { get; set; }

        /// <summary>
        /// The untouched response payload from the delegated controller, for consumers that
        /// need provider-specific fields not yet promoted into the unified shape above.
        /// </summary>
        public object Raw { get; set; }
    }

    public class UnifiedSessionListResponseDto
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public List<UnifiedSessionDto> Sessions { get; set; } = new List<UnifiedSessionDto>();
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public int TotalPages { get; set; }
    }

    // ── Requests ──────────────────────────────────────────────────────────

    public class UnifiedLocationSearchDto
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public double RadiusKm { get; set; } = 50;
    }

    public class UnifiedLocationComprehensiveSearchDto
    {
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 10;
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? RadiusKm { get; set; }
        public string SearchTerm { get; set; }
        public string City { get; set; }
        public string State { get; set; }
    }

    public class UnifiedStartSessionRequestDto
    {
        /// <summary>Composite connector id — "L:{gunRecId}" or "P:{connectorDbId}".</summary>
        public string ConnectorId { get; set; }
        public string ChargeTagId { get; set; }
        /// <summary>OCPI token UID — used for Partner connectors only; falls back to ChargeTagId when omitted.</summary>
        public string TokenUid { get; set; }
        public double? EnergyLimit { get; set; }
        public double? CostLimit { get; set; }
        public int? TimeLimit { get; set; }
        public double? BatteryIncreaseLimit { get; set; }

        /// <summary>Local only: link the plugged-in car's MAC to the vehicle (Autocharge). Result in Raw.Autocharge.</summary>
        public bool? EnableAutocharge { get; set; }
        /// <summary>Local only: vehicle for EnableAutocharge; empty = the user's default (or only) vehicle.</summary>
        public string VehicleId { get; set; }
    }

    public class UnifiedStopSessionRequestDto
    {
        /// <summary>Composite session id — "L:{sessionRecId}" or "P:{ocpiSessionId}".</summary>
        public string SessionId { get; set; }
        public string EndMeterReading { get; set; }
    }

    public class UnifiedUnlockConnectorRequestDto
    {
        /// <summary>Composite connector id — Local only.</summary>
        public string ConnectorId { get; set; }
    }

    public class UnifiedSessionVehicleLinkRequestDto
    {
        /// <summary>Composite session id — Local only ("L:{sessionRecId}").</summary>
        public string SessionId { get; set; }
        public string VehicleId { get; set; }
    }

    public class UnifiedChargingEstimationRequestDto
    {
        /// <summary>Composite connector id — "L:{gunRecId}" or "P:{connectorDbId}".</summary>
        public string ConnectorId { get; set; }
        public double? BatteryCapacity { get; set; }
        public double? DesiredEnergy { get; set; }
        public int? DesiredDuration { get; set; }
        public double? CurrentBatteryPercentage { get; set; }
        public double? DesiredCost { get; set; }
    }

    public class UnifiedEstimationDto
    {
        public ProviderType ProviderType { get; set; }
        public string ConnectorId { get; set; }
        public double PowerOutput { get; set; }
        public double EstimatedEnergy { get; set; }
        public double EstimatedTimeMinutes { get; set; }
        public double EstimatedTimeHours { get; set; }
        public double EstimatedKilometres { get; set; }
        public double EstimatedBatteryIncrease { get; set; }
        public double EstimatedCost { get; set; }
        public double EstimatedCostWithTax { get; set; }
        /// <summary>
        /// "ChargerTariff" for Local connectors — deterministic, from the charger's configured
        /// tariff. For Partner connectors: "PartnerTariff" when the partner CPO's own price was
        /// resolved from their published tariff (via OCPI.Core.Roaming), or "PlatformFeeOnly"
        /// when it couldn't be resolved (EstimatedCost then reflects only HyCharge's own
        /// platform fee).
        /// </summary>
        public string CostBasis { get; set; }
        public string Currency { get; set; } = "₹";

        /// <summary>
        /// The untouched response payload from the delegated controller, for consumers that
        /// need provider-specific fields not yet promoted into the unified shape above.
        /// </summary>
        public object Raw { get; set; }
    }
}
