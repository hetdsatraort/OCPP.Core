/*
 * OCPP.Core - https://github.com/dallmann-consulting/OCPP.Core
 * Copyright (C) 2020-20251 dallmann consulting GmbH.
 * All Rights Reserved.
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */


/*
 http://www.diva-portal.se/smash/get/diva2:838105/FULLTEXT01.pdf

    Measurand values                    Description
    Energy.Active.Import.Register       Energy imported by EV (Wh of kWh)
    Power.Active.Import                 Instantaneous active power imported by EV (W or kW)
    Current.Import                      Instantaneous current flow to EV (A)
    Voltage                             AC RMS supply voltage (V)
    Temperature                         Temperature reading inside the charge point 

 <cs:meterValuesRequest>
   <cs:connectorId>0</cs:connectorId>
   <cs:transactionId>170</cs:transactionId>
   <cs:values>
     <cs:timestamp>2014-12-03T10:52:59.410Z</cs:timestamp>
     <cs:value cs:measurand="Current.Import" cs:unit="Amp">41.384</cs:value>
     <cs:value cs:measurand="Voltage" cs:unit="Volt">226.0</cs:value>
     <cs:value cs:measurand="Power.Active.Import" cs:unit="W">7018</cs:value>
     <cs:value cs:measurand="Energy.Active.Import.Register" cs:unit="Wh">2662</cs:value>
     <cs:value cs:measurand="Temperature" cs:unit="Celsius">24</cs:value>
   </cs:values>
 </cs:meterValuesRequest>
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OCPP.Core.Database;
using OCPP.Core.Server.Messages_OCPP16;

namespace OCPP.Core.Server
{
    public partial class ControllerOCPP16
    {
        public string HandleMeterValues(OCPPMessage msgIn, OCPPMessage msgOut)
        {
            string errorCode = null;
            MeterValuesResponse meterValuesResponse = new MeterValuesResponse();

            int connectorId = -1;
            string msgMeterValue = string.Empty;

            try
            {
                Logger.LogTrace("Processing meter values...");
                // Unknown measurands (e.g. "Voltage.L1", "CPVoltage") would reject the whole message incl. the energy value
                string normalized = NormalizePayload(msgIn, NormalizeMeterValuesPayload);
                MeterValuesRequest meterValueRequest = DeserializeMessage<MeterValuesRequest>(msgIn);
                Logger.LogTrace("MeterValues => Message deserialized");

                connectorId = meterValueRequest.ConnectorId;

                if (ChargePointStatus != null)
                {
                    // Known charge station => process meter values
                    double currentChargeKW = -1;
                    double meterKWH = -1;
                    DateTimeOffset meterTime = DateTime.UtcNow;
                    // Grid-side (location=Inlet) energy/power: DC chargers (e.g. Bolt.Earth "BE") report it next to the
                    // EV-side Outlet value, sometimes frozen or 0. It is only used when no EV-side value was reported,
                    // otherwise whichever came last would win and the session meter would stand still.
                    double inletMeterKWH = -1;
                    DateTimeOffset inletMeterTime = DateTime.UtcNow;
                    double inletChargeKW = -1;
                    double stateOfCharge = -1;
                    DateTimeOffset? lastSampleTime = null;
                    List<string> otherValues = new List<string>();
                    HashSet<string> contexts = new HashSet<string>();
                    foreach (MeterValue meterValue in meterValueRequest.MeterValue)
                    {
                        lastSampleTime = meterValue.Timestamp;
                        PowerSampleCollector powerSamples = new PowerSampleCollector();
                        PowerSampleCollector inletPowerSamples = new PowerSampleCollector();
                        foreach (SampledValue sampleValue in meterValue.SampledValue)
                        {
                            bool isInlet = sampleValue.Location == SampledValueLocation.Inlet;

                            if (sampleValue.Context.HasValue && sampleValue.Context != SampledValueContext.Sample_Periodic)
                            {
                                contexts.Add(OcppEnumName(sampleValue.Context.Value));
                            }

                            Logger.LogTrace("MeterValues => Context={0} / Format={1} / Value={2} / Unit={3} / Location={4} / Measurand={5} / Phase={6}",
                                sampleValue.Context, sampleValue.Format, sampleValue.Value, sampleValue.Unit, sampleValue.Location, sampleValue.Measurand, sampleValue.Phase);

                            if (sampleValue.Measurand == SampledValueMeasurand.Power_Active_Import)
                            {
                                // current charging power (possibly one sample per phase)
                                if (double.TryParse(sampleValue.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double sampleKW))
                                {
                                    if (sampleValue.Unit == SampledValueUnit.W ||
                                        sampleValue.Unit == SampledValueUnit.VA ||
                                        sampleValue.Unit == SampledValueUnit.Var ||
                                        sampleValue.Unit == null)
                                    {
                                        Logger.LogTrace("MeterValues => Charging '{0:0.0}' W (Phase={1})", sampleKW, sampleValue.Phase);
                                        // convert W => kW
                                        sampleKW = sampleKW / 1000;
                                    }
                                    else if (sampleValue.Unit == SampledValueUnit.KW ||
                                            sampleValue.Unit == SampledValueUnit.KVA ||
                                            sampleValue.Unit == SampledValueUnit.Kvar)
                                    {
                                        // already kW => OK
                                        Logger.LogTrace("MeterValues => Charging '{0:0.0}' kW (Phase={1})", sampleKW, sampleValue.Phase);
                                    }
                                    else
                                    {
                                        Logger.LogWarning("MeterValues => Charging: unexpected unit: '{0}' (Value={1})", sampleValue.Unit, sampleValue.Value);
                                    }
                                    if (isInlet)
                                    {
                                        inletPowerSamples.Add(sampleKW, sampleValue.Phase?.ToString());
                                        otherValues.Add(FormatSampledValue(sampleValue));
                                    }
                                    else
                                    {
                                        powerSamples.Add(sampleKW, sampleValue.Phase?.ToString());
                                    }
                                }
                                else
                                {
                                    Logger.LogError("MeterValues => Charging: invalid value '{0}' (Unit={1})", sampleValue.Value, sampleValue.Unit);
                                }
                            }
                            else if (sampleValue.Measurand == SampledValueMeasurand.Energy_Active_Import_Register ||
                                    sampleValue.Measurand == null)
                            {
                                // charged amount of energy
                                // (parsed into a local: a failed TryParse must not leave 0 in meterKWH)
                                if (double.TryParse(sampleValue.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double sampleKWH))
                                {
                                    if (sampleValue.Unit == SampledValueUnit.Wh ||
                                        sampleValue.Unit == SampledValueUnit.Varh ||
                                        sampleValue.Unit == null)
                                    {
                                        Logger.LogTrace("MeterValues => Value: '{0:0.0}' Wh (Location={1})", sampleKWH, sampleValue.Location);
                                        // convert Wh => kWh
                                        sampleKWH = sampleKWH / 1000;
                                    }
                                    else if (sampleValue.Unit == SampledValueUnit.KWh ||
                                            sampleValue.Unit == SampledValueUnit.Kvarh)
                                    {
                                        // already kWh => OK
                                        Logger.LogTrace("MeterValues => Value: '{0:0.0}' kWh (Location={1})", sampleKWH, sampleValue.Location);
                                    }
                                    else
                                    {
                                        Logger.LogWarning("MeterValues => Value: unexpected unit: '{0}' (Value={1})", sampleValue.Unit, sampleValue.Value);
                                    }

                                    if (isInlet)
                                    {
                                        inletMeterKWH = sampleKWH;
                                        inletMeterTime = meterValue.Timestamp;
                                        otherValues.Add(FormatSampledValue(sampleValue));
                                    }
                                    else
                                    {
                                        meterKWH = sampleKWH;
                                        meterTime = meterValue.Timestamp;
                                    }
                                }
                                else
                                {
                                    Logger.LogError("MeterValues => Value: invalid value '{0}' (Unit={1})", sampleValue.Value, sampleValue.Unit);
                                }
                            }
                            else if (sampleValue.Measurand == SampledValueMeasurand.SoC)
                            {
                                // state of charge (battery status)
                                if (double.TryParse(sampleValue.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out stateOfCharge))
                                {
                                    Logger.LogTrace("MeterValues => SoC: '{0:0.0}'%", stateOfCharge);
                                }
                                else
                                {
                                    Logger.LogError("MeterValues => invalid value '{0}' (SoC)", sampleValue.Value);
                                }
                            }
                            else
                            {
                                // Not processed (voltage, current, temperature, ...) but kept in the message log
                                otherValues.Add(FormatSampledValue(sampleValue));
                            }
                        }

                        // Latest MeterValue carrying power wins (phases summed within it)
                        if (powerSamples.ResultKW >= 0)
                        {
                            currentChargeKW = powerSamples.ResultKW;
                        }
                        if (inletPowerSamples.ResultKW >= 0)
                        {
                            inletChargeKW = inletPowerSamples.ResultKW;
                        }
                    }

                    // Inlet values only as a fallback for chargers that report nothing else
                    if (meterKWH < 0 && inletMeterKWH >= 0)
                    {
                        meterKWH = inletMeterKWH;
                        meterTime = inletMeterTime;
                    }
                    if (currentChargeKW < 0 && inletChargeKW >= 0)
                    {
                        currentChargeKW = inletChargeKW;
                    }

                    // Values that weren't reported are left out instead of showing up as "-1"
                    List<string> logParts = new List<string>();
                    if (meterKWH >= 0) logParts.Add($"Meter (kWh): {FormatLogNumber(meterKWH)}");
                    if (currentChargeKW >= 0) logParts.Add($"Charge (kW): {FormatLogNumber(currentChargeKW)}");
                    if (stateOfCharge >= 0) logParts.Add($"SoC (%): {FormatLogNumber(stateOfCharge)}");
                    logParts.AddRange(otherValues);
                    if (meterValueRequest.TransactionId > 0) logParts.Add($"TransactionId: {meterValueRequest.TransactionId}");
                    if (contexts.Count > 0) logParts.Add($"Context: {string.Join(",", contexts)}");
                    if (meterValueRequest.MeterValue.Count > 1) logParts.Add($"Samples: {meterValueRequest.MeterValue.Count}");
                    if (lastSampleTime.HasValue && Math.Abs((DateTimeOffset.UtcNow - lastSampleTime.Value).TotalMinutes) > 2)
                    {
                        // Sampled while offline (or charger clock is off) => delivered late
                        logParts.Add($"Sampled: {lastSampleTime.Value.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z");
                    }
                    if (normalized != null) logParts.Add($"Normalized: {normalized}");
                    msgMeterValue = string.Join(" | ", logParts);

                    // write charging/meter data in chargepoint status
                    if (connectorId > 0)
                    {
                        if (meterKWH >= 0)
                        {
                            UpdateConnectorStatus(connectorId, null, null, meterKWH, meterTime);
                            UpdateMemoryConnectorStatus(connectorId, meterKWH, meterTime, currentChargeKW, stateOfCharge);
                        }

                        // Cache SoC in memory
                        if (stateOfCharge >= 0)
                        {
                            SoCCache.Set(
                                ChargePointStatus.Id,
                                connectorId,
                                stateOfCharge,
                                meterTime.UtcDateTime,
                                meterValueRequest.TransactionId
                            );
                            Logger.LogTrace("MeterValues => SoC cached: Connector={0}, SoC={1:0.0}%, TransactionId={2}",
                                connectorId, stateOfCharge, meterValueRequest.TransactionId);
                        }
                    }
                }
                else
                {
                    // Unknown charge station
                    errorCode = ErrorCodes.GenericError;
                }

                msgOut.JsonPayload = JsonConvert.SerializeObject(meterValuesResponse);
                Logger.LogTrace("MeterValues => Response serialized");
            }
            catch (Exception exp)
            {
                Logger.LogError(exp, "MeterValues => Exception: {0}", exp.Message);
                errorCode = ErrorCodes.InternalError;
            }

            WriteMessageLog(ChargePointStatus.Id, connectorId >= 0 ? connectorId : (int?)null, msgIn.Action, msgMeterValue, errorCode);
            return errorCode;
        }

        /// <summary>
        /// "Voltage L1-N: 230.4 V" style text for one sampled value
        /// </summary>
        private static string FormatSampledValue(SampledValue sampleValue)
        {
            string name = sampleValue.Measurand.HasValue ? OcppEnumName(sampleValue.Measurand.Value) : "Value";
            if (sampleValue.Phase.HasValue) name += " " + OcppEnumName(sampleValue.Phase.Value);
            // Outlet is the default location => only mention the others (EV, Body, Cable, Inlet)
            if (sampleValue.Location.HasValue && sampleValue.Location != SampledValueLocation.Outlet) name += " @" + OcppEnumName(sampleValue.Location.Value);

            string value = double.TryParse(sampleValue.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                ? FormatLogNumber(d)
                : sampleValue.Value;
            string unit = sampleValue.Unit.HasValue ? " " + OcppEnumName(sampleValue.Unit.Value) : string.Empty;
            return $"{name}: {value}{unit}";
        }
    }
}
