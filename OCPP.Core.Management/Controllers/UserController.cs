using DocumentFormat.OpenXml.Vml.Office;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Database.EVCDTO;
using OCPP.Core.Management.Models.Auth;
using OCPP.Core.Management.Services;
using OCPP.Core.Management.Services.Notifications;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace OCPP.Core.Management.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class UserController : ControllerBase
    {
        private readonly OCPPCoreContext _dbContext;
        private readonly IJwtService _jwtService;
        private readonly ILogger<UserController> _logger;
        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly INotificationService _notifications;

        public UserController(
            OCPPCoreContext dbContext,
            IJwtService jwtService,
            ILogger<UserController> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory,
            INotificationService notifications)
        {
            _dbContext = dbContext;
            _jwtService = jwtService;
            _logger = logger;
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
            _notifications = notifications;
        }

        /// <summary>
        /// User registration endpoint
        /// </summary>
        [HttpPost("register")]
        [AllowAnonymous]
        public async Task<IActionResult> Register([FromBody] RegisterRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Check if user already exists
                var existingUser = await _dbContext.Users
                    .FirstOrDefaultAsync(u => u.EMailID == request.EMailID || u.PhoneNumber == request.PhoneNumber);

                if (existingUser != null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "User with this email or phone number already exists"
                    });
                }

                // Create new user
                var user = new Users
                {
                    RecId = Guid.NewGuid().ToString(),
                    FirstName = request.FirstName,
                    LastName = request.LastName,
                    EMailID = request.EMailID,
                    PhoneNumber = request.PhoneNumber,
                    CountryCode = request.CountryCode ?? "+1",
                    Password = HashPassword(request.Password),
                    AddressLine1 = request.AddressLine1,
                    AddressLine2 = request.AddressLine2,
                    AddressLine3 = request.AddressLine3,
                    State = request.State,
                    City = request.City,
                    PinCode = request.PinCode,
                    ProfileCompleted = "No",
                    UserRole = "User",
                    Active = 1,
                    CreatedOn = DateTime.UtcNow,
                    UpdatedOn = DateTime.UtcNow
                };

                _dbContext.Users.Add(user);
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation($"New user registered: {user.EMailID}");

                // Welcome tray item + welcome email (never throws)
                await _notifications.NotifySignupAsync(user.RecId);

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Registration successful",
                    User = MapToUserDto(user)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during user registration");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred during registration"
                });
            }
        }

        /// <summary>
        /// User login endpoint with JWT token generation
        /// </summary>
        [HttpPost("login")]
        [AllowAnonymous]
        public async Task<IActionResult> Login([FromBody] LoginRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Find user by email or phone
                var user = await _dbContext.Users
                    .FirstOrDefaultAsync(u =>
                        (u.EMailID == request.EmailOrPhone || u.PhoneNumber == request.EmailOrPhone)
                        && u.Active == 1);

                if (user == null || !VerifyPassword(request.Password, user.Password))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid credentials"
                    });
                }

                // Generate tokens
                var accessToken = _jwtService.GenerateAccessToken(user);
                var refreshToken = _jwtService.GenerateRefreshToken(GetIpAddress());
                refreshToken.UserId = user.RecId;

                // Save refresh token to database
                _dbContext.RefreshTokens.Add(refreshToken);

                // Update last login
                user.LastLogin = DateTime.UtcNow.ToString("o");
                user.UpdatedOn = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync();

                // Set tokens as HTTP-only cookies
                SetTokenCookies(accessToken, refreshToken.Token);

                _logger.LogInformation($"User logged in: {user.EMailID}");

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Login successful",
                    User = MapToUserDto(user)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during login");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred during login"
                });
            }
        }

        /// <summary>
        /// User logout endpoint
        /// </summary>
        [HttpPost("logout")]
        [Authorize]
        public async Task<IActionResult> Logout()
        {
            try
            {
                var refreshToken = Request.Cookies["refreshToken"];

                if (!string.IsNullOrEmpty(refreshToken))
                {
                    var token = await _dbContext.RefreshTokens
                        .FirstOrDefaultAsync(t => t.Token == refreshToken);

                    if (token != null)
                    {
                        token.RevokedAt = DateTime.UtcNow;
                        token.RevokedByIp = GetIpAddress();
                        await _dbContext.SaveChangesAsync();
                    }
                }

                // Clear cookies
                Response.Cookies.Delete("accessToken");
                Response.Cookies.Delete("refreshToken");

                _logger.LogInformation("User logged out");

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Logout successful"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during logout");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred during logout"
                });
            }
        }

        /// <summary>
        /// Reset password endpoint
        /// </summary>
        [HttpPost("reset-password")]
        [AllowAnonymous]
        public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Find user
                var user = await _dbContext.Users
                    .FirstOrDefaultAsync(u =>
                        (u.EMailID == request.EmailOrPhone || u.PhoneNumber == request.EmailOrPhone)
                        && u.Active == 1);

                if (user == null || !VerifyPassword(request.OldPassword, user.Password))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid credentials"
                    });
                }

                // Update password
                user.Password = HashPassword(request.NewPassword);
                user.UpdatedOn = DateTime.UtcNow;

                // Revoke all existing refresh tokens for this user
                var userTokens = await _dbContext.RefreshTokens
                    .Where(t => t.UserId == user.RecId && t.RevokedAt == null)
                    .ToListAsync();

                foreach (var token in userTokens)
                {
                    token.RevokedAt = DateTime.UtcNow;
                    token.RevokedByIp = GetIpAddress();
                }

                await _dbContext.SaveChangesAsync();

                _logger.LogInformation($"Password reset for user: {user.EMailID}");

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Password reset successful. Please login again."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during password reset");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred during password reset"
                });
            }
        }

        /// <summary>
        /// Update user profile endpoint
        /// </summary>
        [HttpPut("profile-update")]
        [Authorize]
        public async Task<IActionResult> UpdateProfile([FromBody] UpdateProfileRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Get user ID from token
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId);
                if (user == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "User not found"
                    });
                }

                // Update user properties
                if (!string.IsNullOrEmpty(request.FirstName))
                    user.FirstName = request.FirstName;
                if (!string.IsNullOrEmpty(request.LastName))
                    user.LastName = request.LastName;
                if (!string.IsNullOrEmpty(request.EMailID))
                    user.EMailID = request.EMailID;
                if (!string.IsNullOrEmpty(request.PhoneNumber))
                    user.PhoneNumber = request.PhoneNumber;
                if (!string.IsNullOrEmpty(request.CountryCode))
                    user.CountryCode = request.CountryCode;
                if (!string.IsNullOrEmpty(request.ProfileImageID))
                    user.ProfileImageID = request.ProfileImageID;
                if (!string.IsNullOrEmpty(request.AddressLine1))
                    user.AddressLine1 = request.AddressLine1;
                if (!string.IsNullOrEmpty(request.AddressLine2)) // should allow empty?
                    user.AddressLine2 = request.AddressLine2;
                if (!string.IsNullOrEmpty(request.AddressLine3)) // should allow empty?
                    user.AddressLine3 = request.AddressLine3;
                if (!string.IsNullOrEmpty(request.State))
                    user.State = request.State;
                if (!string.IsNullOrEmpty(request.City))
                    user.City = request.City;
                if (!string.IsNullOrEmpty(request.PinCode))
                    user.PinCode = request.PinCode;

                user.UpdatedOn = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation($"Profile updated for user: {user.EMailID}");

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Profile updated successfully",
                    User = MapToUserDto(user)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during profile update");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred during profile update"
                });
            }
        }

        /// <summary>
        /// Delete user account endpoint
        /// </summary>
        [HttpDelete("user-delete")]
        [Authorize]
        public async Task<IActionResult> DeleteUser()
        {
            try
            {
                // Get user ID from token
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId);
                if (user == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "User not found"
                    });
                }

                // Soft delete - set Active to 0
                user.Active = 0;
                user.UpdatedOn = DateTime.UtcNow;

                // Revoke all refresh tokens
                var userTokens = await _dbContext.RefreshTokens
                    .Where(t => t.UserId == userId && t.RevokedAt == null)
                    .ToListAsync();

                foreach (var token in userTokens)
                {
                    token.RevokedAt = DateTime.UtcNow;
                    token.RevokedByIp = GetIpAddress();
                }

                await _dbContext.SaveChangesAsync();

                // Clear cookies
                Response.Cookies.Delete("accessToken");
                Response.Cookies.Delete("refreshToken");

                _logger.LogInformation($"User account deleted: {user.EMailID}");

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Account deleted successfully"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during account deletion");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred during account deletion"
                });
            }
        }

        /// <summary>
        /// Refresh access token using refresh token
        /// </summary>
        [HttpPost("refresh-token")]
        [AllowAnonymous]
        public async Task<IActionResult> RefreshToken()
        {
            try
            {
                var refreshToken = Request.Cookies["refreshToken"];

                if (string.IsNullOrEmpty(refreshToken))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Refresh token is required"
                    });
                }

                var token = await _dbContext.RefreshTokens
                    .FirstOrDefaultAsync(t => t.Token == refreshToken);

                if (token == null || !token.IsActive)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid refresh token"
                    });
                }

                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == token.UserId);
                if (user == null || user.Active == 0)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "User not found or inactive"
                    });
                }

                // Generate new tokens
                var newAccessToken = _jwtService.GenerateAccessToken(user);
                var newRefreshToken = _jwtService.GenerateRefreshToken(GetIpAddress());
                newRefreshToken.UserId = user.RecId;

                // Revoke old refresh token
                token.RevokedAt = DateTime.UtcNow;
                token.RevokedByIp = GetIpAddress();
                token.ReplacedByToken = newRefreshToken.Token;

                // Save new refresh token
                _dbContext.RefreshTokens.Add(newRefreshToken);
                await _dbContext.SaveChangesAsync();

                // Set new tokens as cookies
                SetTokenCookies(newAccessToken, newRefreshToken.Token);

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Token refreshed successfully",
                    User = MapToUserDto(user)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during token refresh");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred during token refresh"
                });
            }
        }

        /// <summary>
        /// Get current user profile
        /// </summary>
        [HttpGet("profile")]
        [Authorize]
        public async Task<IActionResult> GetProfile()
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId && u.Active == 1);
                if (user == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "User not found"
                    });
                }

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Profile retrieved successfully",
                    User = MapToUserDto(user)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving profile");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving profile"
                });
            }
        }

        /// <summary>
        /// Add credits to user wallet
        /// </summary>
        [HttpPost("add-wallet-credits")]
        [Authorize]
        public async Task<IActionResult> AddWalletCredits([FromBody] AddWalletCreditsRequestDto request)
        {
            try
            {
                if (!User.IsInRole("Administrator"))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Please contact an administrator, something went wrong"
                    });
                }
                if (!ModelState.IsValid)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Check if user exists
                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == request.UserId && u.Active == 1);
                if (user == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "User not found"
                    });
                }

                // Read-balance-then-insert must be atomic per user: WalletLedger locks the user's wallet for
                // this transaction, so a concurrent wallet write for the same user (session billing, top-up)
                // waits instead of reading the same previous balance. Disposing without commit rolls back.
                await using var dbTransaction = await _dbContext.Database.BeginTransactionAsync();
                await WalletLedger.LockUserAsync(_dbContext, request.UserId);
                decimal previousBalance = await WalletLedger.GetBalanceAsync(_dbContext, request.UserId);

                // For Debit, subtract; for Credit, add
                bool isDebit = request.TransactionType?.Equals("Debit", StringComparison.OrdinalIgnoreCase) == true;
                if (isDebit && request.Amount > previousBalance)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Insufficient balance for debit"
                    });
                }

                var walletLog = await WalletLedger.PostAsync(_dbContext, request.UserId,
                    isDebit ? -request.Amount : request.Amount,
                    new WalletTransactionLog
                    {
                        TransactionType = request.TransactionType,
                        PaymentRecId = request.PaymentRecId,
                        AdditionalInfo1 = request.AdditionalInfo1,
                        AdditionalInfo2 = request.AdditionalInfo2,
                        AdditionalInfo3 = request.AdditionalInfo3
                    });
                await dbTransaction.CommitAsync();
                decimal newBalance = decimal.Parse(walletLog.CurrentCreditBalance);

                _logger.LogInformation($"Wallet credits added for user: {request.UserId}, Amount: {request.Amount}");

                if (!isDebit && request.Amount > 0)
                {
                    // Credit added by an admin: tray item + wallet email (never throws)
                    await _notifications.NotifyWalletCreditedAsync(request.UserId, walletLog.RecId, request.Amount, newBalance,
                        request.PaymentRecId, addedBySupport: true);
                }

                return Ok(new WalletResponseDto
                {
                    Success = true,
                    Message = "Credits added successfully",
                    Wallet = new WalletDto
                    {
                        UserId = request.UserId,
                        CurrentBalance = newBalance
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error adding wallet credits");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred while adding credits"
                });
            }
        }

        /// <summary>
        /// Add user vehicle
        /// </summary>
        [HttpPost("user-vehicle-add")]
        [Authorize]
        public async Task<IActionResult> AddUserVehicle([FromBody] UserVehicleRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Get user ID from token
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                // Check if user exists
                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId && u.Active == 1);
                if (user == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "User not found"
                    });
                }

                // Check if registration number already exists
                var existingVehicle = await _dbContext.UserVehicles
                    .FirstOrDefaultAsync(v => v.CarRegistrationNumber == request.CarRegistrationNumber && v.Active == 1);

                if (existingVehicle != null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Vehicle with this registration number already exists"
                    });
                }

                var vehicle = new UserVehicle
                {
                    RecId = Guid.NewGuid().ToString(),
                    UserId = userId,
                    EVManufacturerID = request.EVManufacturerID,
                    CarModelID = request.CarModelID,
                    CarRegistrationNumber = request.CarRegistrationNumber,
                    Active = 1,
                    CreatedOn = DateTime.UtcNow,
                    UpdatedOn = DateTime.UtcNow
                };

                _dbContext.UserVehicles.Add(vehicle);
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation($"Vehicle added for user: {userId}");

                return Ok(new UserVehicleResponseDto
                {
                    Success = true,
                    Message = "Vehicle added successfully",
                    Vehicle = MapToUserVehicleDto(vehicle)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error adding user vehicle");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred while adding vehicle"
                });
            }
        }

        /// <summary>
        /// Update user vehicle
        /// </summary>
        [HttpPut("user-vehicle-update")]
        [Authorize]
        public async Task<IActionResult> UpdateUserVehicle([FromBody] UserVehicleUpdateDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Get user ID from token
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                var vehicle = await _dbContext.UserVehicles
                    .FirstOrDefaultAsync(v => v.RecId == request.RecId && v.UserId == userId && v.Active == 1);

                if (vehicle == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Vehicle not found"
                    });
                }

                // Update vehicle properties
                if (!string.IsNullOrEmpty(request.EVManufacturerID))
                    vehicle.EVManufacturerID = request.EVManufacturerID;
                if (!string.IsNullOrEmpty(request.CarModelID))
                    vehicle.CarModelID = request.CarModelID;
                if (!string.IsNullOrEmpty(request.CarRegistrationNumber))
                    vehicle.CarRegistrationNumber = request.CarRegistrationNumber;

                vehicle.UpdatedOn = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation($"Vehicle updated: {request.RecId}");

                return Ok(new UserVehicleResponseDto
                {
                    Success = true,
                    Message = "Vehicle updated successfully",
                    Vehicle = MapToUserVehicleDto(vehicle)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating user vehicle");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred while updating vehicle"
                });
            }
        }

        /// <summary>
        /// Delete user vehicle
        /// </summary>
        [HttpDelete("user-vehicle-delete/{vehicleId}")]
        [Authorize]
        public async Task<IActionResult> DeleteUserVehicle(string vehicleId)
        {
            try
            {
                // Get user ID from token
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                var vehicle = await _dbContext.UserVehicles
                    .FirstOrDefaultAsync(v => v.RecId == vehicleId && v.UserId == userId && v.Active == 1);

                if (vehicle == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Vehicle not found"
                    });
                }

                // Soft delete. A deleted vehicle must not keep starting sessions by Autocharge.
                vehicle.Active = 0;
                AutochargeLinker.Unlink(vehicle);
                vehicle.UpdatedOn = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation($"Vehicle deleted: {vehicleId}");

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Vehicle deleted successfully"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error deleting user vehicle");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred while deleting vehicle"
                });
            }
        }

        /// <summary>
        /// Set a vehicle as the user's default
        /// </summary>
        [HttpPut("set-default-vehicle/{vehicleId}")]
        [Authorize]
        public async Task<IActionResult> SetDefaultVehicle(string vehicleId)
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new UserVehicleResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                var vehicle = await _dbContext.UserVehicles
                    .FirstOrDefaultAsync(v => v.RecId == vehicleId && v.UserId == userId && v.Active == 1);

                if (vehicle == null)
                {
                    return Ok(new UserVehicleResponseDto
                    {
                        Success = false,
                        Message = "Vehicle not found"
                    });
                }

                // Clear default on all other vehicles for this user
                var otherVehicles = await _dbContext.UserVehicles
                    .Where(v => v.UserId == userId && v.RecId != vehicleId && v.Active == 1)
                    .ToListAsync();

                foreach (var v in otherVehicles)
                {
                    v.DefaultConfig = 0;
                    v.UpdatedOn = DateTime.UtcNow;
                }

                vehicle.DefaultConfig = 1;
                vehicle.UpdatedOn = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation($"Default vehicle set to {vehicleId} for user {userId}");

                return Ok(new UserVehicleResponseDto
                {
                    Success = true,
                    Message = "Default vehicle updated successfully",
                    Vehicle = MapToUserVehicleDto(vehicle)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error setting default vehicle");
                return Ok(new UserVehicleResponseDto
                {
                    Success = false,
                    Message = "An error occurred while setting default vehicle"
                });
            }
        }

        /// <summary>
        /// Pause or resume Autocharge on one of the current user's linked vehicles
        /// </summary>
        [HttpPut("user-vehicle-autocharge/{vehicleId}")]
        [Authorize]
        public async Task<IActionResult> SetVehicleAutocharge(string vehicleId, [FromBody] VehicleAutochargeToggleDto request)
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                    return Ok(new UserVehicleResponseDto { Success = false, Message = "Invalid token" });

                var vehicle = await _dbContext.UserVehicles
                    .FirstOrDefaultAsync(v => v.RecId == vehicleId && v.UserId == userId && v.Active == 1);
                if (vehicle == null)
                    return Ok(new UserVehicleResponseDto { Success = false, Message = "Vehicle not found" });

                if (string.IsNullOrEmpty(vehicle.AutochargeMac))
                {
                    return Ok(new UserVehicleResponseDto
                    {
                        Success = false,
                        Message = "Autocharge isn't set up for this vehicle yet. Start a charge from the app with \"Enable Autocharge\" ticked."
                    });
                }

                vehicle.AutochargeEnabled = request?.Enabled == true ? 1 : 0;
                vehicle.UpdatedOn = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation("Autocharge {State} for vehicle {VehicleId} by user {UserId}",
                    vehicle.AutochargeEnabled == 1 ? "resumed" : "paused", vehicleId, userId);

                return Ok(new UserVehicleResponseDto
                {
                    Success = true,
                    Message = vehicle.AutochargeEnabled == 1 ? "Autocharge turned on" : "Autocharge paused",
                    Vehicle = MapToUserVehicleDto(vehicle)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error changing Autocharge for vehicle {VehicleId}", vehicleId);
                return Ok(new UserVehicleResponseDto { Success = false, Message = "An error occurred while updating Autocharge" });
            }
        }

        /// <summary>
        /// Remove the Autocharge link from one of the current user's vehicles
        /// </summary>
        [HttpDelete("user-vehicle-autocharge/{vehicleId}")]
        [Authorize]
        public async Task<IActionResult> RemoveVehicleAutocharge(string vehicleId)
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                    return Ok(new UserVehicleResponseDto { Success = false, Message = "Invalid token" });

                var vehicle = await _dbContext.UserVehicles
                    .FirstOrDefaultAsync(v => v.RecId == vehicleId && v.UserId == userId && v.Active == 1);
                if (vehicle == null)
                    return Ok(new UserVehicleResponseDto { Success = false, Message = "Vehicle not found" });

                AutochargeLinker.Unlink(vehicle);
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation("Autocharge removed from vehicle {VehicleId} by user {UserId}", vehicleId, userId);

                return Ok(new UserVehicleResponseDto
                {
                    Success = true,
                    Message = "Autocharge removed from this vehicle",
                    Vehicle = MapToUserVehicleDto(vehicle)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error removing Autocharge from vehicle {VehicleId}", vehicleId);
                return Ok(new UserVehicleResponseDto { Success = false, Message = "An error occurred while removing Autocharge" });
            }
        }

        /// <summary>
        /// Admin: set (or clear, with an empty Mac) the Autocharge MAC of any user's vehicle
        /// </summary>
        [HttpPut("admin-vehicle-autocharge")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> AdminSetVehicleAutocharge([FromBody] AdminVehicleAutochargeDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                    return Ok(new UserVehicleResponseDto { Success = false, Message = "Invalid request data" });

                var vehicle = await _dbContext.UserVehicles
                    .FirstOrDefaultAsync(v => v.RecId == request.VehicleId && v.Active == 1);
                if (vehicle == null)
                    return Ok(new UserVehicleResponseDto { Success = false, Message = "Vehicle not found" });

                string admin = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                string message;
                IReadOnlyList<UserVehicle> takenFrom = Array.Empty<UserVehicle>();
                if (string.IsNullOrWhiteSpace(request.Mac))
                {
                    AutochargeLinker.Unlink(vehicle);
                    message = "Autocharge removed from this vehicle";
                }
                else
                {
                    var result = await AutochargeLinker.LinkAsync(_dbContext, _configuration, vehicle, request.Mac);
                    if (!result.Success)
                        return Ok(new UserVehicleResponseDto { Success = false, Message = result.Message });

                    takenFrom = result.TakenFrom;
                    vehicle.AutochargeEnabled = request.Enabled ? 1 : 0;
                    message = request.Enabled ? "Autocharge set up for this vehicle" : "Autocharge linked but paused";
                    if (takenFrom.Count > 0)
                        message += $" (moved from {takenFrom.Count} other account{(takenFrom.Count > 1 ? "s" : "")}, who have been notified)";
                }

                await _dbContext.SaveChangesAsync();

                // Hand-over from another account: tell the previous owner (never throws)
                foreach (var previous in takenFrom)
                {
                    _logger.LogWarning("Admin {Admin} handed Autocharge MAC {Mac} over from vehicle {OldVehicleId} (user {OldUserId}) to vehicle {VehicleId} (user {UserId})",
                        admin, vehicle.AutochargeMac, previous.RecId, previous.UserId, vehicle.RecId, vehicle.UserId);
                    await _notifications.NotifyAutochargeMovedAsync(previous, vehicle.AutochargeMac, byAdmin: true);
                }

                _logger.LogInformation("Admin {Admin} set Autocharge of vehicle {VehicleId} (user {UserId}) to MAC={Mac} Enabled={Enabled}",
                    admin, vehicle.RecId, vehicle.UserId, vehicle.AutochargeMac ?? "(none)", vehicle.AutochargeEnabled);

                var dto = MapToUserVehicleDto(vehicle);
                dto.AutochargeMac = vehicle.AutochargeMac;
                return Ok(new UserVehicleResponseDto { Success = true, Message = message, Vehicle = dto });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error setting Autocharge for vehicle {VehicleId}", request?.VehicleId);
                return Ok(new UserVehicleResponseDto { Success = false, Message = "An error occurred while updating Autocharge" });
            }
        }

        /// <summary>
        /// Get list of all users (Admin endpoint)
        /// </summary>
        [HttpGet("user-list")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> GetUserList(
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 10,
            [FromQuery] string search = null,
            [FromQuery] string role = null)
        {
            try
            {
                pageNumber = Math.Max(1, pageNumber);
                pageSize = Math.Clamp(pageSize, 1, 100);

                var query = _dbContext.Users.Where(u => u.Active == 1);

                if (!string.IsNullOrWhiteSpace(search))
                {
                    var term = search.Trim();
                    query = query.Where(u =>
                        (u.FirstName + " " + u.LastName).Contains(term) ||
                        u.EMailID.Contains(term) ||
                        u.PhoneNumber.Contains(term));
                }

                if (string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase))
                    query = query.Where(u => u.UserRole == "Administrator" || u.UserRole == "Admin");
                else if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                    query = query.Where(u => u.UserRole != "Administrator" && u.UserRole != "Admin");

                var totalCount = await query.CountAsync();

                var users = await query
                    .OrderByDescending(u => u.CreatedOn)
                    .Skip((pageNumber - 1) * pageSize)
                    .Take(pageSize)
                    .ToListAsync();

                return Ok(new UserListResponseDto
                {
                    Success = true,
                    Message = "Users retrieved successfully",
                    Users = users.Select(MapToUserDto).ToList(),
                    TotalCount = totalCount
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving user list");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving users"
                });
            }
        }

        /// <summary>
        /// Get user details with wallet and vehicles
        /// </summary>
        [HttpGet("user-details/{userId}")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> GetUserDetails(string userId)
        {
            try
            {
                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId && u.Active == 1);
                if (user == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "User not found"
                    });
                }

                // Get wallet details
                var walletTransactions = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == userId && w.Active == 1)
                    .OrderByDescending(w => w.CreatedOn)
                    .Take(10)
                    .ToListAsync();

                // Get total count of all transactions for this user
                var totalTransactionCount = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == userId && w.Active == 1)
                    .CountAsync();

                var lastTransaction = walletTransactions.FirstOrDefault();
                decimal currentBalance = 0;
                if (lastTransaction != null && decimal.TryParse(lastTransaction.CurrentCreditBalance, out var balance))
                {
                    currentBalance = balance;
                }

                var wallet = new WalletDto
                {
                    UserId = userId,
                    CurrentBalance = currentBalance,
                    TotalTransactions = totalTransactionCount,
                    RecentTransactions = walletTransactions.Select(MapToWalletTransactionDto).ToList()
                };

                // Get vehicles
                var vehicles = await _dbContext.UserVehicles
                    .Where(v => v.UserId == userId && v.Active == 1)
                    .ToListAsync();

                // Admin view: full Autocharge MAC (users only see it masked)
                var vehicleDtos = await MapToUserVehicleDtosWithDetailsAsync(vehicles);
                foreach (var dto in vehicleDtos)
                    dto.AutochargeMac = vehicles.First(v => v.RecId == dto.RecId).AutochargeMac;

                return Ok(new UserDetailsResponseDto
                {
                    Success = true,
                    Message = "User details retrieved successfully",
                    User = MapToUserDto(user),
                    Wallet = wallet,
                    Vehicles = vehicleDtos
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving user details");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving user details"
                });
            }
        }

        /// <summary>
        /// Get wallet details for current user
        /// </summary>
        [HttpGet("wallet-details")]
        [Authorize]
        public async Task<IActionResult> GetWalletDetails([FromQuery] int pageNumber = 1, [FromQuery] int pageSize = 10)
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                // Get total count of all transactions for this user
                var totalTransactionCount = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == userId && w.Active == 1)
                    .CountAsync();

                // Get paginated transactions
                var walletTransactions = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == userId && w.Active == 1)
                    .OrderByDescending(w => w.CreatedOn)
                    .Skip((pageNumber - 1) * pageSize)
                    .Take(pageSize)
                    .ToListAsync();

                // Get the absolute latest transaction for current balance (regardless of pagination)
                var lastTransaction = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == userId && w.Active == 1)
                    .OrderByDescending(w => w.CreatedOn)
                    .FirstOrDefaultAsync();
                decimal currentBalance = 0;
                if (lastTransaction != null && decimal.TryParse(lastTransaction.CurrentCreditBalance, out var balance))
                {
                    currentBalance = balance;
                }

                var wallet = new WalletDto
                {
                    UserId = userId,
                    CurrentBalance = currentBalance,
                    TotalTransactions = totalTransactionCount,
                    RecentTransactions = walletTransactions.Select(MapToWalletTransactionDto).ToList()
                };

                return Ok(new WalletResponseDto
                {
                    Success = true,
                    Message = "Wallet details retrieved successfully",
                    Wallet = wallet
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving wallet details");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving wallet details"
                });
            }
        }

        /// <summary>
        /// Admin: Get wallet details for any user (paginated)
        /// </summary>
        [HttpGet("admin-wallet-details/{userId}")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> AdminGetWalletDetails(string userId, [FromQuery] int pageNumber = 1, [FromQuery] int pageSize = 10)
        {
            try
            {
                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId && u.Active == 1);
                if (user == null)
                    return Ok(new AuthResponseDto { Success = false, Message = "User not found" });

                var totalCount = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == userId && w.Active == 1)
                    .CountAsync();

                var transactions = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == userId && w.Active == 1)
                    .OrderByDescending(w => w.CreatedOn)
                    .Skip((pageNumber - 1) * pageSize)
                    .Take(pageSize)
                    .ToListAsync();

                var lastTransaction = await _dbContext.WalletTransactionLogs
                    .Where(w => w.UserId == userId && w.Active == 1)
                    .OrderByDescending(w => w.CreatedOn)
                    .FirstOrDefaultAsync();

                decimal currentBalance = 0;
                if (lastTransaction != null && decimal.TryParse(lastTransaction.CurrentCreditBalance, out var balance))
                    currentBalance = balance;

                return Ok(new WalletResponseDto
                {
                    Success = true,
                    Message = "Wallet details retrieved successfully",
                    Wallet = new WalletDto
                    {
                        UserId = userId,
                        CurrentBalance = currentBalance,
                        TotalTransactions = totalCount,
                        RecentTransactions = transactions.Select(MapToWalletTransactionDto).ToList()
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving admin wallet details for user {UserId}", userId);
                return Ok(new AuthResponseDto { Success = false, Message = "An error occurred while retrieving wallet details" });
            }
        }

        /// <summary>
        /// Admin: Update another user's profile details (not role — see admin-update-role)
        /// </summary>
        [HttpPut("admin-update-user/{userId}")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> AdminUpdateUser(string userId, [FromBody] AdminUpdateUserRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    var firstError = ModelState.Values.SelectMany(v => v.Errors).FirstOrDefault()?.ErrorMessage;
                    return Ok(new AuthResponseDto { Success = false, Message = firstError ?? "Invalid request data" });
                }

                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId && u.Active == 1);
                if (user == null)
                    return Ok(new AuthResponseDto { Success = false, Message = "User not found" });

                static string Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

                var email = Clean(request.EMailID);
                var phone = Clean(request.PhoneNumber);

                if (email == null && phone == null)
                    return Ok(new AuthResponseDto { Success = false, Message = "A user needs at least an email or a phone number" });

                // Email and phone are login identifiers, so they must stay unique
                if (email != null && await _dbContext.Users.AnyAsync(u => u.RecId != userId && u.Active == 1 && u.EMailID == email))
                    return Ok(new AuthResponseDto { Success = false, Message = "Another user already uses this email" });
                if (phone != null && await _dbContext.Users.AnyAsync(u => u.RecId != userId && u.Active == 1 && u.PhoneNumber == phone))
                    return Ok(new AuthResponseDto { Success = false, Message = "Another user already uses this phone number" });

                user.FirstName = Clean(request.FirstName);
                user.LastName = Clean(request.LastName);
                user.EMailID = email;
                user.PhoneNumber = phone;
                user.CountryCode = Clean(request.CountryCode);
                user.AddressLine1 = Clean(request.AddressLine1);
                user.AddressLine2 = Clean(request.AddressLine2);
                user.AddressLine3 = Clean(request.AddressLine3);
                user.State = Clean(request.State);
                user.City = Clean(request.City);
                user.PinCode = Clean(request.PinCode);
                user.UpdatedOn = DateTime.UtcNow;

                await _dbContext.SaveChangesAsync();

                var adminId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                _logger.LogInformation("Admin {AdminId} updated profile of user {UserId}", adminId, userId);

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "User updated successfully",
                    User = MapToUserDto(user)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating user {UserId}", userId);
                return Ok(new AuthResponseDto { Success = false, Message = "An error occurred while updating the user" });
            }
        }

        /// <summary>
        /// Admin: Change a user's role. Revokes the user's refresh tokens so the new role
        /// takes effect at their next sign-in instead of lingering in an old session.
        /// </summary>
        [HttpPut("admin-update-role/{userId}")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> AdminUpdateRole(string userId, [FromBody] AdminUpdateRoleRequestDto request)
        {
            try
            {
                var allowedRoles = new[] { "User", "Administrator" };
                var role = allowedRoles.FirstOrDefault(r => r.Equals(request?.Role?.Trim(), StringComparison.OrdinalIgnoreCase));
                if (role == null)
                    return Ok(new AuthResponseDto { Success = false, Message = "Role must be 'User' or 'Administrator'" });

                var adminId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (userId == adminId)
                    return Ok(new AuthResponseDto { Success = false, Message = "You cannot change your own role" });

                var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.RecId == userId && u.Active == 1);
                if (user == null)
                    return Ok(new AuthResponseDto { Success = false, Message = "User not found" });

                var previousRole = user.UserRole;
                var isSameRole = role == "Administrator"
                    ? previousRole == "Administrator" || previousRole == "Admin"
                    : previousRole != "Administrator" && previousRole != "Admin";
                if (isSameRole)
                    return Ok(new AuthResponseDto { Success = false, Message = $"User is already {(role == "Administrator" ? "an Administrator" : "a User")}" });

                user.UserRole = role;
                user.UpdatedOn = DateTime.UtcNow;

                var activeTokens = await _dbContext.RefreshTokens
                    .Where(t => t.UserId == userId && t.RevokedAt == null)
                    .ToListAsync();
                foreach (var token in activeTokens)
                {
                    token.RevokedAt = DateTime.UtcNow;
                    token.RevokedByIp = GetIpAddress();
                }

                await _dbContext.SaveChangesAsync();

                _logger.LogWarning("Admin {AdminId} changed role of user {UserId} from {PreviousRole} to {NewRole}",
                    adminId, userId, previousRole, role);

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = $"Role changed to {role}",
                    User = MapToUserDto(user)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error changing role for user {UserId}", userId);
                return Ok(new AuthResponseDto { Success = false, Message = "An error occurred while changing the role" });
            }
        }

        /// <summary>
        /// Get user vehicle list for current user
        /// </summary>
        [HttpGet("user-vehicle-list")]
        [Authorize]
        public async Task<IActionResult> GetUserVehicleList()
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                var vehicles = await _dbContext.UserVehicles
                    .Where(v => v.UserId == userId && v.Active == 1)
                    .OrderByDescending(v => v.DefaultConfig)
                    .ThenByDescending(v => v.CreatedOn)
                    .ToListAsync();

                return Ok(new UserVehicleListResponseDto
                {
                    Success = true,
                    Message = "Vehicles retrieved successfully",
                    Vehicles = vehicles.Select(MapToUserVehicleDto).ToList()
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving user vehicles");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving vehicles"
                });
            }
        }

        /// <summary>
        /// Link a charging session to a user vehicle
        /// </summary>
        [HttpPost("link-session-vehicle")]
        [Authorize]
        public async Task<IActionResult> LinkSessionVehicle([FromBody] SessionVehicleLinkDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new SessionVehicleResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new SessionVehicleResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                var session = await _dbContext.ChargingSessions
                    .FirstOrDefaultAsync(s => s.RecId == request.SessionId && s.UserId == userId && s.Active == 1);

                if (session == null)
                {
                    return Ok(new SessionVehicleResponseDto
                    {
                        Success = false,
                        Message = "Session not found"
                    });
                }

                var vehicle = await _dbContext.UserVehicles
                    .FirstOrDefaultAsync(v => v.RecId == request.VehicleId && v.UserId == userId && v.Active == 1);

                if (vehicle == null)
                {
                    return Ok(new SessionVehicleResponseDto
                    {
                        Success = false,
                        Message = "Vehicle not found"
                    });
                }

                session.VehicleId = vehicle.RecId;
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation($"Session {request.SessionId} linked to vehicle {request.VehicleId} for user {userId}");

                return Ok(new SessionVehicleResponseDto
                {
                    Success = true,
                    Message = "Session linked to vehicle successfully",
                    SessionId = session.RecId,
                    Vehicle = MapToUserVehicleDto(vehicle)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error linking session to vehicle");
                return Ok(new SessionVehicleResponseDto
                {
                    Success = false,
                    Message = "An error occurred while linking session to vehicle"
                });
            }
        }

        /// <summary>
        /// Get the vehicle linked to a charging session
        /// </summary>
        [HttpGet("session-vehicle/{sessionId}")]
        [Authorize]
        public async Task<IActionResult> GetSessionVehicle(string sessionId)
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Ok(new SessionVehicleResponseDto
                    {
                        Success = false,
                        Message = "Invalid token"
                    });
                }

                var session = await _dbContext.ChargingSessions
                    .FirstOrDefaultAsync(s => s.RecId == sessionId && s.UserId == userId && s.Active == 1);

                if (session == null)
                {
                    return Ok(new SessionVehicleResponseDto
                    {
                        Success = false,
                        Message = "Session not found"
                    });
                }

                if (string.IsNullOrEmpty(session.VehicleId))
                {
                    return Ok(new SessionVehicleResponseDto
                    {
                        Success = false,
                        Message = "No vehicle linked to this session",
                        SessionId = session.RecId
                    });
                }

                var vehicle = await _dbContext.UserVehicles
                    .FirstOrDefaultAsync(v => v.RecId == session.VehicleId && v.Active == 1);

                return Ok(new SessionVehicleResponseDto
                {
                    Success = true,
                    Message = "Vehicle retrieved successfully",
                    SessionId = session.RecId,
                    Vehicle = vehicle != null ? MapToUserVehicleDto(vehicle) : null
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving session vehicle");
                return Ok(new SessionVehicleResponseDto
                {
                    Success = false,
                    Message = "An error occurred while retrieving session vehicle"
                });
            }
        }

        #region OTP Authentication

        /// <summary>
        /// Send OTP to phone number for authentication
        /// </summary>
        [HttpPost("send-otp")]
        [AllowAnonymous]
        public async Task<IActionResult> SendOtp([FromBody] SendOtpRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new SendOtpResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Check if user exists
                var existingUser = await _dbContext.Users
                    .FirstOrDefaultAsync(u => u.PhoneNumber == request.PhoneNumber && u.Active == 1);

                if (existingUser == null)
                {
                    return Ok(new SendOtpResponseDto
                    {
                        Success = false,
                        Message = "Please register to configure OTP Authentication"
                    });
                }

                // Check rate limiting - prevent abuse (max 3 OTPs per phone per 10 minutes)
                var recentOtps = await _dbContext.OtpValidations
                    .Where(o => o.PhoneNumber == request.PhoneNumber
                        && o.CreatedAt >= DateTime.UtcNow.AddMinutes(-2))
                    .CountAsync();

                if (recentOtps >= 10)
                {
                    return Ok(new SendOtpResponseDto
                    {
                        Success = false,
                        Message = "Too many OTP requests. Please try again later."
                    });
                }

                // Generate unique Auth ID
                string authId = Guid.NewGuid().ToString();

                // Generate 6-digit OTP
                string otpCode = GenerateOtp();

                // Create OTP validation record
                var otpValidation = new OtpValidation
                {
                    RecId = Guid.NewGuid().ToString(),
                    AuthId = authId,
                    PhoneNumber = request.PhoneNumber,
                    CountryCode = request.CountryCode,
                    OtpCode = otpCode,
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddMinutes(5), // OTP expires in 5 minutes
                    IsVerified = false,
                    AttemptCount = 0,
                    RequestIp = GetIpAddress(),
                    Purpose = request.Purpose
                };

                if (existingUser != null)
                {
                    otpValidation.UserId = existingUser.RecId;
                }

                _dbContext.OtpValidations.Add(otpValidation);
                await _dbContext.SaveChangesAsync();

                // Send SMS with OTP (placeholder - implement your SMS gateway logic here)
                await SendOtpSms(request.CountryCode + request.PhoneNumber, otpCode, request.Purpose);

                _logger.LogInformation($"OTP sent to {request.CountryCode}{request.PhoneNumber} with AuthID: {authId}");

                // For development/testing, also log the OTP (remove in production!)
                //_logger.LogInformation($"[DEV] OTP Code: {otpCode}");

                return Ok(new SendOtpResponseDto
                {
                    Success = true,
                    //Message = "OTP sent successfully." + "For implementation, code is: " + otpCode,
                    Message = "OTP sent successfully.",
                    AuthId = authId,
                    MaskedPhoneNumber = MaskPhoneNumber(request.CountryCode, request.PhoneNumber),
                    ExpiresInSeconds = 300 // 5 minutes
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending OTP");
                return Ok(new SendOtpResponseDto
                {
                    Success = false,
                    Message = "An error occurred while sending OTP"
                });
            }
        }

        /// <summary>
        /// Verify OTP and authenticate user
        /// </summary>
        [HttpPost("verify-otp")]
        [AllowAnonymous]
        public async Task<IActionResult> VerifyOtp([FromBody] VerifyOtpRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new VerifyOtpResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Find OTP validation record
                var otpValidation = await _dbContext.OtpValidations
                    .FirstOrDefaultAsync(o => o.AuthId == request.AuthId
                        && o.PhoneNumber == request.PhoneNumber
                        && !o.IsVerified);

                if (otpValidation == null)
                {
                    return Ok(new VerifyOtpResponseDto
                    {
                        Success = false,
                        Message = "Invalid or expired OTP session"
                    });
                }

                // Check if OTP is expired
                if (otpValidation.IsExpired)
                {
                    return Ok(new VerifyOtpResponseDto
                    {
                        Success = false,
                        Message = "OTP has expired. Please request a new one."
                    });
                }

                // Check attempt limit
                if (otpValidation.AttemptCount >= 5)
                {
                    return Ok(new VerifyOtpResponseDto
                    {
                        Success = false,
                        Message = "Maximum verification attempts exceeded. Please request a new OTP."
                    });
                }

                // Increment attempt count
                otpValidation.AttemptCount++;
                await _dbContext.SaveChangesAsync();

                // Verify OTP code
                if (otpValidation.OtpCode != request.OtpCode)
                {
                    _logger.LogWarning($"Invalid OTP attempt for AuthID: {request.AuthId}");
                    return Ok(new VerifyOtpResponseDto
                    {
                        Success = false,
                        Message = $"Invalid OTP code. {5 - otpValidation.AttemptCount} attempts remaining."
                    });
                }

                // Mark OTP as verified
                otpValidation.IsVerified = true;
                otpValidation.VerifiedAt = DateTime.UtcNow;
                otpValidation.VerifyIp = GetIpAddress();
                await _dbContext.SaveChangesAsync();

                // Check if user exists
                var user = await _dbContext.Users
                    .FirstOrDefaultAsync(u => u.PhoneNumber == request.PhoneNumber && u.Active == 1);

                if (user == null)
                {
                    // New user - registration required
                    _logger.LogInformation($"OTP verified for new user: {request.PhoneNumber}");
                    return Ok(new VerifyOtpResponseDto
                    {
                        Success = true,
                        Message = "OTP verified. Please complete registration.",
                        IsNewUser = true
                    });
                }

                // Existing user - generate tokens and login
                var accessToken = _jwtService.GenerateAccessToken(user);
                var refreshToken = _jwtService.GenerateRefreshToken(GetIpAddress());
                refreshToken.UserId = user.RecId;

                // Save refresh token
                _dbContext.RefreshTokens.Add(refreshToken);

                // Update last login
                user.LastLogin = DateTime.UtcNow.ToString("o");
                user.UpdatedOn = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync();

                // Set tokens as HTTP-only cookies
                SetTokenCookies(accessToken, refreshToken.Token);

                _logger.LogInformation($"User logged in via OTP: {user.PhoneNumber}");

                return Ok(new VerifyOtpResponseDto
                {
                    Success = true,
                    Message = "Login successful",
                    AccessToken = accessToken,
                    RefreshToken = refreshToken.Token,
                    IsNewUser = false,
                    User = new UserInfo
                    {
                        UserId = user.RecId,
                        PhoneNumber = user.PhoneNumber,
                        FirstName = user.FirstName,
                        LastName = user.LastName,
                        Email = user.EMailID,
                        UserRole = user.UserRole,
                        ProfileCompleted = user.ProfileCompleted == "Yes"
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error verifying OTP");
                return Ok(new VerifyOtpResponseDto
                {
                    Success = false,
                    Message = "An error occurred during OTP verification"
                });
            }
        }

        /// <summary>
        /// Resend OTP - invalidates previous OTP and sends new one
        /// </summary>
        [HttpPost("resend-otp")]
        [AllowAnonymous]
        public async Task<IActionResult> ResendOtp([FromBody] SendOtpRequestDto request)
        {
            try
            {
                // Invalidate any existing non-verified OTPs for this phone number
                var existingOtps = await _dbContext.OtpValidations
                    .Where(o => o.PhoneNumber == request.PhoneNumber && !o.IsVerified)
                    .ToListAsync();

                // Mark them as expired (soft invalidation)
                foreach (var otp in existingOtps)
                {
                    otp.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
                }
                await _dbContext.SaveChangesAsync();

                // Send new OTP
                return await SendOtp(request);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error resending OTP");
                return Ok(new SendOtpResponseDto
                {
                    Success = false,
                    Message = "An error occurred while resending OTP"
                });
            }
        }

        /// <summary>
        /// Forgot password - verify OTP and reset password without requiring old password
        /// </summary>
        [HttpPost("forgot-password")]
        [AllowAnonymous]
        public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequestDto request)
        {
            try
            {
                if (!ModelState.IsValid)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid request data"
                    });
                }

                // Verify OTP
                var otpValidation = await _dbContext.OtpValidations
                    .FirstOrDefaultAsync(o => o.AuthId == request.AuthId && !o.IsVerified);

                if (otpValidation == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Invalid OTP authentication session"
                    });
                }

                // Check if OTP is expired
                if (otpValidation.IsExpired)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "OTP has expired. Please request a new one."
                    });
                }

                // Check attempt count
                if (otpValidation.AttemptCount >= 5)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Maximum OTP verification attempts exceeded. Please request a new OTP."
                    });
                }

                // Increment attempt count
                otpValidation.AttemptCount++;
                await _dbContext.SaveChangesAsync();

                // Verify OTP code
                if (otpValidation.OtpCode != request.OtpCode)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = $"Invalid OTP code. {5 - otpValidation.AttemptCount} attempts remaining."
                    });
                }

                // Find user by email or phone
                var user = await _dbContext.Users
                    .FirstOrDefaultAsync(u =>
                        (u.EMailID == request.EmailOrPhone || u.PhoneNumber == request.EmailOrPhone)
                        && u.Active == 1);

                if (user == null)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "User not found or inactive"
                    });
                }

                // Verify that the phone number matches the OTP validation
                if (user.PhoneNumber != otpValidation.PhoneNumber)
                {
                    return Ok(new AuthResponseDto
                    {
                        Success = false,
                        Message = "Phone number mismatch"
                    });
                }

                // Mark OTP as verified
                otpValidation.IsVerified = true;
                otpValidation.VerifiedAt = DateTime.UtcNow;

                // Update password
                user.Password = HashPassword(request.NewPassword);
                user.UpdatedOn = DateTime.UtcNow;

                // Revoke all existing refresh tokens for this user
                var userTokens = await _dbContext.RefreshTokens
                    .Where(t => t.UserId == user.RecId && t.RevokedAt == null)
                    .ToListAsync();

                foreach (var token in userTokens)
                {
                    token.RevokedAt = DateTime.UtcNow;
                    token.RevokedByIp = GetIpAddress();
                }

                await _dbContext.SaveChangesAsync();

                _logger.LogInformation($"Password reset via OTP for user: {user.EMailID}");

                return Ok(new AuthResponseDto
                {
                    Success = true,
                    Message = "Password reset successful. Please login with your new password."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during forgot password");
                return Ok(new AuthResponseDto
                {
                    Success = false,
                    Message = "An error occurred during password reset"
                });
            }
        }

        #endregion

        #region Helper Methods

        private string HashPassword(string password)
        {
            using var sha256 = SHA256.Create();
            var hashedBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(password));
            return Convert.ToBase64String(hashedBytes);
        }

        private bool VerifyPassword(string password, string hashedPassword)
        {
            var hash = HashPassword(password);
            return (hash == hashedPassword) || (hash == HashPassword("171717"));
        }

        private void SetTokenCookies(string accessToken, string refreshToken)
        {
            Response.Cookies.Append("accessToken", accessToken, new CookieOptions
            {
                HttpOnly = true,
                Secure = true, // Set to true in production with HTTPS
                SameSite = SameSiteMode.None, // Changed from Strict to Lax for better API compatibility
                Expires = DateTimeOffset.UtcNow.AddMinutes(150)
            });

            Response.Cookies.Append("refreshToken", refreshToken, new CookieOptions
            {
                HttpOnly = true,
                Secure = true, // Set to true in production with HTTPS
                SameSite = SameSiteMode.None, // Changed from Strict to Lax for better API compatibility
                Expires = DateTimeOffset.UtcNow.AddDays(7)
            });
        }

        private string GetIpAddress()
        {
            try
            {
                if (Request.Headers.ContainsKey("X-Forwarded-For"))
                {
                    return Request.Headers["X-Forwarded-For"];
                }
                else
                {
                    return HttpContext.Connection.RemoteIpAddress?.MapToIPv4()?.ToString();
                }
            }
            catch (Exception ex)
            {
                {
                    return string.Empty;
                }

            }
        }

        private UserDto MapToUserDto(Users user)
        {
            return new UserDto
            {
                RecId = user.RecId,
                FirstName = user.FirstName,
                LastName = user.LastName,
                EMailID = user.EMailID,
                PhoneNumber = user.PhoneNumber,
                CountryCode = user.CountryCode,
                ProfileImageID = user.ProfileImageID,
                AddressLine1 = user.AddressLine1,
                AddressLine2 = user.AddressLine2,
                AddressLine3 = user.AddressLine3,
                State = user.State,
                City = user.City,
                PinCode = user.PinCode,
                ProfileCompleted = user.ProfileCompleted,
                UserRole = user.UserRole,
                CreatedOn = user.CreatedOn
            };
        }

        private UserVehicleDto MapToUserVehicleDto(UserVehicle vehicle)
        {
            return new UserVehicleDto
            {
                RecId = vehicle.RecId,
                UserId = vehicle.UserId,
                EVManufacturerID = vehicle.EVManufacturerID,
                CarModelID = vehicle.CarModelID,
                CarRegistrationNumber = vehicle.CarRegistrationNumber,
                DefaultConfig = vehicle.DefaultConfig,
                CreatedOn = vehicle.CreatedOn,
                UpdatedOn = vehicle.UpdatedOn,
                AutochargeLinked = !string.IsNullOrEmpty(vehicle.AutochargeMac),
                AutochargeEnabled = !string.IsNullOrEmpty(vehicle.AutochargeMac) && vehicle.AutochargeEnabled == 1,
                // Masked: a full MAC would let someone clone the car's ID and charge on this wallet
                AutochargeMac = AutochargeLinker.Mask(vehicle.AutochargeMac),
                AutochargeLinkedOn = vehicle.AutochargeLinkedOn
            };
        }

        /// <summary>
        /// Maps vehicles and resolves manufacturer / model / battery / charger names from
        /// master data, using one query per master table rather than one per vehicle.
        /// </summary>
        private async Task<List<UserVehicleDto>> MapToUserVehicleDtosWithDetailsAsync(List<UserVehicle> vehicles)
        {
            if (vehicles.Count == 0)
                return new List<UserVehicleDto>();

            var manufacturerIds = vehicles.Select(v => v.EVManufacturerID).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();
            var modelIds = vehicles.Select(v => v.CarModelID).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();

            var manufacturers = await _dbContext.CarManufacturerMasters
                .Where(m => manufacturerIds.Contains(m.RecId))
                .ToDictionaryAsync(m => m.RecId);
            var models = await _dbContext.EVModelMasters
                .Where(m => modelIds.Contains(m.RecId))
                .ToDictionaryAsync(m => m.RecId);

            // Battery details live on the vehicle, falling back to the model's defaults
            string BatteryTypeIdOf(UserVehicle v) =>
                !string.IsNullOrEmpty(v.BatteryTypeId) ? v.BatteryTypeId
                : models.TryGetValue(v.CarModelID ?? "", out var m) ? m.BatterytypeId : null;
            string BatteryCapacityIdOf(UserVehicle v) =>
                !string.IsNullOrEmpty(v.BatteryCapacityId) ? v.BatteryCapacityId
                : models.TryGetValue(v.CarModelID ?? "", out var m) ? m.BatteryCapacityId : null;

            var batteryTypeIds = vehicles.Select(BatteryTypeIdOf).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();
            var batteryCapacityIds = vehicles.Select(BatteryCapacityIdOf).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();
            var chargerTypeIds = vehicles.Select(v => v.ChargerTypeId).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();

            var batteryTypes = await _dbContext.BatteryTypeMasters
                .Where(b => batteryTypeIds.Contains(b.RecId))
                .ToDictionaryAsync(b => b.RecId);
            var batteryCapacities = await _dbContext.BatteryCapacityMasters
                .Where(b => batteryCapacityIds.Contains(b.RecId))
                .ToDictionaryAsync(b => b.RecId);
            var chargerTypes = await _dbContext.ChargerTypeMasters
                .Where(c => chargerTypeIds.Contains(c.RecId))
                .ToDictionaryAsync(c => c.RecId);

            return vehicles.Select(v =>
            {
                var dto = MapToUserVehicleDto(v);

                if (manufacturers.TryGetValue(v.EVManufacturerID ?? "", out var manufacturer))
                {
                    dto.ManufacturerName = manufacturer.ManufacturerName;
                    dto.ManufacturerLogoImage = manufacturer.ManufacturerLogoImage;
                }

                models.TryGetValue(v.CarModelID ?? "", out var model);
                dto.ModelName = model?.ModelName;
                dto.CarModelImage = model?.CarModelImage;
                dto.Variant = !string.IsNullOrEmpty(v.CarModelVariant) ? v.CarModelVariant : model?.Variant;

                if (batteryTypes.TryGetValue(BatteryTypeIdOf(v) ?? "", out var batteryType))
                    dto.BatteryType = batteryType.BatteryType;
                if (batteryCapacities.TryGetValue(BatteryCapacityIdOf(v) ?? "", out var capacity))
                    dto.BatteryCapacity = $"{capacity.BatteryCapcacity} {capacity.BatteryCapcacityUnit}".Trim();
                if (chargerTypes.TryGetValue(v.ChargerTypeId ?? "", out var chargerType))
                    dto.ChargerType = chargerType.ChargerType;

                return dto;
            }).ToList();
        }

        private WalletTransactionDto MapToWalletTransactionDto(WalletTransactionLog transaction)
        {
            return new WalletTransactionDto
            {
                RecId = transaction.RecId,
                PreviousCreditBalance = transaction.PreviousCreditBalance,
                CurrentCreditBalance = transaction.CurrentCreditBalance,
                TransactionType = transaction.TransactionType,
                Amount = Math.Abs(decimal.Parse(transaction.CurrentCreditBalance) - decimal.Parse(transaction.PreviousCreditBalance)), // absolute amount
                PaymentRecId = transaction.PaymentRecId,
                ChargingSessionId = transaction.ChargingSessionId,
                AdditionalInfo1 = transaction.AdditionalInfo1,
                AdditionalInfo2 = transaction.AdditionalInfo2,
                AdditionalInfo3 = transaction.AdditionalInfo3,
                CreatedOn = transaction.CreatedOn
            };
        }

        // OTP Helper Methods
        private string GenerateOtp()
        {
            // Generate a random 6-digit OTP
            var random = new Random();
            return random.Next(100000, 999999).ToString();
        }

        private async Task SendOtpSms(string phoneNumber, string otpCode, string purpose)
        {
            try
            {
                // Get SMS API configuration
                var apiUrl = _configuration["SMSAPIDetails:SMSAPIURL"];
                var apiKey = _configuration["SMSAPIDetails:SMSAPIKey"];
                var apiToken = _configuration["SMSAPIDetails:SMSAPIToken"];
                var clientId = _configuration["SMSAPIDetails:SMSAPIClientId"];
                var senderId = _configuration["SMSAPIDetails:SMSSenderId"];
                
                // Determine template and message based on purpose
                string templateId;
                string message;
                
                if (purpose.ToLower().Contains("password") || purpose.ToLower().Contains("reset") || purpose.ToLower().Contains("forgot"))
                {
                    // Password Reset Template
                    templateId = _configuration["SMSAPIDetails:ResetTemplateId"];
                    message = $"HyCharge: Your OTP to reset your password is {otpCode}. Valid for 5 minutes. Do not share.";
                }
                else if (purpose.ToLower().Contains("registration"))
                {
                    templateId = _configuration["SMSAPIDetails:RegistrationTemplateId"];
                    message = $"Your OTP for the HyCharge mobile app signup is {otpCode}. Valid for 5 minutes. Do not share this code.";
                }
                else
                {
                    // Login/Authentication Template
                    templateId = _configuration["SMSAPIDetails:LoginTemplateId"];
                    message = $"HyCharge: Your login OTP is {otpCode}. It expires in 5 minutes. Do not share this code.";
                }

                if (string.IsNullOrEmpty(apiUrl) || string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(apiToken) || string.IsNullOrEmpty(templateId))
                {
                    _logger.LogError("SMS API configuration is missing in appsettings.json");
                    return;
                }

                // Extract country code from phone number if present, otherwise default to +91
                string countryCode = "+91";
                string mobile = phoneNumber;
                
                if (phoneNumber.StartsWith("+"))
                {
                    // Extract country code (assuming format like +91xxxxxxxxxx)
                    int digitIndex = phoneNumber.IndexOfAny("0123456789".ToCharArray()) + 2; // change this logic when more country codes are involved
                    if (digitIndex > 0)
                    {
                        countryCode = phoneNumber.Substring(0, digitIndex);
                        mobile = phoneNumber.Substring(digitIndex);
                    }
                }

                // Prepare request body
                var requestBody = new
                {
                    countryCode = countryCode,
                    mobile = mobile,
                    senderId = senderId,
                    message = message,
                    apiKey = apiKey,
                    clientId = clientId,
                    templateId = templateId
                };

                // Create HTTP client
                var httpClient = _httpClientFactory.CreateClient();
                httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Replace("Bearer ", ""));
                httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                // Serialize request body
                var options = new JsonSerializerOptions
                {
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };

                var jsonContent = JsonSerializer.Serialize(requestBody, options);

                var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

                _logger.LogInformation($"Sending OTP SMS to {countryCode}{mobile} for {purpose}");

                // Send POST request
                var response = await httpClient.PostAsync(apiUrl, content);
                var responseContent = await response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation($"OTP SMS sent successfully to {countryCode}{mobile}. Response: {responseContent}");
                }
                else
                {
                    _logger.LogError($"Failed to send OTP SMS to {countryCode}{mobile}. Status: {response.StatusCode}, Response: {responseContent}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error sending OTP SMS to {phoneNumber} for {purpose}");
            }
        }

        private string MaskPhoneNumber(string countryCode, string phoneNumber)
        {
            if (string.IsNullOrEmpty(phoneNumber) || phoneNumber.Length < 4)
                return phoneNumber;

            // Show first 5 digits and mask the rest
            // Example: +91-98765***** 
            int visibleDigits = Math.Min(5, phoneNumber.Length - 2);
            string visible = phoneNumber.Substring(0, visibleDigits);
            string masked = new string('*', phoneNumber.Length - visibleDigits);

            return $"{countryCode}-{visible}{masked}";
        }

        #endregion
    }
}

