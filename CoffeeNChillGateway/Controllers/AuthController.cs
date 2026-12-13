using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Azure;
using Azure.Data.Tables;
using CoffeeNChillGateway.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;

namespace CoffeeNChillGateway.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private static readonly string[] AllowedRoles = { "Admin", "Staff", "Customer" };

        private readonly IConfiguration _configuration;
        private readonly TableClient _tableClient;
        private static bool _tableChecked;
        private static readonly object _tableLock = new();

        public AuthController(IConfiguration configuration)
        {
            _configuration = configuration;

            string? connectionString =
                _configuration.GetConnectionString("AzureStorage")
                ?? _configuration["AzureStorage:ConnectionString"];

            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "Azure Storage connection string is missing from configuration.");
            }

            _tableClient = new TableClient(connectionString, "Users");
            EnsureTableExists();
        }

        private void EnsureTableExists()
        {
            if (_tableChecked)
            {
                return;
            }

            lock (_tableLock)
            {
                if (!_tableChecked)
                {
                    _tableClient.CreateIfNotExists();
                    _tableChecked = true;
                }
            }
        }

        // An email may only exist once, whatever its role, so login can never
        // find two accounts with different roles for the same address.
        private async Task<bool> EmailExistsAsync(string normalizedEmail)
        {
            await foreach (UserProfile existing in _tableClient
                .QueryAsync<UserProfile>(
                    u => u.RowKey == normalizedEmail,
                    cancellationToken: HttpContext.RequestAborted))
            {
                return existing != null;
            }

            return false;
        }

        // Public registration. Always creates a Customer.
        [HttpPost("register")]
        public async Task<IActionResult> Register([FromBody] RegisterRequest request)
        {
            if (request == null ||
                string.IsNullOrWhiteSpace(request.Email) ||
                string.IsNullOrWhiteSpace(request.Password))
            {
                return BadRequest("Email and password are required.");
            }

            string normalizedEmail = request.Email.Trim().ToLowerInvariant();

            if (await EmailExistsAsync(normalizedEmail))
            {
                return Conflict("User already exists.");
            }

            string passwordHash = BCrypt.Net.BCrypt.HashPassword(request.Password);

            // Force public registrations to Customer so callers cannot self-assign Admin or Staff.
            var user = new UserProfile
            {
                PartitionKey = "Customer",
                RowKey = normalizedEmail,
                PasswordHash = passwordHash,
                FullName = string.IsNullOrWhiteSpace(request.FullName)
                    ? normalizedEmail
                    : request.FullName.Trim(),
                CreatedDate = DateTimeOffset.UtcNow
            };

            try
            {
                await _tableClient.AddEntityAsync(user, HttpContext.RequestAborted);
                return Ok(new { message = "User registered successfully." });
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                return Conflict("User already exists.");
            }
        }

        // Admin only. Creates a Staff, Admin or Customer account.
        [HttpPost("users")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest request)
        {
            if (request == null ||
                string.IsNullOrWhiteSpace(request.Email) ||
                string.IsNullOrWhiteSpace(request.Password))
            {
                return BadRequest("Email and password are required.");
            }

            string? role = AllowedRoles.FirstOrDefault(r =>
                string.Equals(r, request.Role, StringComparison.OrdinalIgnoreCase));

            if (role == null)
            {
                return BadRequest("Role must be Admin, Staff or Customer.");
            }

            string normalizedEmail = request.Email.Trim().ToLowerInvariant();

            if (await EmailExistsAsync(normalizedEmail))
            {
                return Conflict("User already exists.");
            }

            var user = new UserProfile
            {
                PartitionKey = role,
                RowKey = normalizedEmail,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password),
                FullName = string.IsNullOrWhiteSpace(request.FullName)
                    ? normalizedEmail
                    : request.FullName.Trim(),
                CreatedDate = DateTimeOffset.UtcNow
            };

            try
            {
                await _tableClient.AddEntityAsync(user, HttpContext.RequestAborted);
                return Ok(new { message = $"{role} account created." });
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                return Conflict("User already exists.");
            }
        }

        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            if (request == null ||
                string.IsNullOrWhiteSpace(request.Email) ||
                string.IsNullOrWhiteSpace(request.Password))
            {
                return Unauthorized("Invalid email or password.");
            }

            try
            {
                string normalizedEmail = request.Email.Trim().ToLowerInvariant();
                UserProfile? user = null;

                await foreach (UserProfile candidate in _tableClient
                    .QueryAsync<UserProfile>(
                        u => u.RowKey == normalizedEmail,
                        cancellationToken: HttpContext.RequestAborted))
                {
                    user = candidate;
                    break;
                }

                if (user == null ||
                    string.IsNullOrWhiteSpace(user.PasswordHash) ||
                    !BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash))
                {
                    return Unauthorized("Invalid email or password.");
                }

                string jwtKey = _configuration["Jwt:Key"]
                    ?? throw new InvalidOperationException("Jwt:Key is missing from configuration.");

                var tokenHandler = new JwtSecurityTokenHandler();
                byte[] key = Encoding.UTF8.GetBytes(jwtKey);

                var tokenDescriptor = new SecurityTokenDescriptor
                {
                    Subject = new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.Name, user.FullName ?? user.RowKey),
                        new Claim(ClaimTypes.Email, user.RowKey),
                        new Claim(ClaimTypes.Role, user.PartitionKey)
                    }),
                    Expires = DateTime.UtcNow.AddHours(2),
                    Issuer = _configuration["Jwt:Issuer"],
                    Audience = _configuration["Jwt:Audience"],
                    SigningCredentials = new SigningCredentials(
                        new SymmetricSecurityKey(key),
                        SecurityAlgorithms.HmacSha256Signature)
                };

                SecurityToken token = tokenHandler.CreateToken(tokenDescriptor);
                return Ok(new { token = tokenHandler.WriteToken(token) });
            }
            catch (Exception)
            {
                return StatusCode(500, "An error occurred during login.");
            }
        }
    }

    // Public registration: no role field, everyone who registers is a Customer.
    public class RegisterRequest
    {
        public string Email { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
    }

    // Admin-only account creation: the role is chosen by the Admin.
    public class CreateUserRequest
    {
        public string Email { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Role { get; set; } = "Staff";
    }

    public class LoginRequest
    {
        public string Email { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
    }
}