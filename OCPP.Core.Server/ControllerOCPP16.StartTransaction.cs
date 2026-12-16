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
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OCPP.Core.Database;
using OCPP.Core.Server.Extensions.Interfaces;
using OCPP.Core.Server.Messages_OCPP16;

namespace OCPP.Core.Server
{
    public partial class ControllerOCPP16
    {
        public string HandleStartTransaction(OCPPMessage msgIn, OCPPMessage msgOut, OCPPMiddleware ocppMiddleware)
        {
            string errorCode = null;
            StartTransactionResponse startTransactionResponse = new StartTransactionResponse();

            int connectorId = -1;
            string logDetails = null;
            bool denyConcurrentTx = Configuration.GetValue<bool>("DenyConcurrentTx", false);

            try
            {
                Logger.LogTrace("Processing startTransaction request...");
                StartTransactionRequest startTransactionRequest = DeserializeMessage<StartTransactionRequest>(msgIn);
                Logger.LogTrace("StartTransaction => Message deserialized");

                string idTag = CleanChargeTagId(startTransactionRequest.IdTag, Logger);
                connectorId = startTransactionRequest.ConnectorId;

                // Autocharge: some chargers skip Authorize and send the car's MAC only here
                if (Autocharge.IsAutochargeIdTag(idTag))
                {
                    RememberConnectorVehicleId(connectorId, idTag);
                }

                startTransactionResponse.IdTagInfo = InternalAuthorize(idTag, ocppMiddleware, connectorId, AuthAction.StartTransaction, string.Empty, string.Empty, denyConcurrentTx, out AutochargeAuthorization autocharge);

                if (connectorId > 0)
                {
                    // Update meter value in db connector status 
                    UpdateConnectorStatus(connectorId, ConnectorStatusEnum.Occupied.ToString(), startTransactionRequest.Timestamp, (double)startTransactionRequest.MeterStart / 1000, startTransactionRequest.Timestamp);
                    UpdateMemoryConnectorStatus(connectorId, (double)startTransactionRequest.MeterStart / 1000, startTransactionRequest.Timestamp, null, null);
                }

                if (startTransactionResponse.IdTagInfo.Status == IdTagInfoStatus.Accepted)
                {
                    try
                    {
                        CloseSupersededTransactions(startTransactionRequest.ConnectorId, startTransactionRequest.Timestamp.UtcDateTime, (double)startTransactionRequest.MeterStart / 1000);

                        Transaction transaction = new Transaction();
                        transaction.ChargePointId = ChargePointStatus?.Id;
                        transaction.ConnectorId = startTransactionRequest.ConnectorId;
                        transaction.StartTagId = idTag;
                        transaction.StartTime = startTransactionRequest.Timestamp.UtcDateTime;
                        transaction.MeterStart = (double)startTransactionRequest.MeterStart / 1000; // Meter value here is always Wh
                        transaction.StartResult = startTransactionResponse.IdTagInfo.Status.ToString();
                        DbContext.Add<Transaction>(transaction);
                        DbContext.SaveChanges();

                        // Return DB-ID as transaction ID
                        startTransactionResponse.TransactionId = transaction.TransactionId;

                        // Previous session's final SoC must not leak into this one as its start SoC
                        SoCCache.ClearIfOtherTransaction(ChargePointStatus?.Id, startTransactionRequest.ConnectorId, transaction.TransactionId);
                    }
                    catch (Exception exp)
                    {
                        Logger.LogError(exp, "StartTransaction => Exception writing transaction: chargepoint={0} / tag={1}", ChargePointStatus?.Id, idTag);
                        errorCode = ErrorCodes.InternalError;
                    }

                    // Autocharge: no app request will create the user's session for this transaction
                    if (errorCode == null && autocharge?.Accepted == true && startTransactionResponse.TransactionId > 0)
                    {
                        try
                        {
                            Transaction started = DbContext.Find<Transaction>(startTransactionResponse.TransactionId);
                            CreateAutochargeSession(autocharge, started);
                        }
                        catch (Exception exp)
                        {
                            // The transaction runs unbilled: refuse it so the charger stops instead
                            Logger.LogError(exp, "StartTransaction => Autocharge: exception creating the session for TransactionId={0} (chargepoint={1} / tag={2}) => Invalid",
                                startTransactionResponse.TransactionId, ChargePointStatus?.Id, idTag);
                            startTransactionResponse.IdTagInfo.Status = IdTagInfoStatus.Invalid;
                        }
                    }
                }

                msgOut.JsonPayload = JsonConvert.SerializeObject(startTransactionResponse);
                Logger.LogTrace("StartTransaction => Response serialized");

                logDetails = JoinLogParts(
                    startTransactionResponse.TransactionId > 0 ? $"TransactionId={startTransactionResponse.TransactionId}" : null,
                    LogPart("IdTag", idTag),
                    LogPart("MeterStart (kWh)", (double)startTransactionRequest.MeterStart / 1000),
                    startTransactionRequest.ReservationId > 0 ? $"ReservationId={startTransactionRequest.ReservationId}" : null,
                    LogPart("Timestamp", startTransactionRequest.Timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'")));
            }
            catch (Exception exp)
            {
                Logger.LogError(exp, "StartTransaction => Exception: {0}", exp.Message);
                errorCode = ErrorCodes.FormationViolation;
                logDetails = msgIn.JsonPayload;
            }

            WriteMessageLog(ChargePointStatus?.Id, connectorId >= 0 ? connectorId : (int?)null, msgIn.Action,
                JoinLogParts(LogPart("Status", startTransactionResponse.IdTagInfo?.Status), logDetails), errorCode);
            return errorCode;
        }
    }
}
