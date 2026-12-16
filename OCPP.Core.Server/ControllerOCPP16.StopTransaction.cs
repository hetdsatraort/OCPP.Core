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
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OCPP.Core.Database;
using OCPP.Core.Server.Extensions.Interfaces;
using OCPP.Core.Server.Messages_OCPP16;

namespace OCPP.Core.Server
{
    public partial class ControllerOCPP16
    {
        public string HandleStopTransaction(OCPPMessage msgIn, OCPPMessage msgOut, OCPPMiddleware ocppMiddleware)
        {
            string errorCode = null;
            StopTransactionResponse stopTransactionResponse = new StopTransactionResponse();
            stopTransactionResponse.IdTagInfo = new IdTagInfo();
            Transaction transaction = null;
            string logDetails = null;
            // Set when the stop is acknowledged without changing anything (unknown/closed/foreign transaction)
            string notApplied = null;

            try
            {
                Logger.LogTrace("Processing stopTransaction request...");
                // Non-standard values (e.g. reason "NoLoad") would fail validation => CALLERROR => resent forever
                string normalized = NormalizePayload(msgIn, NormalizeStopTransactionPayload);
                StopTransactionRequest stopTransactionRequest = DeserializeMessage<StopTransactionRequest>(msgIn);
                Logger.LogTrace("StopTransaction => Message deserialized");

                string idTag = CleanChargeTagId(stopTransactionRequest.IdTag, Logger);
                try
                {
                    transaction = DbContext.Find<Transaction>(stopTransactionRequest.TransactionId);
                }
                catch (Exception exp)
                {
                    Logger.LogError(exp, "StopTransaction => Exception reading transaction: transactionId={0} / chargepoint={1}", stopTransactionRequest.TransactionId, ChargePointStatus?.Id);
                    errorCode = ErrorCodes.InternalError;
                }

                // Captured before processing: a late stop for a system-closed transaction would otherwise
                // be indistinguishable from a normal one in the log
                double meterStopKWh = (double)stopTransactionRequest.MeterStop / 1000;
                logDetails = JoinLogParts(
                    $"TransactionId={stopTransactionRequest.TransactionId}",
                    LogPart("Reason", stopTransactionRequest.Reason?.ToString() ?? TransactionStopReasons.NotReported),
                    LogPart("IdTag", idTag),
                    LogPart("MeterStop (kWh)", meterStopKWh),
                    transaction != null ? LogPart("Energy (kWh)", meterStopKWh - transaction.MeterStart) : null,
                    transaction != null ? LogPart("Duration", (stopTransactionRequest.Timestamp.UtcDateTime - transaction.StartTime).ToString(@"d\.hh\:mm\:ss")) : null,
                    LogPart("Timestamp", stopTransactionRequest.Timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'")),
                    transaction?.StopTime.HasValue == true ? LogPart("PreviouslyClosedAs", transaction.StopReason) : null,
                    LogPart("Normalized", normalized));

                if (transaction != null)
                {
                    // Transaction found => check charge tag (the start tag and the car itself can also stop the transaction)

                    if (string.IsNullOrWhiteSpace(idTag))
                    {
                        // no RFID-Tag => accept stop request (can happen when the car stops the charging process)
                        stopTransactionResponse.IdTagInfo.Status = IdTagInfoStatus.Accepted;
                        Logger.LogInformation("StopTransaction => no charge tag => Status: {0}", stopTransactionResponse.IdTagInfo.Status);
                    }
                    else
                    {
                        stopTransactionResponse.IdTagInfo = InternalAuthorize(idTag, ocppMiddleware, transaction.ConnectorId, AuthAction.StopTransaction, transaction?.Uid, transaction?.StartTagId, false);
                    }
                }
                else if (errorCode == null)
                {
                    // Unknown transaction id => nothing to update, but acknowledge it. A CALLERROR keeps the stop
                    // in the charger's queue: it is resent forever and blocks its later transaction messages.
                    // (A failed DB read above keeps its InternalError, so that stop is retried.)
                    // idTagInfo is optional in StopTransaction.conf and left out: the tag was not checked here
                    notApplied = DescribeUnmatchedTransaction(null);
                    stopTransactionResponse.IdTagInfo = null;
                    Logger.LogWarning("StopTransaction => Unknown transaction: id={0} / chargepoint={1} / tag={2} => acknowledged without changes", stopTransactionRequest.TransactionId, ChargePointStatus?.Id, idTag);
                }


                // But...
                // The charge tag which has started the transaction should always be able to stop the transaction.
                // (The owner needs to release his car :-) and the car can always forcingly stop the transaction)
                // => if status!=accepted check if it was the starting tag
                if (stopTransactionResponse.IdTagInfo != null &&
                    stopTransactionResponse.IdTagInfo.Status != IdTagInfoStatus.Accepted &&
                    transaction != null && !string.IsNullOrEmpty(transaction.StartTagId) &&
                    transaction.StartTagId.Equals(idTag, StringComparison.InvariantCultureIgnoreCase)) 
                {
                    // Override => allow the StartTagId to also stop the transaction
                    Logger.LogInformation("StopTransaction => RFID-tag='{0}' NOT accepted => override to ALLOWED because it is the start tag", idTag);
                    stopTransactionResponse.IdTagInfo.Status = IdTagInfoStatus.Accepted;
                }
                

                // General authorization done. Now check the result and update the transaction
                if (stopTransactionResponse.IdTagInfo?.Status == IdTagInfoStatus.Accepted)
                {
                    try
                    {
                        // A transaction the backend closed itself (stale/superseded) may still get its real
                        // StopTransaction later (queued while the charger was offline) => accept the real data
                        bool closedBySystem = transaction != null && transaction.StopTime.HasValue &&
                            TransactionStopReasons.IsSystemClosed(transaction.StopReason);

                        if (transaction != null &&
                            transaction.ChargePointId == ChargePointStatus.Id &&
                            (!transaction.StopTime.HasValue || closedBySystem))
                        {
                            if (closedBySystem)
                            {
                                Logger.LogInformation("StopTransaction => Late stop for transaction {0} previously closed as '{1}' => overwriting with charger data", transaction.TransactionId, transaction.StopReason);
                            }

                            if (transaction.ConnectorId > 0 && !closedBySystem)
                            {
                                // Update meter value in db connector status 
                                UpdateConnectorStatus(transaction.ConnectorId, null, null, (double)stopTransactionRequest.MeterStop / 1000, stopTransactionRequest.Timestamp);
                                UpdateMemoryConnectorStatus(transaction.ConnectorId, (double)stopTransactionRequest.MeterStop / 1000, stopTransactionRequest.Timestamp, null, null);
                            }

                            // check current tag against start tag => same tag or identical group?
                            bool valid = true;
                            if (!transaction.StartTagId.Equals(idTag, StringComparison.InvariantCultureIgnoreCase))
                            {
                                // tags are different => identical group?
                                ChargeTag startTag = DbContext.Find<ChargeTag>(transaction.StartTagId);
                                if (startTag != null)
                                {
                                    if (!string.Equals(startTag.ParentTagId, stopTransactionResponse.IdTagInfo.ParentIdTag, StringComparison.InvariantCultureIgnoreCase))
                                    {
                                        Logger.LogInformation("StopTransaction => Start-Tag ('{0}') and End-Tag ('{1}') do not match: Invalid!", transaction.StartTagId, idTag);
                                        stopTransactionResponse.IdTagInfo.Status = IdTagInfoStatus.Invalid;
                                        valid = false;
                                    }
                                    else
                                    {
                                        Logger.LogInformation("StopTransaction => Different RFID-Tags but matching group ('{0}')", stopTransactionResponse.IdTagInfo.ParentIdTag);
                                    }
                                }
                                else
                                {
                                    Logger.LogError("StopTransaction => Start-Tag not found: '{0}'", transaction.StartTagId);
                                    // assume "valid" and allow to end the transaction
                                }
                            }

                            if (valid)
                            {
                                transaction.StopTagId = idTag;
                                transaction.MeterStop =  (double)stopTransactionRequest.MeterStop / 1000; // Meter value here is always Wh
                                // Charger's own reason if it sent one; the business reason (app/limit/system)
                                // is resolved by Management from session data, not here.
                                transaction.StopReason = stopTransactionRequest.Reason?.ToString() ?? TransactionStopReasons.NotReported;
                                transaction.StopTime = stopTransactionRequest.Timestamp.UtcDateTime;
                                DbContext.SaveChanges();

                                if (!closedBySystem)
                                {
                                    NoteAutochargeStopped(transaction);
                                }
                            }
                        }
                        else
                        {
                            // Already closed (not by the system) or belonging to another charge point => nothing
                            // to update, but acknowledge it so the charger drops the stop instead of resending it
                            notApplied = DescribeUnmatchedTransaction(transaction);
                            Logger.LogWarning("StopTransaction => {0}: id={1} / chargepoint={2} / tag={3} => acknowledged without changes", notApplied, stopTransactionRequest.TransactionId, ChargePointStatus?.Id, idTag);
                        }
                    }
                    catch (Exception exp)
                    {
                        Logger.LogError(exp, "StopTransaction => Exception writing transaction: chargepoint={0} / tag={1}", ChargePointStatus?.Id, idTag);
                        errorCode = ErrorCodes.InternalError;
                    }
                }

                msgOut.JsonPayload = JsonConvert.SerializeObject(stopTransactionResponse);
                Logger.LogTrace("StopTransaction => Response serialized");
            }
            catch (Exception exp)
            {
                Logger.LogError(exp, "StopTransaction => Exception: {0}", exp.Message);
                errorCode = ErrorCodes.FormationViolation;
            }

            WriteMessageLog(ChargePointStatus?.Id, transaction?.ConnectorId, msgIn.Action,
                JoinLogParts(LogPart("Status", stopTransactionResponse.IdTagInfo?.Status), LogPart("NotApplied", notApplied), logDetails ?? msgIn.JsonPayload), errorCode);
            return errorCode;
        }
    }
}
