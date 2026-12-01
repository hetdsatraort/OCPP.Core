/*
 * OCPP.Core - https://github.com/dallmann-consulting/OCPP.Core
 * Copyright (C) 2020-2021 dallmann consulting GmbH.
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

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OCPP.Core.Server.Messages_OCPP16;

namespace OCPP.Core.Server
{
    /// <summary>
    /// Some chargers send values that are not in the OCPP 1.6 spec, e.g. Bolt.Earth firmware L2W1.004:
    /// stop reason "NoLoad", measurands "Voltage.L1" / "Temperature1" / "CPVoltage", errorCode "EmergencyStop".
    /// Schema validation and enum deserialization reject the whole message, the charger gets a CALLERROR
    /// and resends it (transaction messages endlessly) while the data never arrives.
    ///
    /// These helpers rewrite such values into spec values BEFORE deserialization. The original message is
    /// already in the message dump (written before the controller runs), and every change is reported
    /// back as a note for the logs. Spec-compliant messages are passed through untouched.
    /// </summary>
    public partial class ControllerOCPP16
    {
        private static readonly string[] MeterValueProperties = { "timestamp", "sampledValue" };
        private static readonly string[] SampledValueProperties = { "value", "context", "format", "measurand", "phase", "location", "unit" };

        // Vendor measurand prefixes that are not OCPP measurands themselves ("Current.L1" => Current.Import)
        private static readonly Dictionary<string, string> MeasurandAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Voltage", "Voltage" },
            { "Current", "Current.Import" },
            { "Power", "Power.Active.Import" },
            { "Energy", "Energy.Active.Import.Register" },
            { "Temperature", "Temperature" },
        };

        private static readonly Dictionary<string, string> UnitAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Amp", "A" }, { "Amps", "A" }, { "Ampere", "A" },
            { "Volt", "V" }, { "Volts", "V" },
            { "C", "Celsius" }, { "%", "Percent" },
        };

        // "Voltage.L1", "Current_L2", "Voltage.L1-N" => measurand + phase
        private static readonly Regex MeasurandWithPhase = new(
            @"^(?<base>.+?)[._\- ]?(?<phase>L1-N|L2-N|L3-N|L1-L2|L2-L3|L3-L1|L1|L2|L3|N)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "Temperature1", "Temperature_2" => Temperature
        private static readonly Regex NumberedMeasurand = new(@"^(?<base>[A-Za-z.]+?)[._\- ]?\d+$", RegexOptions.Compiled);

        private static readonly ConcurrentDictionary<Type, string[]> OcppEnumValueCache = new();

        /// <summary>
        /// Applies a normalizer to the message payload. Returns the changes made ("; "-joined) or null if
        /// the message was already spec-compliant. On any failure the original payload is kept.
        /// </summary>
        private string NormalizePayload(OCPPMessage msg, Action<JObject, List<string>> normalize)
        {
            List<string> notes = new List<string>();
            try
            {
                if (string.IsNullOrWhiteSpace(msg.JsonPayload)) return null;

                JObject payload;
                // DateParseHandling.None: timestamps are written back exactly as the charger sent them
                using (JsonTextReader reader = new JsonTextReader(new StringReader(msg.JsonPayload))
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Decimal
                })
                {
                    payload = JObject.Load(reader);
                }

                normalize(payload, notes);
                if (notes.Count == 0) return null;

                msg.JsonPayload = payload.ToString(Formatting.None);
            }
            catch (Exception exp)
            {
                Logger.LogWarning(exp, "{0} => Payload normalization failed, processing the original message", msg.Action);
                return null;
            }

            string summary = string.Join("; ", notes.Distinct());
            Logger.LogInformation("{0} => Non-standard payload from '{1}' normalized: {2}", msg.Action, ChargePointStatus?.Id, summary);
            return summary;
        }

        /// <summary>
        /// StopTransaction: unknown stop reason => Other (raw value kept in the notes), transactionData like MeterValues
        /// </summary>
        private static void NormalizeStopTransactionPayload(JObject payload, List<string> notes)
        {
            JToken reason = payload["reason"];
            if (reason != null)
            {
                string raw = TokenText(reason);
                if (raw == null)
                {
                    // explicit null => same as "not reported"
                    payload.Remove("reason");
                    notes.Add("reason null removed");
                }
                else
                {
                    string match = MatchOcppEnum(typeof(StopTransactionRequestReason), raw);
                    if (match == null)
                    {
                        payload["reason"] = OcppEnumName(StopTransactionRequestReason.Other);
                        notes.Add($"reason '{raw}' => Other");
                    }
                    else if (match != raw)
                    {
                        payload["reason"] = match;
                        notes.Add($"reason '{raw}' => {match}");
                    }
                }
            }

            if (payload["transactionData"] is JArray transactionData)
            {
                NormalizeMeterValueArray(transactionData, "transactionData", notes);
            }
        }

        /// <summary>
        /// MeterValues: unknown measurands are mapped where the meaning is clear, otherwise only that one
        /// sampled value is dropped (instead of rejecting the whole message)
        /// </summary>
        private static void NormalizeMeterValuesPayload(JObject payload, List<string> notes)
        {
            if (payload["meterValue"] is JArray meterValues)
            {
                NormalizeMeterValueArray(meterValues, "meterValue", notes);
            }
        }

        /// <summary>
        /// StatusNotification: unknown errorCode => OtherError, the charger's own code is kept in vendorErrorCode (or info)
        /// </summary>
        private static void NormalizeStatusNotificationPayload(JObject payload, List<string> notes)
        {
            string raw = TokenText(payload["errorCode"]);
            if (raw != null)
            {
                string match = MatchOcppEnum(typeof(StatusNotificationRequestErrorCode), raw);
                if (match == null)
                {
                    payload["errorCode"] = OcppEnumName(StatusNotificationRequestErrorCode.OtherError);

                    // vendorErrorCode is the spec field for a charger-specific code => keep the raw value there
                    if (string.IsNullOrWhiteSpace(TokenText(payload["vendorErrorCode"])))
                    {
                        payload["vendorErrorCode"] = Truncate(raw, 50);
                    }
                    else if (string.IsNullOrWhiteSpace(TokenText(payload["info"])))
                    {
                        payload["info"] = Truncate(raw, 50);
                    }
                    notes.Add($"errorCode '{raw}' => OtherError");
                }
                else if (match != raw)
                {
                    payload["errorCode"] = match;
                    notes.Add($"errorCode '{raw}' => {match}");
                }
            }

            // Over-long texts fail the schema (maxLength) and would lose the whole status
            TruncateProperty(payload, "info", 50, notes);
            TruncateProperty(payload, "vendorErrorCode", 50, notes);
            TruncateProperty(payload, "vendorId", 255, notes);
        }

        private static void NormalizeMeterValueArray(JArray meterValues, string arrayName, List<string> notes)
        {
            foreach (JObject meterValue in meterValues.OfType<JObject>())
            {
                RemoveUnknownProperties(meterValue, MeterValueProperties, arrayName, notes);

                if (meterValue["sampledValue"] is JArray samples)
                {
                    foreach (JObject sample in samples.OfType<JObject>().ToList())
                    {
                        string dropReason = NormalizeSampledValue(sample, notes);
                        if (dropReason != null)
                        {
                            sample.Remove();
                            notes.Add(dropReason);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Normalizes one sampled value in place. Returns a reason if it has to be dropped instead.
        /// </summary>
        private static string NormalizeSampledValue(JObject sample, List<string> notes)
        {
            RemoveUnknownProperties(sample, SampledValueProperties, "sampledValue", notes);

            // value: required string
            JToken value = sample["value"];
            string rawMeasurand = TokenText(sample["measurand"]);
            if (value == null || value.Type == JTokenType.Null || !(value is JValue))
            {
                return $"dropped {rawMeasurand ?? "sample"} (no value)";
            }
            if (value.Type != JTokenType.String)
            {
                sample["value"] = TokenText(value);
                notes.Add($"{rawMeasurand ?? "value"}: number => string");
            }

            // measurand: a missing measurand means Energy.Active.Import.Register by spec, so an unknown one
            // is never just removed (it would be billed as energy) => map it or drop the sample
            if (sample["measurand"] != null)
            {
                if (rawMeasurand == null)
                {
                    return "dropped sample (measurand null)";
                }

                string measurand = MatchOcppEnum(typeof(SampledValueMeasurand), rawMeasurand);
                if (measurand == null)
                {
                    string phase = null;
                    Match withPhase = MeasurandWithPhase.Match(rawMeasurand);
                    if (withPhase.Success)
                    {
                        phase = MatchOcppEnum(typeof(SampledValuePhase), withPhase.Groups["phase"].Value);
                        measurand = phase != null ? ResolveMeasurand(withPhase.Groups["base"].Value) : null;
                    }
                    if (measurand == null)
                    {
                        phase = null;
                        Match numbered = NumberedMeasurand.Match(rawMeasurand);
                        if (numbered.Success)
                        {
                            measurand = ResolveMeasurand(numbered.Groups["base"].Value);
                        }
                    }
                    if (measurand == null)
                    {
                        return $"dropped '{rawMeasurand}'";
                    }

                    sample["measurand"] = measurand;
                    if (phase != null && MatchOcppEnum(typeof(SampledValuePhase), TokenText(sample["phase"])) == null)
                    {
                        sample["phase"] = phase;
                    }
                    notes.Add(phase != null ? $"{rawMeasurand} => {measurand} {phase}" : $"{rawMeasurand} => {measurand}");
                }
                else if (measurand != rawMeasurand)
                {
                    sample["measurand"] = measurand;
                    notes.Add($"{rawMeasurand} => {measurand}");
                }
            }

            NormalizeEnumProperty(sample, "context", typeof(SampledValueContext), null, notes);
            NormalizeEnumProperty(sample, "format", typeof(SampledValueFormat), null, notes);
            NormalizeEnumProperty(sample, "phase", typeof(SampledValuePhase), null, notes);
            NormalizeEnumProperty(sample, "location", typeof(SampledValueLocation), null, notes);
            if (NormalizeEnumProperty(sample, "unit", typeof(SampledValueUnit), UnitAliases, notes))
            {
                // Without a unit, energy/power are read as Wh/W => a wrong scale would end up in billing
                string measurand = TokenText(sample["measurand"]);
                if (measurand == null ||
                    measurand.StartsWith("Energy", StringComparison.Ordinal) ||
                    measurand.StartsWith("Power", StringComparison.Ordinal))
                {
                    return $"dropped {measurand ?? "energy"} (unknown unit)";
                }
            }

            return null;
        }

        /// <summary>
        /// Fixes the spelling of an optional enum property or removes it if unknown. Returns true if it was removed.
        /// </summary>
        private static bool NormalizeEnumProperty(JObject obj, string name, Type enumType, Dictionary<string, string> aliases, List<string> notes)
        {
            JToken token = obj[name];
            if (token == null) return false;

            string raw = TokenText(token);
            if (raw == null)
            {
                obj.Remove(name);
                notes.Add($"{name} null removed");
                return false;
            }

            string match = MatchOcppEnum(enumType, raw);
            if (match == null && aliases != null && aliases.TryGetValue(raw, out string alias))
            {
                match = MatchOcppEnum(enumType, alias);
            }

            if (match == null)
            {
                obj.Remove(name);
                notes.Add($"{name} '{raw}' removed");
                return true;
            }
            if (match != raw)
            {
                obj[name] = match;
                notes.Add($"{name} '{raw}' => {match}");
            }
            return false;
        }

        private static void RemoveUnknownProperties(JObject obj, string[] allowed, string objName, List<string> notes)
        {
            foreach (JProperty property in obj.Properties().ToList())
            {
                if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                {
                    property.Remove();
                    notes.Add($"{objName}.{property.Name} removed");
                }
            }
        }

        private static void TruncateProperty(JObject obj, string name, int maxLength, List<string> notes)
        {
            string text = TokenText(obj[name]);
            if (text != null && text.Length > maxLength)
            {
                obj[name] = Truncate(text, maxLength);
                notes.Add($"{name} truncated to {maxLength} chars");
            }
        }

        /// <summary>
        /// Valid OCPP measurand, or a known vendor prefix ("Current" => Current.Import)
        /// </summary>
        private static string ResolveMeasurand(string name)
        {
            return MatchOcppEnum(typeof(SampledValueMeasurand), name) ??
                (MeasurandAliases.TryGetValue(name, out string alias) ? alias : null);
        }

        /// <summary>
        /// Spec spelling of an enum value: exact match, else case-insensitive match, else null
        /// </summary>
        private static string MatchOcppEnum(Type enumType, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;

            string[] values = OcppEnumValueCache.GetOrAdd(enumType, t => t
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Select(f => f.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? f.Name)
                .ToArray());

            return values.FirstOrDefault(v => string.Equals(v, value, StringComparison.Ordinal)) ??
                values.FirstOrDefault(v => string.Equals(v, value.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private static string TokenText(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            return token.Type == JTokenType.String ? (string)token : token.ToString(Formatting.None);
        }

        private static string Truncate(string text, int maxLength)
        {
            return text.Length <= maxLength ? text : text.Substring(0, maxLength);
        }
    }
}
