using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace OCPP.Core.Management.Services.LegacySync
{
    internal enum SyncSide
    {
        Legacy,
        Target
    }

    internal sealed class ColumnInfo
    {
        public string Name { get; set; }
        public string TypeName { get; set; }
        public short MaxLength { get; set; }
        public byte Precision { get; set; }
        public byte Scale { get; set; }
        public bool IsNullable { get; set; }
        public bool IsIdentity { get; set; }
        public bool IsComputed { get; set; }
        public bool HasDefault { get; set; }

        public bool IsMaxBinary =>
            MaxLength == -1 && (TypeName == "varbinary" || TypeName == "image");

        public string TypeDisplay
        {
            get
            {
                switch (TypeName)
                {
                    case "nvarchar":
                    case "nchar":
                        return $"{TypeName}({(MaxLength == -1 ? "max" : (MaxLength / 2).ToString(CultureInfo.InvariantCulture))})";
                    case "varchar":
                    case "char":
                    case "varbinary":
                    case "binary":
                        return $"{TypeName}({(MaxLength == -1 ? "max" : MaxLength.ToString(CultureInfo.InvariantCulture))})";
                    case "decimal":
                    case "numeric":
                        return $"{TypeName}({Precision},{Scale})";
                    case "datetime2":
                    case "time":
                    case "datetimeoffset":
                        return $"{TypeName}({Scale})";
                    default:
                        return TypeName;
                }
            }
        }
    }

    internal sealed class TableSchema
    {
        public string Name { get; set; }
        public bool Exists { get; set; }
        public long RowCount { get; set; }
        public List<ColumnInfo> Columns { get; } = new List<ColumnInfo>();
        public List<string> PrimaryKey { get; } = new List<string>();

        public ColumnInfo Find(string name) =>
            Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    internal sealed class DbInfo
    {
        public string Server { get; set; }
        public string Database { get; set; }
        public int CompatibilityLevel { get; set; }
        public bool ReadCommittedSnapshot { get; set; }
        public bool LooksPostMigration { get; set; }
    }

    /// <summary>A column present on both sides. Canonical = the target's spelling, used as alias everywhere.</summary>
    internal sealed class SharedColumn
    {
        public string LegacyName { get; set; }
        public string TargetName { get; set; }
        public string Canonical => TargetName;
        public ColumnInfo Legacy { get; set; }
        public ColumnInfo Target { get; set; }

        public string NameOn(SyncSide side) => side == SyncSide.Legacy ? LegacyName : TargetName;
        public ColumnInfo On(SyncSide side) => side == SyncSide.Legacy ? Legacy : Target;
    }

    internal static class LegacySyncSql
    {
        public const string Schema = "legacysync";

        /// <summary>Quote an identifier.</summary>
        public static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

        /// <summary>dbo.[Table]</summary>
        public static string T(string table) => "[dbo]." + Q(table);

        /// <summary>N'...' literal.</summary>
        public static string Lit(string value) => "N'" + value.Replace("'", "''") + "'";

        public static SqlCommand Cmd(SqlConnection conn, string sql, int timeoutSeconds, SqlTransaction tx = null)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = timeoutSeconds;
            cmd.Transaction = tx;
            return cmd;
        }

        /// <summary>
        /// SHA-256 over the JSON of the shared columns, with the canonical column names as JSON keys,
        /// so the same values produce the same hash on either database.
        /// </summary>
        public static string HashExpr(string alias, IReadOnlyList<SharedColumn> cols, SyncSide side)
        {
            var sb = new StringBuilder("HASHBYTES('SHA2_256', (SELECT ");
            for (int i = 0; i < cols.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(alias).Append('.').Append(Q(cols[i].NameOn(side))).Append(" AS ").Append(Q(cols[i].Canonical));
            }
            sb.Append(" FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES))");
            return sb.ToString();
        }

        /// <summary>x.[sideName] AS [Canonical], ...</summary>
        public static string SelectList(string alias, IEnumerable<SharedColumn> cols, SyncSide side) =>
            string.Join(", ", cols.Select(c => $"{alias}.{Q(c.NameOn(side))} AS {Q(c.Canonical)}"));

        public static async Task<DbInfo> ReadDbInfoAsync(SqlConnection conn, int timeout, CancellationToken ct)
        {
            const string sql = @"
SELECT CAST(@@SERVERNAME AS nvarchar(256)), CAST(DB_NAME() AS nvarchar(256)),
       CAST(d.compatibility_level AS int), CAST(d.is_read_committed_snapshot_on AS bit),
       CAST(CASE WHEN OBJECT_ID(@marker, N'U') IS NULL THEN 0 ELSE 1 END AS bit)
FROM sys.databases d WHERE d.name = DB_NAME();";
            using var cmd = Cmd(conn, sql, timeout);
            cmd.Parameters.Add("@marker", SqlDbType.NVarChar, 256).Value = "dbo." + Q(LegacySyncTablePlans.PostMigrationMarkerTable);
            using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Could not read database information.");
            return new DbInfo
            {
                Server = r.IsDBNull(0) ? "" : r.GetString(0),
                Database = r.IsDBNull(1) ? "" : r.GetString(1),
                CompatibilityLevel = r.GetInt32(2),
                ReadCommittedSnapshot = r.GetBoolean(3),
                LooksPostMigration = r.GetBoolean(4)
            };
        }

        public static async Task<TableSchema> ReadTableSchemaAsync(SqlConnection conn, string table, int timeout, CancellationToken ct)
        {
            const string sql = @"
DECLARE @id int = OBJECT_ID(@t, N'U');
SELECT c.name, ty.name, c.max_length, c.precision, c.scale,
       CAST(ISNULL(c.is_nullable, 1) AS bit), c.is_identity, c.is_computed,
       CAST(CASE WHEN c.default_object_id <> 0 THEN 1 ELSE 0 END AS bit)
FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE c.object_id = @id ORDER BY c.column_id;
SELECT c.name FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE i.object_id = @id AND i.is_primary_key = 1 ORDER BY ic.key_ordinal;
SELECT CAST(ISNULL(SUM(p.rows), 0) AS bigint) FROM sys.partitions p WHERE p.object_id = @id AND p.index_id IN (0, 1);";

            var schema = new TableSchema { Name = table };
            using var cmd = Cmd(conn, sql, timeout);
            cmd.Parameters.Add("@t", SqlDbType.NVarChar, 512).Value = T(table);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                schema.Columns.Add(new ColumnInfo
                {
                    Name = r.GetString(0),
                    TypeName = r.GetString(1),
                    MaxLength = r.GetInt16(2),
                    Precision = r.GetByte(3),
                    Scale = r.GetByte(4),
                    IsNullable = r.GetBoolean(5),
                    IsIdentity = r.GetBoolean(6),
                    IsComputed = r.GetBoolean(7),
                    HasDefault = r.GetBoolean(8)
                });
            }
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct)) schema.PrimaryKey.Add(r.GetString(0));
            await r.NextResultAsync(ct);
            if (await r.ReadAsync(ct)) schema.RowCount = r.GetInt64(0);
            schema.Exists = schema.Columns.Count > 0;
            return schema;
        }

        /// <summary>User tables in dbo with approximate row counts.</summary>
        public static async Task<Dictionary<string, long>> ReadUserTablesAsync(SqlConnection conn, int timeout, CancellationToken ct)
        {
            const string sql = @"
SELECT t.name, CAST(ISNULL(SUM(p.rows), 0) AS bigint)
FROM sys.tables t LEFT JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.is_ms_shipped = 0
GROUP BY t.name;";
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            using var cmd = Cmd(conn, sql, timeout);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) result[r.GetString(0)] = r.GetInt64(1);
            return result;
        }

        /// <summary>(child, parent) pairs for enabled foreign keys between dbo tables.</summary>
        public static async Task<List<(string Child, string Parent)>> ReadForeignKeysAsync(SqlConnection conn, int timeout, CancellationToken ct)
        {
            const string sql = @"
SELECT OBJECT_NAME(fk.parent_object_id), OBJECT_NAME(fk.referenced_object_id)
FROM sys.foreign_keys fk
WHERE fk.is_disabled = 0
  AND OBJECT_SCHEMA_NAME(fk.parent_object_id) = N'dbo'
  AND OBJECT_SCHEMA_NAME(fk.referenced_object_id) = N'dbo';";
            var result = new List<(string, string)>();
            using var cmd = Cmd(conn, sql, timeout);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) result.Add((r.GetString(0), r.GetString(1)));
            return result;
        }

        public static async Task<long?> ScalarInt64Async(SqlConnection conn, string sql, int timeout, CancellationToken ct, SqlTransaction tx = null)
        {
            using var cmd = Cmd(conn, sql, timeout, tx);
            var value = await cmd.ExecuteScalarAsync(ct);
            if (value == null || value == DBNull.Value) return null;
            return Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        public static async Task ExecAsync(SqlConnection conn, string sql, int timeout, CancellationToken ct, SqlTransaction tx = null)
        {
            using var cmd = Cmd(conn, sql, timeout, tx);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        /// <summary>Creates the bookkeeping schema in the target database (never in legacy).</summary>
        public static Task EnsureBookkeepingAsync(SqlConnection targetConn, int timeout, CancellationToken ct)
        {
            const string sql = @"
IF SCHEMA_ID(N'legacysync') IS NULL EXEC(N'CREATE SCHEMA legacysync');
IF OBJECT_ID(N'legacysync.RowLedger', N'U') IS NULL
    CREATE TABLE legacysync.RowLedger (
        TableName   varchar(64)    NOT NULL,
        KeyText     nvarchar(380)  NOT NULL,
        LegacyHash  varbinary(32)  NULL,
        TargetHash  varbinary(32)  NULL,
        SyncedAtUtc datetime2(3)   NOT NULL,
        CONSTRAINT PK_legacysync_RowLedger PRIMARY KEY CLUSTERED (TableName, KeyText));
IF OBJECT_ID(N'legacysync.TableState', N'U') IS NULL
    CREATE TABLE legacysync.TableState (
        TableName     varchar(64)  NOT NULL CONSTRAINT PK_legacysync_TableState PRIMARY KEY,
        LastAppendKey bigint       NULL,
        LastRunUtc    datetime2(3) NULL);
IF OBJECT_ID(N'legacysync.RunLog', N'U') IS NULL
    CREATE TABLE legacysync.RunLog (
        RunId       uniqueidentifier NOT NULL CONSTRAINT PK_legacysync_RunLog PRIMARY KEY,
        Direction   varchar(10)      NOT NULL,
        DryRun      bit              NOT NULL,
        TriggeredBy nvarchar(200)    NULL,
        StartedUtc  datetime2(3)     NOT NULL,
        FinishedUtc datetime2(3)     NULL,
        Status      varchar(32)      NOT NULL,
        ReportJson  nvarchar(max)    NULL);
IF OBJECT_ID(N'legacysync.Conflicts', N'U') IS NULL
    CREATE TABLE legacysync.Conflicts (
        Id          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_legacysync_Conflicts PRIMARY KEY,
        RunId       uniqueidentifier NOT NULL,
        Direction   varchar(10)      NOT NULL,
        TableName   varchar(64)      NOT NULL,
        KeyText     nvarchar(380)    NOT NULL,
        Kind        varchar(48)      NOT NULL,
        Resolution  varchar(16)      NOT NULL,
        DetectedUtc datetime2(3)     NOT NULL);
IF OBJECT_ID(N'legacysync.ModeHistory', N'U') IS NULL
    CREATE TABLE legacysync.ModeHistory (
        Id          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_legacysync_ModeHistory PRIMARY KEY,
        Mode        varchar(16)      NOT NULL,
        ChangedUtc  datetime2(3)     NOT NULL,
        ChangedBy   nvarchar(200)    NULL,
        Reason      nvarchar(400)    NULL);";
            return ExecAsync(targetConn, sql, timeout, ct);
        }

        /// <summary>The target's mode; Primary when it was never set. Same query the background jobs use.</summary>
        public static async Task<string> ReadModeAsync(SqlConnection targetConn, int timeout, CancellationToken ct, SqlTransaction tx = null)
        {
            using var cmd = Cmd(targetConn, global::OCPP.Core.Database.DeltaOperatingMode.ReadModeSql, timeout, tx);
            var value = await cmd.ExecuteScalarAsync(ct) as string;
            return string.Equals(value, global::OCPP.Core.Database.DeltaOperatingMode.Mirror, StringComparison.OrdinalIgnoreCase)
                ? global::OCPP.Core.Database.DeltaOperatingMode.Mirror
                : global::OCPP.Core.Database.DeltaOperatingMode.Primary;
        }

        public static async Task WriteModeAsync(SqlConnection targetConn, string mode, string changedBy, string reason, int timeout,
            CancellationToken ct, SqlTransaction tx = null)
        {
            using var cmd = Cmd(targetConn, @"
INSERT INTO legacysync.ModeHistory (Mode, ChangedUtc, ChangedBy, Reason) VALUES (@m, SYSUTCDATETIME(), @by, @why);", timeout, tx);
            cmd.Parameters.Add("@m", SqlDbType.VarChar, 16).Value = mode;
            cmd.Parameters.Add("@by", SqlDbType.NVarChar, 200).Value = (object)Cut(changedBy, 200) ?? DBNull.Value;
            cmd.Parameters.Add("@why", SqlDbType.NVarChar, 400).Value = (object)Cut(reason, 400) ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static string Cut(string value, int max) =>
            value == null || value.Length <= max ? value : value.Substring(0, max);

        public static async Task<bool> BookkeepingExistsAsync(SqlConnection targetConn, int timeout, CancellationToken ct)
        {
            var v = await ScalarInt64Async(targetConn,
                "SELECT CAST(CASE WHEN OBJECT_ID(N'legacysync.RowLedger', N'U') IS NULL THEN 0 ELSE 1 END AS bigint);",
                timeout, ct);
            return v == 1;
        }
    }
}
