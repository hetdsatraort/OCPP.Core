/*
 * OCPP.Core - https://github.com/dallmann-consulting/OCPP.Core
 * Copyright (C) 2020-2024 dallmann consulting GmbH.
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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OCPP.Core.Database;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Serilog.Context;

namespace OCPP.Core.Server
{
    public partial class OCPPMiddleware
    {
        // Supported OCPP protocols (in order)
        private const string Protocol_OCPP16 = "ocpp1.6";
        private const string Protocol_OCPP201 = "ocpp2.0.1";
        private const string Protocol_OCPP21 = "ocpp2.1";
        private static readonly string[] SupportedProtocols = { Protocol_OCPP16, Protocol_OCPP201, Protocol_OCPP21 };

        // RegExp for splitting ocpp message parts
        // ^\[\s*(\d)\s*,\s*\"([^"]*)\"\s*,(?:\s*\"(\w*)\"\s*,)?\s*(.*)\s*\]$
        // Third block is optional, because responses don't have an action
        private static string MessageRegExp = "^\\[\\s*(\\d+)\\s*,\\s*\"([^\"]+)\"\\s*,\\s*(?:\\s*\"(\\w+)\"\\s*,)?\\s*(\\{[^}]+\\}|\\{[\\s\\S]*?\\})\\s*\\]$";

        // Timeout in ms for waiting for responses from charger (for communication scheme server => charger)
        private int TimoutWaitForCharger = 60 * 1000;   // 60 seconds


        private readonly RequestDelegate _next;
        private readonly ILoggerFactory _logFactory;
        private readonly ILogger _logger;
        private readonly IConfiguration _configuration;
        private readonly MessageDumpWriter _messageDump;

        // Dictionary with status objects for each charge point
        private static readonly ConcurrentDictionary<string, ChargePointStatus> _chargePointStatusDict = new ConcurrentDictionary<string, ChargePointStatus>();

        // Dictionary for processing asynchronous API calls
        private Dictionary<string, OCPPMessage> _requestQueue = new Dictionary<string, OCPPMessage>();

        public OCPPMiddleware(RequestDelegate next, ILoggerFactory logFactory, IConfiguration configuration, MessageDumpWriter messageDump)
        {
            _next = next;
            _logFactory = logFactory;
            _configuration = configuration;
            _messageDump = messageDump;

            _logger = logFactory.CreateLogger("OCPPMiddleware");

            LoadExtensions();
        }

        /// <summary>
        /// Parses a CALLERROR frame [4, "uniqueId", "errorCode", "errorDescription", {details}].
        /// MessageRegExp can't match it (two strings before the payload), so these answers were dropped.
        /// </summary>
        private static bool TryParseCallError(string ocppMessage, out OCPPMessage callError)
        {
            callError = null;
            try
            {
                Newtonsoft.Json.Linq.JArray frame = Newtonsoft.Json.Linq.JArray.Parse(ocppMessage);
                if (frame.Count >= 4 && frame[0].ToString() == "4")
                {
                    callError = new OCPPMessage("4", frame[1].ToString(), null, frame.Count > 4 ? frame[4].ToString(Formatting.None) : "{}");
                    callError.ErrorCode = frame[2].ToString();
                    callError.ErrorDescription = frame[3].ToString();
                    return true;
                }
            }
            catch (JsonException)
            {
                // not a valid JSON array => no CALLERROR
            }
            return false;
        }

        /// <summary>
        /// Remote address of the charge point (incl. X-Forwarded-For when running behind a proxy)
        /// </summary>
        private static string GetRemoteAddress(HttpContext context)
        {
            string remoteIp = context?.Connection?.RemoteIpAddress?.ToString();
            string forwardedFor = context?.Request?.Headers["X-Forwarded-For"].ToString();
            return string.IsNullOrWhiteSpace(forwardedFor) ? remoteIp : $"{forwardedFor} (via {remoteIp})";
        }

        /// <summary>
        /// Writes a "ConnectionRejected" entry for a known charge point whose websocket connection was refused.
        /// Without it a charger that keeps failing to connect only shows up as a silent gap in the message log.
        /// </summary>
        private void WriteConnectionRejectedLog(OCPPCoreContext dbContext, HttpContext context, string chargePointId, string reason)
        {
            try
            {
                if (_configuration.GetValue<int>("DbMessageLog", 0) > 0 && !string.IsNullOrWhiteSpace(chargePointId))
                {
                    MessageLog msgLog = new MessageLog();
                    msgLog.ChargePointId = chargePointId;
                    msgLog.LogTime = DateTime.UtcNow;
                    msgLog.Message = "ConnectionRejected";
                    msgLog.Result = $"Reason={reason} / RemoteAddress={GetRemoteAddress(context)}";
                    dbContext.MessageLogs.Add(msgLog);
                    dbContext.SaveChanges();
                }
            }
            catch (Exception exp)
            {
                _logger.LogError(exp, "OCPPMiddleware => Error writing ConnectionRejected log for '{0}'", chargePointId);
            }
        }

        public async Task Invoke(HttpContext context, OCPPCoreContext dbContext)
        {
            _logger.LogTrace("OCPPMiddleware => Websocket request: Path='{0}'", context.Request.Path);

            ChargePointStatus chargePointStatus = null;

            if (context.Request.Path.StartsWithSegments("/OCPP"))
            {
                string chargepointIdentifier;
                string[] parts = context.Request.Path.Value.Split('/');
                if (string.IsNullOrWhiteSpace(parts[parts.Length - 1]))
                {
                    // (Last part - 1) is chargepoint identifier
                    chargepointIdentifier = parts[parts.Length - 2];
                }
                else
                {
                    // Last part is chargepoint identifier
                    chargepointIdentifier = parts[parts.Length - 1];
                }
                string correlationId = Guid.NewGuid().ToString("N")[..8];
                using var _cidProp  = LogContext.PushProperty("CorrelationId", correlationId);
                using var _cpIdProp = LogContext.PushProperty("ChargePointId", chargepointIdentifier);

                _logger.LogInformation("OCPPMiddleware => Connection request with chargepoint identifier = '{0}'", chargepointIdentifier);

                // Known chargepoint?
                if (!string.IsNullOrWhiteSpace(chargepointIdentifier))
                {
                    ChargePoint chargePoint = dbContext.Find<ChargePoint>(chargepointIdentifier);
                    if (chargePoint != null)
                    {
                        _logger.LogInformation("OCPPMiddleware => SUCCESS: Found chargepoint with identifier={0}", chargePoint.ChargePointId);

                        // Check optional chargepoint authentication
                        if (!string.IsNullOrWhiteSpace(chargePoint.Username))
                        {
                            // Chargepoint MUST send basic authentication header

                            bool basicAuthSuccess = false;
                            string authHeader = context.Request.Headers["Authorization"];
                            if (!string.IsNullOrEmpty(authHeader))
                            {
                                string[] cred = System.Text.ASCIIEncoding.ASCII.GetString(Convert.FromBase64String(authHeader.Substring(6))).Split(':');
                                if (cred.Length == 2 && chargePoint.Username == cred[0] && chargePoint.Password == cred[1])
                                {
                                    // Authentication match => OK
                                    _logger.LogInformation("OCPPMiddleware => SUCCESS: Basic authentication for chargepoint '{0}' match", chargePoint.ChargePointId);
                                    basicAuthSuccess = true;
                                }
                                else
                                {
                                    // Authentication does NOT match => Failure
                                    _logger.LogWarning("OCPPMiddleware => FAILURE: Basic authentication for chargepoint '{0}' does NOT match", chargePoint.ChargePointId);
                                }
                            }
                            if (basicAuthSuccess == false)
                            {
                                WriteConnectionRejectedLog(dbContext, context, chargePoint.ChargePointId,
                                    string.IsNullOrEmpty(authHeader) ? "Basic auth header missing" : "Basic auth credentials do not match");
                                context.Response.Headers.Append("WWW-Authenticate", "Basic realm=\"OCPP.Core\"");
                                context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                                return;
                            }

                        }
                        else if (!string.IsNullOrWhiteSpace(chargePoint.ClientCertThumb))
                        {
                            // Chargepoint MUST send basic authentication header

                            bool certAuthSuccess = false;
                            X509Certificate2 clientCert = context.Connection.ClientCertificate;
                            if (clientCert != null)
                            {
                                if (clientCert.Thumbprint.Equals(chargePoint.ClientCertThumb, StringComparison.InvariantCultureIgnoreCase))
                                {
                                    // Authentication match => OK
                                    _logger.LogInformation("OCPPMiddleware => SUCCESS: Certificate authentication for chargepoint '{0}' match", chargePoint.ChargePointId);
                                    certAuthSuccess = true;
                                }
                                else
                                {
                                    // Authentication does NOT match => Failure
                                    _logger.LogWarning("OCPPMiddleware => FAILURE: Certificate authentication for chargepoint '{0}' does NOT match", chargePoint.ChargePointId);
                                }
                            }
                            if (certAuthSuccess == false)
                            {
                                WriteConnectionRejectedLog(dbContext, context, chargePoint.ChargePointId,
                                    clientCert == null ? "Client certificate missing" : "Client certificate does not match");
                                context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                                return;
                            }
                        }
                        else
                        {
                            _logger.LogInformation("OCPPMiddleware => No authentication for chargepoint '{0}' configured", chargePoint.ChargePointId);
                        }

                        // Store chargepoint data
                        chargePointStatus = new ChargePointStatus(chargePoint);
                    }
                    else
                    {
                        _logger.LogWarning("OCPPMiddleware => FAILURE: Found no chargepoint with identifier={0}", chargepointIdentifier);
                    }
                }

                if (chargePointStatus != null)
                {
                    if (context.WebSockets.IsWebSocketRequest)
                    {
                        // Match supported sub protocols
                        string subProtocol = null;
                        foreach (string supportedProtocol in SupportedProtocols)
                        {
                            if (context.WebSockets.WebSocketRequestedProtocols.Contains(supportedProtocol))
                            {
                                subProtocol = supportedProtocol;
                                break;
                            }
                        }
                        if (string.IsNullOrEmpty(subProtocol))
                        {
                            // Not matching protocol! => failure
                            string protocols = string.Empty;
                            foreach (string p in context.WebSockets.WebSocketRequestedProtocols)
                            {
                                if (string.IsNullOrEmpty(protocols)) protocols += ",";
                                protocols += p;
                            }
                            _logger.LogWarning("OCPPMiddleware => No supported sub-protocol in '{0}' from charge station '{1}'", protocols, chargepointIdentifier);
                            WriteConnectionRejectedLog(dbContext, context, chargePointStatus.Id, $"No supported sub-protocol in '{protocols}'");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                        else
                        {
                            chargePointStatus.Protocol = subProtocol;

                            bool statusSuccess = false;
                            try
                            {
                                _logger.LogTrace("OCPPMiddleware => Store/Update status object");

                                // Remove stale entry if WebSocket is no longer open
                                if (_chargePointStatusDict.TryGetValue(chargepointIdentifier, out ChargePointStatus existingStatus) &&
                                    existingStatus.WebSocket.State != WebSocketState.Open)
                                {
                                    _chargePointStatusDict.TryRemove(chargepointIdentifier, out _);
                                }

                                // Try to add - fails if chargepoint is already connected with open WebSocket
                                if (!_chargePointStatusDict.TryAdd(chargepointIdentifier, chargePointStatus))
                                {
                                    throw new InvalidOperationException($"Chargepoint '{chargepointIdentifier}' is already connected with an open WebSocket.");
                                }

                                statusSuccess = true;
                            }
                            catch (Exception exp)
                            {
                                _logger.LogError(exp, "OCPPMiddleware => Error storing status object in dictionary => refuse connection");
                                // Typically the charger reconnects (e.g. after a reboot) while its previous socket still looks open
                                WriteConnectionRejectedLog(dbContext, context, chargePointStatus.Id, exp.Message);
                                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                            }

                            if (statusSuccess)
                            {
                                // Handle socket communication
                                _logger.LogTrace("OCPPMiddleware => Waiting for message...");

                                try
                                {
                                    using (WebSocket webSocket = await context.WebSockets.AcceptWebSocketAsync(subProtocol))
                                    {
                                        _logger.LogTrace("OCPPMiddleware => WebSocket connection with charge point '{0}'", chargepointIdentifier);
                                        chargePointStatus.WebSocket = webSocket;

                                        if (subProtocol == Protocol_OCPP21)
                                        {
                                            // OCPP V2.1
                                            await Receive21(chargePointStatus, context, dbContext);
                                        }
                                        else if (subProtocol == Protocol_OCPP201)
                                        {
                                            // OCPP V2.0
                                            await Receive20(chargePointStatus, context, dbContext);
                                        }
                                        else
                                        {
                                            // OCPP V1.6
                                            await Receive16(chargePointStatus, context, dbContext);
                                        }
                                    }
                                }
                                catch (Exception exp)
                                {
                                    if ((exp is WebSocketException || exp is TaskCanceledException) &&
                                        chargePointStatus?.WebSocket?.State != WebSocketState.Open)
                                    {
                                        _logger.LogInformation("OCPPMiddleware => WebSocket connection lost on charge point '{0}' with state '{1}' / close-status '{2}'", chargePointStatus.Id, chargePointStatus.WebSocket.State, chargePointStatus.WebSocket.CloseStatus);
                                    }
                                    else
                                    {
                                        _logger.LogTrace("OCPPMiddleware => Receive() unhandled exception '{0}'", exp.Message);
                                    }

                                    // Receive loop has ended anyway
                                    // => Close connection
                                    if (chargePointStatus?.WebSocket?.State == WebSocketState.Open)
                                    {
                                        try
                                        {
                                            await chargePointStatus?.WebSocket.CloseAsync(WebSocketCloseStatus.InternalServerError, null, CancellationToken.None);
                                        }
                                        catch { }
                                    }
                                    // Remove chargepoint status
                                    _chargePointStatusDict.TryRemove(chargePointStatus.Id, out _);
                                }
                            }
                        }
                    }
                    else
                    {
                        // no websocket request => failure
                        _logger.LogWarning("OCPPMiddleware => Non-Websocket request");
                        context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                    }
                }
                else
                {
                    // unknown chargepoint
                    _logger.LogTrace("OCPPMiddleware => no chargepoint: http 412");
                    context.Response.StatusCode = (int)HttpStatusCode.PreconditionFailed;
                }
            }
            else if (context.Request.Path.StartsWithSegments("/API"))
            {
                // Allow standard ASP.NET Controllers to handle their own routes (e.g., SoCController)
                // Pass through to next middleware if path starts with known controller routes
                if (context.Request.Path.StartsWithSegments("/API/SoC"))
                {
                    _logger.LogTrace("OCPPMiddleware => Passing /API/SoC request to controller pipeline");
                    await _next(context);
                    return;
                }

                // Check authentication (X-API-Key)
                string apiKeyConfig = _configuration.GetValue<string>("ApiKey");
                if (!string.IsNullOrWhiteSpace(apiKeyConfig))
                {
                    // ApiKey specified => check request
                    string apiKeyCaller = context.Request.Headers["X-API-Key"].FirstOrDefault();
                    if (apiKeyConfig == apiKeyCaller)
                    {
                        // API-Key matches IMPORTANT TO CHECK API KEY WITHOUT PHYSICAL INSPECTION
                        // _logger.LogInformation("OCPPMiddleware => Success: X-API-Key matches");
                    }
                    else
                    {
                        // API-Key does NOT matches => authentication failure!!!
                        _logger.LogWarning("OCPPMiddleware => Failure: Wrong X-API-Key! Caller='{0}'", apiKeyCaller);
                        context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                        return;
                    }
                }
                else
                {
                    // No API-Key configured => no authenticatiuon
                    _logger.LogWarning("OCPPMiddleware => No X-API-Key configured!");
                }

                // format: /API/<command>[/chargepointId[/connectorId[/parameter]]]
                string[] urlParts = context.Request.Path.Value.Split('/');

                if (urlParts.Length >= 3)
                {
                    string cmd = urlParts[2];
                    string urlChargePointId = (urlParts.Length >= 4) ? urlParts[3] : null;
                    string urlConnectorId = (urlParts.Length >= 5) ? urlParts[4] : null;
                    string urlParam = (urlParts.Length >= 6) ? urlParts[5] : null;
                    _logger.LogTrace("OCPPMiddleware => cmd='{0}' / cpId='{1}' / conId='{2}' / param='{3}' / FullPath='{4}')", cmd, urlChargePointId, urlConnectorId, urlParam, context.Request.Path.Value);

                    if (cmd == "Status")
                    {
                        try
                        {
                            List<ChargePointStatus> statusList = new List<ChargePointStatus>();
                            foreach (ChargePointStatus status in _chargePointStatusDict.Values)
                            {
                                if (status.WebSocket != null && status.WebSocket.State == WebSocketState.Open)
                                {
                                    statusList.Add(status);
                                }
                            }
                            string jsonStatus = JsonConvert.SerializeObject(statusList);
                            context.Response.ContentType = "application/json";
                            await context.Response.WriteAsync(jsonStatus);
                        }
                        catch (Exception exp)
                        {
                            _logger.LogError(exp, "OCPPMiddleware => Error: {0}", exp.Message);
                            context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                        }
                    }
                    else if (cmd == "Reset")
                    {
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            try
                            {
                                ChargePointStatus status = null;
                                if (_chargePointStatusDict.TryGetValue(urlChargePointId, out status))
                                {
                                    // Send message to chargepoint
                                    if (status.Protocol == Protocol_OCPP21)
                                    {
                                        // OCPP V2.1
                                        await Reset21(status, context, dbContext);
                                    }
                                    else if (status.Protocol == Protocol_OCPP201)
                                    {
                                        // OCPP V2.0
                                        await Reset20(status, context, dbContext);
                                    }
                                    else
                                    {
                                        // OCPP V1.6
                                        await Reset16(status, context, dbContext);
                                    }
                                }
                                else
                                {
                                    // Chargepoint offline
                                    _logger.LogError("OCPPMiddleware SoftReset => Chargepoint offline: {0}", urlChargePointId);
                                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                                }
                            }
                            catch (Exception exp)
                            {
                                _logger.LogError(exp, "OCPPMiddleware SoftReset => Error: {0}", exp.Message);
                                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware SoftReset => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else if (cmd == "UnlockConnector")
                    {
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            try
                            {
                                ChargePointStatus status = null;
                                if (_chargePointStatusDict.TryGetValue(urlChargePointId, out status))
                                {
                                    // Send message to chargepoint
                                    if (status.Protocol == Protocol_OCPP21)
                                    {
                                        // OCPP V2.1
                                        await UnlockConnector21(status, context, dbContext, urlConnectorId);
                                    }
                                    else if (status.Protocol == Protocol_OCPP201)
                                    {
                                        // OCPP V2.0
                                        await UnlockConnector20(status, context, dbContext, urlConnectorId);
                                    }
                                    else
                                    {
                                        // OCPP V1.6
                                        await UnlockConnector16(status, context, dbContext, urlConnectorId);
                                    }
                                }
                                else
                                {
                                    // Chargepoint offline
                                    _logger.LogError("OCPPMiddleware UnlockConnector => Chargepoint offline: {0}", urlChargePointId);
                                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                                }
                            }
                            catch (Exception exp)
                            {
                                _logger.LogError(exp, "OCPPMiddleware UnlockConnector => Error: {0}", exp.Message);
                                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware UnlockConnector => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else if (cmd == "SetChargingLimit")
                    {
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            if (!string.IsNullOrEmpty(urlParam))
                            {
                                string pattern = @"^([0-9]+)([AWaw])$";
                                Regex regex = new Regex(pattern, RegexOptions.IgnoreCase);
                                Match match = regex.Match(urlParam);
                                if (match.Success && match.Groups.Count == 3)
                                {
                                    int power = int.Parse(match.Groups[1].Value);
                                    string unit = match.Groups[2].Value;

                                    try
                                    {
                                        ChargePointStatus status = null;
                                        if (_chargePointStatusDict.TryGetValue(urlChargePointId, out status))
                                        {
                                            // Send message to chargepoint
                                            if (status.Protocol == Protocol_OCPP21)
                                            {
                                                // OCPP V2.1
                                                await SetChargingProfile21(status, context, dbContext, urlConnectorId, power, unit);
                                            }
                                            else if (status.Protocol == Protocol_OCPP201)
                                            {
                                                // OCPP V2.0
                                                await SetChargingProfile20(status, context, dbContext, urlConnectorId, power, unit);
                                            }
                                            else
                                            {
                                                // OCPP V1.6
                                                await SetChargingProfile16(status, context, dbContext, urlConnectorId, power, unit);
                                            }
                                        }
                                        else
                                        {
                                            // Chargepoint offline
                                            _logger.LogError("OCPPMiddleware SetChargingProfile => Chargepoint offline: {0}", urlChargePointId);
                                            context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                                        }
                                    }
                                    catch (Exception exp)
                                    {
                                        _logger.LogError(exp, "OCPPMiddleware SetChargingProfile => Error: {0}", exp.Message);
                                        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                                    }
                                }
                                else
                                {
                                    _logger.LogError("OCPPMiddleware SetChargingProfile => Bad parameter (power)");
                                    context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                                }
                            }
                            else
                            {
                                _logger.LogError("OCPPMiddleware SetChargingProfile => Missing parameter (power)");
                                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware SetChargingProfile => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else if (cmd == "ClearChargingLimit")
                    {
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            try
                            {
                                ChargePointStatus status = null;
                                if (_chargePointStatusDict.TryGetValue(urlChargePointId, out status))
                                {
                                    // Send message to chargepoint
                                    if (status.Protocol == Protocol_OCPP21)
                                    {
                                        // OCPP V2.1
                                        await ClearChargingProfile21(status, context, dbContext, urlConnectorId);
                                    }
                                    else if (status.Protocol == Protocol_OCPP201)
                                    {
                                        // OCPP V2.0
                                        await ClearChargingProfile20(status, context, dbContext, urlConnectorId);
                                    }
                                    else
                                    {
                                        // OCPP V1.6
                                        await ClearChargingProfile16(status, context, dbContext, urlConnectorId);
                                    }
                                }
                                else
                                {
                                    // Chargepoint offline
                                    _logger.LogError("OCPPMiddleware ClearChargingProfile => Chargepoint offline: {0}", urlChargePointId);
                                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                                }
                            }
                            catch (Exception exp)
                            {
                                _logger.LogError(exp, "OCPPMiddleware ClearChargingProfile => Error: {0}", exp.Message);
                                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware ClearChargingProfile => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else if (cmd == "GetConfiguration")
                    {
                        // format: /API/GetConfiguration/<chargePointId>[/<key>[,<key2>,...]]
                        // <key> is optional; omit to request the full configuration key list.
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            try
                            {
                                ChargePointStatus status = null;
                                if (_chargePointStatusDict.TryGetValue(urlChargePointId, out status))
                                {
                                    if (status.Protocol == Protocol_OCPP16)
                                    {
                                        await GetConfiguration16(status, context, dbContext, urlConnectorId);
                                    }
                                    else
                                    {
                                        _logger.LogError("OCPPMiddleware GetConfiguration => Not supported for protocol: {0}", status.Protocol);
                                        context.Response.StatusCode = (int)HttpStatusCode.NotImplemented;
                                    }
                                }
                                else
                                {
                                    // Chargepoint offline
                                    _logger.LogError("OCPPMiddleware GetConfiguration => Chargepoint offline: {0}", urlChargePointId);
                                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                                }
                            }
                            catch (Exception exp)
                            {
                                _logger.LogError(exp, "OCPPMiddleware GetConfiguration => Error: {0}", exp.Message);
                                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware GetConfiguration => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else if (cmd == "ChangeConfiguration")
                    {
                        // format: /API/ChangeConfiguration/<chargePointId>/<key>/<value>
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            if (!string.IsNullOrEmpty(urlConnectorId) && !string.IsNullOrEmpty(urlParam))
                            {
                                try
                                {
                                    ChargePointStatus status = null;
                                    if (_chargePointStatusDict.TryGetValue(urlChargePointId, out status))
                                    {
                                        if (status.Protocol == Protocol_OCPP16)
                                        {
                                            await ChangeConfiguration16(status, context, dbContext, urlConnectorId, urlParam);
                                        }
                                        else
                                        {
                                            _logger.LogError("OCPPMiddleware ChangeConfiguration => Not supported for protocol: {0}", status.Protocol);
                                            context.Response.StatusCode = (int)HttpStatusCode.NotImplemented;
                                        }
                                    }
                                    else
                                    {
                                        // Chargepoint offline
                                        _logger.LogError("OCPPMiddleware ChangeConfiguration => Chargepoint offline: {0}", urlChargePointId);
                                        context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                                    }
                                }
                                catch (Exception exp)
                                {
                                    _logger.LogError(exp, "OCPPMiddleware ChangeConfiguration => Error: {0}", exp.Message);
                                    context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                                }
                            }
                            else
                            {
                                _logger.LogError("OCPPMiddleware ChangeConfiguration => Missing key and/or value");
                                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware ChangeConfiguration => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else if (cmd == "TriggerMessage")
                    {
                        // format: /API/TriggerMessage/<chargePointId>/<requestedMessage>[/<connectorId>]
                        // <requestedMessage> is one of BootNotification, DiagnosticsStatusNotification,
                        // FirmwareStatusNotification, Heartbeat, MeterValues, StatusNotification.
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            if (!string.IsNullOrEmpty(urlConnectorId) &&
                                Enum.TryParse(urlConnectorId, true, out Messages_OCPP16.TriggerMessageRequestRequestedMessage requestedMessage) &&
                                Enum.IsDefined(typeof(Messages_OCPP16.TriggerMessageRequestRequestedMessage), requestedMessage))
                            {
                                try
                                {
                                    ChargePointStatus status = null;
                                    if (_chargePointStatusDict.TryGetValue(urlChargePointId, out status))
                                    {
                                        if (status.Protocol == Protocol_OCPP16)
                                        {
                                            await TriggerMessage16(status, context, dbContext, requestedMessage, urlParam);
                                        }
                                        else
                                        {
                                            _logger.LogError("OCPPMiddleware TriggerMessage => Not supported for protocol: {0}", status.Protocol);
                                            context.Response.StatusCode = (int)HttpStatusCode.NotImplemented;
                                        }
                                    }
                                    else
                                    {
                                        // Chargepoint offline
                                        _logger.LogError("OCPPMiddleware TriggerMessage => Chargepoint offline: {0}", urlChargePointId);
                                        context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                                    }
                                }
                                catch (Exception exp)
                                {
                                    _logger.LogError(exp, "OCPPMiddleware TriggerMessage => Error: {0}", exp.Message);
                                    context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                                }
                            }
                            else
                            {
                                _logger.LogError("OCPPMiddleware TriggerMessage => Missing or invalid requested message: {0}", urlConnectorId);
                                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware TriggerMessage => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else if (cmd == "StartTransaction")
                    {
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            // Parse connector id (int value)
                            if (!string.IsNullOrEmpty(urlConnectorId) && int.TryParse(urlConnectorId, out int connectorId))
                            {
                                if (!string.IsNullOrEmpty(urlParam))
                                {
                                    try
                                    {
                                        ChargePointStatus status = null;
                                        if (_chargePointStatusDict.TryGetValue(urlChargePointId, out status))
                                        {
                                            // Send message to chargepoint
                                            if (status.Protocol == Protocol_OCPP21)
                                            {
                                                // OCPP V2.1
                                                await RequestStartTransaction21(status, context, dbContext, urlConnectorId, urlParam);
                                            }
                                            else if (status.Protocol == Protocol_OCPP201)
                                            {
                                                // OCPP V2.0
                                                await RequestStartTransaction20(status, context, dbContext, urlConnectorId, urlParam);
                                            }
                                            else
                                            {
                                                // OCPP V1.6
                                                await RemoteStartTransaction16(status, context, dbContext, urlConnectorId, urlParam);
                                            }
                                        }
                                        else
                                        {
                                            // Chargepoint offline
                                            _logger.LogError("OCPPMiddleware StartTransaction => Chargepoint offline: {0}", urlChargePointId);
                                            context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                                        }
                                    }
                                    catch (Exception exp)
                                    {
                                        _logger.LogError(exp, "OCPPMiddleware StartTransaction => Error: {0}", exp.Message);
                                        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                                    }
                                }
                                else
                                {
                                    _logger.LogError("OCPPMiddleware StartTransaction => Missing tokenId");
                                    context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                                }
                            }
                            else
                            {
                                _logger.LogError($"OCPPMiddleware StartTransaction => Bad connector ID: '{0}'", urlConnectorId);
                                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware StartTransaction => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else if (cmd == "StopTransaction")
                    {
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            try
                            {
                                ChargePointStatus status = null;
                                if (_chargePointStatusDict.TryGetValue(urlChargePointId, out status))
                                {
                                    if (int.TryParse(urlConnectorId, out int connectorId))
                                    {
                                        // Check last (open) transaction
                                        Transaction transaction = dbContext.Transactions
                                            .Where(t => t.ChargePointId == urlChargePointId && t.ConnectorId == connectorId)
                                            .OrderByDescending(t => t.TransactionId)
                                            .FirstOrDefault();

                                        // Optional /API/StopTransaction/{cp}/{connector}/{transactionId}:
                                        // only stop that exact transaction. Without this, a caller trying to stop
                                        // an old stale transaction would stop whatever is currently running.
                                        if (!string.IsNullOrEmpty(urlParam) && int.TryParse(urlParam, out int requestedTxId) &&
                                            transaction != null && transaction.TransactionId != requestedTxId)
                                        {
                                            _logger.LogWarning("OCPPMiddleware StopTransaction => transaction {0} is not the latest on {1}/{2} (latest={3}) => not sent to charger",
                                                requestedTxId, urlChargePointId, urlConnectorId, transaction.TransactionId);
                                            context.Response.StatusCode = (int)HttpStatusCode.OK;
                                            context.Response.ContentType = "application/json";
                                            await context.Response.WriteAsync("{\"status\": \"Superseded\"}");
                                        }
                                        else if (transaction != null && !transaction.StopTime.HasValue)
                                        {
                                            // Send message to chargepoint
                                            if (status.Protocol == Protocol_OCPP21)
                                            {
                                                // OCPP V2.1
                                                await RequestStopTransaction21(status, context, dbContext, urlConnectorId, transaction.Uid);
                                            }
                                            else if (status.Protocol == Protocol_OCPP201)
                                            {
                                                // OCPP V2.0
                                                await RequestStopTransaction20(status, context, dbContext, urlConnectorId, transaction.Uid);
                                            }
                                            else
                                            {
                                                // OCPP V1.6
                                                await RemoteStopTransaction16(status, context, dbContext, urlConnectorId, transaction.TransactionId);
                                            }
                                        }
                                        else
                                        {
                                            _logger.LogError("OCPPMiddleware StopTransaction => connector '{0}' has no open transaction", urlConnectorId);
                                            context.Response.StatusCode = (int)HttpStatusCode.FailedDependency;
                                        }
                                    }
                                    else
                                    {
                                        _logger.LogError("OCPPMiddleware StopTransaction => invalid connector ID: '{0}'", urlConnectorId);
                                        context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                                    }
                                }
                                else
                                {
                                    // Chargepoint offline
                                    _logger.LogError("OCPPMiddleware StopTransaction => Chargepoint offline: {0}", urlChargePointId);
                                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                                }
                            }
                            catch (Exception exp)
                            {
                                _logger.LogError(exp, "OCPPMiddleware StopTransaction => Error: {0}", exp.Message);
                                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware StopTransaction => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else if (cmd == "ConnectionStatus")
                    {
                        if (!string.IsNullOrEmpty(urlChargePointId))
                        {
                            try
                            {
                                bool isOnline = false;
                                string protocol = null;
                                string webSocketState = "NotConnected";

                                lock (_chargePointStatusDict)
                                {
                                    if (_chargePointStatusDict.TryGetValue(urlChargePointId, out var cpStatus))
                                    {
                                        if (cpStatus.WebSocket != null && cpStatus.WebSocket.State == WebSocketState.Open)
                                        {
                                            isOnline = true;
                                            protocol = cpStatus.Protocol;
                                            webSocketState = cpStatus.WebSocket.State.ToString();
                                        }
                                        else
                                        {
                                            webSocketState = cpStatus.WebSocket?.State.ToString() ?? "NotConnected";
                                        }
                                    }
                                }

                                var result = new
                                {
                                    chargePointId = urlChargePointId,
                                    isOnline,
                                    protocol,
                                    webSocketState
                                };

                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(result));
                            }
                            catch (Exception exp)
                            {
                                _logger.LogError(exp, "OCPPMiddleware ConnectionStatus => Error: {0}", exp.Message);
                                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                            }
                        }
                        else
                        {
                            _logger.LogError("OCPPMiddleware ConnectionStatus => Missing chargepoint ID");
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                        }
                    }
                    else
                    {
                        // Unknown action/function
                        _logger.LogWarning("OCPPMiddleware => action/function: {0}", cmd);
                        context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                    }
                }
            }
            else if (context.Request.Path.StartsWithSegments("/"))
            {
                try
                {
                    bool showIndexInfo = _configuration.GetValue<bool>("ShowIndexInfo");
                    if (showIndexInfo)
                    {
                        _logger.LogTrace("OCPPMiddleware => Index status page");

                        context.Response.ContentType = "text/plain";
                        await context.Response.WriteAsync(string.Format("Running...\r\n\r\n{0} chargepoints connected", _chargePointStatusDict.Values.Count));
                    }
                    else
                    {
                        _logger.LogInformation("OCPPMiddleware => Root path with deactivated index page");
                        context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                    }
                }
                catch (Exception exp)
                {
                    _logger.LogError(exp, "OCPPMiddleware => Error: {0}", exp.Message);
                    context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                }
            }
            else
            {
                _logger.LogWarning("OCPPMiddleware => Bad path request");
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            }
        }
    }

    public static class OCPPMiddlewareExtensions
    {
        public static IApplicationBuilder UseOCPPMiddleware(this IApplicationBuilder builder)
        {
            return builder.UseMiddleware<OCPPMiddleware>();
        }
    }
}
