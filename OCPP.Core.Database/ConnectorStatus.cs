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

#nullable disable

namespace OCPP.Core.Database
{
    public partial class ConnectorStatus
    {
        public string ChargePointId { get; set; }
        public int ConnectorId { get; set; }
        public string ConnectorName { get; set; }
        public string LastStatus { get; set; }
        public DateTime? LastStatusTime { get; set; }
        public double? LastMeter { get; set; }
        public DateTime? LastMeterTime { get; set; }
        public int Active { get; set; }

        // Autocharge: last "VID:<mac>" the charger presented for the car plugged into this connector
        // (normalized MAC), cleared when the connector becomes Available again. Used to link the car
        // to the user who then starts a session on this connector from the app.
        public string LastVehicleId { get; set; }
        public DateTime? LastVehicleIdTime { get; set; }

        public virtual ChargePoint ChargePoint { get; set; }

        public override string ToString()
        {
            string chargePointName = ChargePoint?.Name ?? ChargePointId;
            if (!string.IsNullOrEmpty(ConnectorName))
            {
                return ConnectorName;
            }

            return $"{chargePointName}:{ConnectorId}";
        }
    }
}

