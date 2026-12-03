using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using OCPP.Core.Management.Models.LegacySync;
using OCPP.Core.Management.Services.LegacySync;
using DeltaOperatingMode = global::OCPP.Core.Database.DeltaOperatingMode;

namespace OCPP.Core.Management.Controllers
{
    /// <summary>
    /// Keeps this app's post-migration database an exact mirror of the pre-migration (legacy)
    /// production database until the cutover, then switches it to Primary. As a fallback, plans or
    /// applies the reverse. Runs are asynchronous: start one, then poll GET status.
    ///
    /// Mode (stored in the database, seen by every service):
    ///   Mirror  — forward sync runs; this database's own rows and edits in the shared tables are
    ///             discarded; session/gun/OCPI background jobs are paused.
    ///   Primary — forward sync is refused; jobs run; reverse apply is possible. Default when never set.
    /// </summary>
    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Roles = "Administrator,Admin")]
    public class LegacySyncController : ControllerBase
    {
        private const string ReverseConfirmation = "REVERSE";
        private const string MirrorConfirmation = "MIRROR";
        private const string PrimaryConfirmation = "PRIMARY";

        private readonly LegacySyncRunner _runner;
        private readonly ILogger<LegacySyncController> _logger;

        public LegacySyncController(LegacySyncRunner runner, ILogger<LegacySyncController> logger)
        {
            _runner = runner;
            _logger = logger;
        }

        /// <summary>
        /// Mode, configuration, the run in progress (with per-table progress) and the last 10 runs.
        /// </summary>
        [HttpGet("status")]
        public async Task<IActionResult> GetStatus(CancellationToken ct)
        {
            return Ok(new { success = true, message = "OK", data = await _runner.GetStatusAsync(ct) });
        }

        /// <summary>The current mode (Mirror or Primary) and its recent switches.</summary>
        [HttpGet("mode")]
        public async Task<IActionResult> GetMode(CancellationToken ct)
        {
            try
            {
                return Ok(new { success = true, message = "OK", data = await _runner.GetModeAsync(ct) });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "LegacySync: reading the mode failed");
                return StatusCode(StatusCodes.Status500InternalServerError, new { success = false, message = ex.Message });
            }
        }

        /// <summary>
        /// Makes this database a mirror of legacy. Pauses the session, gun-status and OCPI jobs
        /// (within one tick), and lets the forward sync run. From the next sync on, every row this
        /// database has in the 23 shared tables that legacy lacks is deleted, and every edit is
        /// overwritten. Run a forward dry run first to see how much that is.
        /// </summary>
        /// <param name="confirm">Must be exactly MIRROR.</param>
        /// <param name="reason">Optional note kept in the mode history.</param>
        [HttpPost("mode/mirror")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public Task<IActionResult> SetMirror([FromQuery] string confirm, [FromQuery] string reason = null, CancellationToken ct = default)
        {
            if (!string.Equals(confirm, MirrorConfirmation, StringComparison.Ordinal))
                return Task.FromResult<IActionResult>(BadRequest(new
                {
                    success = false,
                    message = $"Pass confirm={MirrorConfirmation}. In mirror mode the sync discards this database's own data in the shared tables."
                }));
            return SwitchMode(DeltaOperatingMode.Mirror, reason, ct);
        }

        /// <summary>
        /// Makes this database the primary: the cutover. Stop legacy first (chargers and apps), so
        /// nothing new reaches it.
        ///
        /// finalSync=true (default): runs one last full forward sync in the background and switches
        /// to Primary at its end only if every table came out clean and legacy received nothing
        /// during the run. Poll GET status and read CutoverResult; on failure the database stays a
        /// mirror and you can retry.
        ///
        /// finalSync=false: switches immediately (e.g. legacy is gone, or the last sync is known to
        /// be current).
        /// </summary>
        /// <param name="confirm">Must be exactly PRIMARY.</param>
        /// <param name="finalSync">Run a final sync and switch only if it is clean. Default true.</param>
        /// <param name="reason">Optional note kept in the mode history (finalSync=false only).</param>
        [HttpPost("mode/primary")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> SetPrimary([FromQuery] string confirm, [FromQuery] bool finalSync = true,
            [FromQuery] string reason = null, CancellationToken ct = default)
        {
            if (!string.Equals(confirm, PrimaryConfirmation, StringComparison.Ordinal))
                return BadRequest(new { success = false, message = $"Pass confirm={PrimaryConfirmation} to make this database the primary." });

            if (!finalSync) return await SwitchMode(DeltaOperatingMode.Primary, reason, ct);

            var mode = await ReadModeOrNull(ct);
            if (mode == null) return StatusCode(StatusCodes.Status500InternalServerError, new { success = false, message = "Could not read the mode." });
            if (mode == DeltaOperatingMode.Primary) return Ok(new { success = true, message = "Already Primary." });

            _logger.LogWarning("LegacySync: cutover requested by {Caller}", Caller());
            return Start(new LegacySyncRunRequest
            {
                Direction = LegacySyncDirections.Forward,
                DryRun = false,
                Cutover = true,
                TriggeredBy = Caller()
            });
        }

        /// <summary>
        /// Read-only check of both databases: which tables and columns match, row counts, identity
        /// seeds, ledger size, blockers and warnings. Run this before the first sync.
        /// </summary>
        [HttpGet("preflight")]
        public async Task<IActionResult> Preflight(CancellationToken ct)
        {
            try
            {
                var report = await _runner.PreflightAsync(ct);
                return Ok(new { success = report.Blockers.Count == 0, message = report.Blockers.Count == 0 ? "OK" : "Blocked", data = report });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { success = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "LegacySync preflight failed");
                return StatusCode(StatusCodes.Status500InternalServerError, new { success = false, message = ex.Message });
            }
        }

        /// <summary>
        /// Starts a forward sync (legacy → this database) in the background. Real runs need Mirror
        /// mode; dry runs work in either mode.
        /// </summary>
        /// <param name="dryRun">Classify every row and report what would change, without writing anything.</param>
        /// <param name="tables">Optional comma-separated table list, e.g. "Users,ChargingSessions". Empty = all.</param>
        [HttpPost("run")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> Run([FromQuery] bool dryRun = false, [FromQuery] string tables = null, CancellationToken ct = default)
        {
            if (!dryRun && await ReadModeOrNull(ct) == DeltaOperatingMode.Primary)
                return BadRequest(new
                {
                    success = false,
                    message = "This database is Primary: a forward sync would overwrite its data with legacy's. " +
                              "Use dryRun=true to see what that would discard, and POST mode/mirror to switch back."
                });
            return Start(new LegacySyncRunRequest
            {
                Direction = LegacySyncDirections.Forward,
                DryRun = dryRun,
                Tables = ParseTables(tables),
                TriggeredBy = Caller()
            });
        }

        /// <summary>
        /// Plans a reverse sync (this database → legacy): a dry run that reports, per table, what would be
        /// inserted, updated or deleted in legacy and which rows conflict. Writes nothing.
        /// </summary>
        /// <param name="tables">Optional comma-separated table list. Empty = all.</param>
        [HttpPost("reverse/plan")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public IActionResult ReversePlan([FromQuery] string tables = null)
        {
            return Start(new LegacySyncRunRequest
            {
                Direction = LegacySyncDirections.Reverse,
                DryRun = true,
                Tables = ParseTables(tables),
                TriggeredBy = Caller()
            });
        }

        /// <summary>
        /// Applies a reverse sync (this database → legacy). Writes to the legacy production database.
        /// Requires Primary mode, LegacySync:AllowReverseApply = true and confirm=REVERSE. Run reverse/plan first.
        /// </summary>
        /// <param name="confirm">Must be exactly REVERSE.</param>
        /// <param name="tables">Optional comma-separated table list. Empty = all.</param>
        [HttpPost("reverse/run")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> ReverseRun([FromQuery] string confirm, [FromQuery] string tables = null, CancellationToken ct = default)
        {
            if (!_runner.Options.AllowReverseApply)
                return BadRequest(new { success = false, message = "Reverse apply is disabled (LegacySync:AllowReverseApply = false). Use reverse/plan to explore." });
            if (!string.Equals(confirm, ReverseConfirmation, StringComparison.Ordinal))
                return BadRequest(new { success = false, message = $"Pass confirm={ReverseConfirmation} to write to the legacy database." });
            if (await ReadModeOrNull(ct) == DeltaOperatingMode.Mirror)
                return BadRequest(new { success = false, message = "This database is still a mirror of legacy: there is nothing of its own to send back." });

            _logger.LogWarning("LegacySync: reverse apply requested by {Caller}", Caller());
            return Start(new LegacySyncRunRequest
            {
                Direction = LegacySyncDirections.Reverse,
                DryRun = false,
                Tables = ParseTables(tables),
                TriggeredBy = Caller()
            });
        }

        /// <summary>Cancels the run in progress after the current batch.</summary>
        [HttpPost("cancel")]
        public IActionResult Cancel()
        {
            var cancelled = _runner.Cancel();
            return Ok(new { success = cancelled, message = cancelled ? "Cancellation requested." : "No run in progress." });
        }

        private async Task<IActionResult> SwitchMode(string mode, string reason, CancellationToken ct)
        {
            try
            {
                _logger.LogWarning("LegacySync: switch to {Mode} requested by {Caller}", mode, Caller());
                var result = await _runner.SetModeAsync(mode, Caller(), reason, ct);
                return Ok(new { success = true, message = $"Mode is {result.Mode}.", data = result });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { success = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "LegacySync: switching to {Mode} failed", mode);
                return StatusCode(StatusCodes.Status500InternalServerError, new { success = false, message = ex.Message });
            }
        }

        /// <summary>The mode, or null if it cannot be read (the engine re-checks under its lock anyway).</summary>
        private async Task<string> ReadModeOrNull(CancellationToken ct)
        {
            try
            {
                return (await _runner.GetModeAsync(ct)).Mode;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LegacySync: could not read the mode");
                return null;
            }
        }

        private IActionResult Start(LegacySyncRunRequest request)
        {
            var result = _runner.TryStart(request);
            if (result.Started) return StatusCode(StatusCodes.Status202Accepted, new { success = true, message = result.Message, data = result });
            if (result.Busy) return Conflict(new { success = false, message = result.Message, data = result });
            return BadRequest(new { success = false, message = result.Message, data = result });
        }

        private static List<string> ParseTables(string tables) =>
            string.IsNullOrWhiteSpace(tables)
                ? new List<string>()
                : tables.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).ToList();

        private string Caller()
        {
            var who = User?.FindFirst(ClaimTypes.Email)?.Value
                      ?? User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                      ?? User?.Identity?.Name
                      ?? "unknown";
            return "api:" + who;
        }
    }
}
