using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Application.Api.Authentication;
using ConfigServer.Domain.Security.Local;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace ConfigServer.Application.Api.Controllers
{
    public sealed class LoginRequest
    {
        public string Username { get; set; }
        public string Password { get; set; }
    }

    public sealed class ChangePasswordRequest
    {
        public string CurrentPassword { get; set; }
        public string NewPassword { get; set; }
    }

    /// <summary>Sign-in for Auth:Mode=Local (the built-in users). Every endpoint answers 501 in the other modes.</summary>
    [ApiController]
    [Route("api/auth")]
    public class LocalAuthController : ControllerBase
    {
        private readonly AuthOptions _options;
        private readonly IServiceProvider _services;

        public LocalAuthController(AuthOptions options, IServiceProvider services)
        {
            _options = options;
            _services = services;
        }

        [HttpPost("login")]
        [AllowAnonymous]
        public async Task<IActionResult> Login([FromBody] LoginRequest body, CancellationToken cancellationToken)
        {
            if (!Enabled) return Disabled();
            if (body == null || string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrEmpty(body.Password))
                return BadRequest(new { error = "Username and password are required." });

            var throttle = _services.GetRequiredService<LoginThrottle>();
            var client = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var wait = throttle.RetryAfterSeconds(body.Username, client);
            if (wait > 0)
            {
                Response.Headers["Retry-After"] = wait.ToString();
                return StatusCode(StatusCodes.Status429TooManyRequests, new { error = $"Too many failed sign-ins. Try again in {wait} seconds." });
            }

            var user = await _services.GetRequiredService<LocalUserManager>().AuthenticateAsync(body.Username, body.Password, cancellationToken);
            if (user == null)
            {
                throttle.Failed(body.Username, client);
                return Unauthorized(new { error = "Invalid username or password." });
            }

            throttle.Succeeded(body.Username, client);
            return Ok(TokenResponse(user));
        }

        /// <summary>A new token for the caller (call before the current one expires).</summary>
        [HttpPost("refresh")]
        [Authorize]
        public async Task<IActionResult> Refresh(CancellationToken cancellationToken)
        {
            if (!Enabled) return Disabled();
            var user = await CurrentUser(cancellationToken);
            return user == null ? Unauthorized(new { error = "Sign in with a user account." }) : Ok(TokenResponse(user));
        }

        /// <summary>The caller changes their own password; returns a fresh token.</summary>
        [HttpPost("password")]
        [Authorize]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest body, CancellationToken cancellationToken)
        {
            if (!Enabled) return Disabled();
            if (body == null) return BadRequest(new { error = "Body must contain currentPassword and newPassword." });
            var user = await CurrentUser(cancellationToken);
            if (user == null) return Unauthorized(new { error = "Sign in with a user account." });
            try
            {
                await _services.GetRequiredService<LocalUserManager>().ChangePasswordAsync(user.Username, body.CurrentPassword, body.NewPassword, cancellationToken);
            }
            catch (LocalUserValidationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
            return Ok(TokenResponse(user));
        }

        private bool Enabled => _options.Mode == AuthMode.Local;

        private IActionResult Disabled() => StatusCode(StatusCodes.Status501NotImplemented, new { error = "Local authentication is not enabled (Auth:Mode=Local)." });

        private async Task<LocalUser> CurrentUser(CancellationToken cancellationToken)
        {
            if (ConfigPrincipal.Via(User) != AuthVia.Local) return null;
            return await _services.GetRequiredService<LocalUserManager>().GetAsync(User.FindFirst("sub")?.Value, cancellationToken);
        }

        private object TokenResponse(LocalUser user)
        {
            var (token, expiresAt) = _services.GetRequiredService<LocalTokenService>().Issue(user);
            return new { token, expiresAt, username = user.Username, name = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName };
        }
    }

    public sealed class CreateLocalUserRequest
    {
        public string Username { get; set; }
        public string Password { get; set; }
        public string DisplayName { get; set; }
        public string[] Roles { get; set; }
    }

    public sealed class UpdateLocalUserRequest
    {
        /// <summary>Null = unchanged, "" = clear.</summary>
        public string DisplayName { get; set; }
        public string[] Roles { get; set; }
        public bool? Disabled { get; set; }
    }

    public sealed class SetPasswordRequest
    {
        public string Password { get; set; }
    }

    /// <summary>Management of the built-in users (config:admin, never an API key). Password hashes are never returned.</summary>
    [ApiController]
    [Route("api/users")]
    [Authorize(Policy = ConfigPolicies.Admin)]
    public class LocalUsersController : ControllerBase
    {
        private readonly AuthOptions _options;
        private readonly IServiceProvider _services;

        public LocalUsersController(AuthOptions options, IServiceProvider services)
        {
            _options = options;
            _services = services;
        }

        [HttpGet]
        public async Task<IActionResult> List(CancellationToken cancellationToken)
        {
            if (!Enabled) return Disabled();
            var users = await Manager.ListAsync(cancellationToken);
            return Ok(users.OrderBy(u => u.Username, StringComparer.Ordinal).Select(ToJson).ToList());
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreateLocalUserRequest body, CancellationToken cancellationToken)
        {
            if (!Enabled) return Disabled();
            if (body == null) return BadRequest(new { error = "Body must be a JSON object with username and password." });
            return await Run(async () =>
            {
                var user = await Manager.CreateAsync(body.Username, body.Password, body.Roles, body.DisplayName, cancellationToken);
                return Created($"api/users/{user.Username}", ToJson(user));
            });
        }

        [HttpPut("{username}")]
        public async Task<IActionResult> Update(string username, [FromBody] UpdateLocalUserRequest body, CancellationToken cancellationToken)
        {
            if (!Enabled) return Disabled();
            if (body == null) return BadRequest(new { error = "Body must be a JSON object." });
            return await Run(async () => Ok(ToJson(await Manager.UpdateAsync(username, body.Roles, body.Disabled, body.DisplayName, body.DisplayName != null, cancellationToken))));
        }

        /// <summary>Sets a new password without the old one (for a forgotten password).</summary>
        [HttpPost("{username}/password")]
        public async Task<IActionResult> SetPassword(string username, [FromBody] SetPasswordRequest body, CancellationToken cancellationToken)
        {
            if (!Enabled) return Disabled();
            return await Run(async () =>
            {
                await Manager.SetPasswordAsync(username, body?.Password, cancellationToken);
                return NoContent();
            });
        }

        [HttpDelete("{username}")]
        public async Task<IActionResult> Delete(string username, CancellationToken cancellationToken)
        {
            if (!Enabled) return Disabled();
            return await Run(async () =>
            {
                await Manager.DeleteAsync(username, cancellationToken);
                return NoContent();
            });
        }

        private bool Enabled => _options.Mode == AuthMode.Local;

        private LocalUserManager Manager => _services.GetRequiredService<LocalUserManager>();

        private IActionResult Disabled() => StatusCode(StatusCodes.Status501NotImplemented, new { error = "Local authentication is not enabled (Auth:Mode=Local)." });

        private static async Task<IActionResult> Run(Func<Task<IActionResult>> action)
        {
            try
            {
                return await action();
            }
            catch (LocalUserValidationException ex)
            {
                return new BadRequestObjectResult(new { error = ex.Message });
            }
            catch (LocalUserNotFoundException ex)
            {
                return new NotFoundObjectResult(new { error = ex.Message });
            }
            catch (LocalUserConflictException ex)
            {
                return new ConflictObjectResult(new { error = ex.Message });
            }
        }

        private static object ToJson(LocalUser u) => new
        {
            username = u.Username,
            displayName = u.DisplayName,
            roles = u.Roles,
            disabled = u.IsDisabled,
            createdAt = u.CreatedAt,
            passwordChangedAt = u.PasswordChangedAt,
            lastLoginAt = u.LastLoginAt
        };
    }
}
