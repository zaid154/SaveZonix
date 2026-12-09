using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using SaveZonix.Core;
using SaveZonix.Data;
using SaveZonix.Endpoints;
using SaveZonix.Models;
using SaveZonix.Services;
using StreamHelper.Data;
using StreamHelper.Services;
using StreamHelper.ViewModels;
using Zonix.Core;

namespace StreamHelper.Controllers;

public class AccountController : Controller
{
    public const string ExternalAuthScheme = "ExternalCookie";

    private readonly IMongoCollection<BsonDocument>? _usersCollection;
    private readonly IEmailService _emailService;
    private readonly IDownloadHistoryService _downloadHistoryService;
    private readonly IAdminSettingsService _adminSettingsService;
    private readonly IDownloadAnalyticsService _analyticsService;
    private readonly IPlaylistQueueManager _queueManager;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly IAuthenticationSchemeProvider? _schemeProvider;

    private static readonly HttpClient _authClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    public AccountController(
        IMongoDatabase? mongoDb = null,
        IEmailService emailService = null!,
        IDownloadHistoryService downloadHistoryService = null!,
        IAdminSettingsService adminSettingsService = null!,
        IDownloadAnalyticsService analyticsService = null!,
        IPlaylistQueueManager queueManager = null!,
        IServiceScopeFactory? scopeFactory = null,
        IAuthenticationSchemeProvider? schemeProvider = null)
    {
        _usersCollection = mongoDb?.GetCollection<BsonDocument>("users");
        _emailService = emailService;
        _downloadHistoryService = downloadHistoryService;
        _adminSettingsService = adminSettingsService;
        _analyticsService = analyticsService;
        _queueManager = queueManager;
        _scopeFactory = scopeFactory;
        _schemeProvider = schemeProvider;
    }

    private static bool VerifyUserPassword(string password, string storedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(storedHash)) return false;
        return MediaHelper.VerifyPassword(password, storedHash);
    }

    private async Task<BsonDocument?> FindUserByEmailAsync(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || _usersCollection == null) return null;
        try
        {
            var normalized = email.Trim().ToLowerInvariant();
            var filter = Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("email", normalized),
                Builders<BsonDocument>.Filter.Eq("Email", normalized)
            );
            return await _usersCollection.Find(filter).FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AccountController] FindUserByEmailAsync fallback: {ex.Message}");
            return null;
        }
    }

    private async Task<BsonDocument?> FindUserByIdAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || _usersCollection == null) return null;
        try
        {
            var fb = Builders<BsonDocument>.Filter;
            FilterDefinition<BsonDocument> filter = ObjectId.TryParse(id, out var oid)
                ? fb.Or(fb.Eq("_id", oid), fb.Eq("_id", id), fb.Eq("id", id), fb.Eq("Id", id))
                : fb.Or(fb.Eq("_id", id), fb.Eq("id", id), fb.Eq("Id", id));
            return await _usersCollection.Find(filter).FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AccountController] FindUserByIdAsync fallback: {ex.Message}");
            return null;
        }
    }

    private static string? GetBsonString(BsonDocument doc, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (doc.TryGetValue(k, out var v) && v != null && !v.IsBsonNull)
                return v.IsString ? v.AsString : v.ToString();
        }
        return null;
    }

    private static bool? GetBsonBool(BsonDocument doc, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (doc.TryGetValue(k, out var v) && v != null && !v.IsBsonNull && v.IsBoolean)
                return v.AsBoolean;
        }
        return null;
    }

    private static DateTime? GetBsonDateTime(BsonDocument doc, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (doc.TryGetValue(k, out var v) && v != null && !v.IsBsonNull)
            {
                if (v.IsValidDateTime) return v.ToUniversalTime();
                if (v.IsString && DateTime.TryParse(v.AsString, out var parsed)) return parsed.ToUniversalTime();
            }
        }
        return null;
    }

    private async Task SignInUserAsync(BsonDocument userDoc, bool isPersistent)
    {
        string? rawId = userDoc.Contains("_id") && !userDoc["_id"].IsBsonNull ? userDoc["_id"].ToString() : null;
        string id = string.IsNullOrWhiteSpace(rawId) ? Guid.NewGuid().ToString("N") : rawId;
        string email = (GetBsonString(userDoc, "email", "Email") ?? "").Trim().ToLowerInvariant();
        string fullName = GetBsonString(userDoc, "FullName", "name") ?? (string.IsNullOrEmpty(email) ? "User" : email.Split('@')[0]);
        string role = GetBsonString(userDoc, "role", "Role") ?? "User";
        bool isAdmin = string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase);
        if (isAdmin) role = "Admin";

        bool isVip = isAdmin;
        if (!isVip && GetBsonBool(userDoc, "isVip", "IsVip") == true)
        {
            DateTime? expiry = GetBsonDateTime(userDoc, "vipExpiresAt", "VipExpiresAt");
            isVip = expiry == null || expiry >= DateTime.UtcNow;
        }

        await SignInIdentityAsync(id, fullName, email, role, isVip, isPersistent);
    }

    private async Task SignInIdentityAsync(string id, string fullName, string email, string role, bool isVip, bool isPersistent)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id),
            new(ClaimTypes.Name, string.IsNullOrWhiteSpace(fullName) ? "User" : fullName),
            new(ClaimTypes.Email, email),
            new(ClaimTypes.Role, role),
            new("isVip", isVip ? "true" : "false")
        };

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);
        var authProps = new AuthenticationProperties
        {
            IsPersistent = isPersistent,
            ExpiresUtc = isPersistent ? DateTimeOffset.UtcNow.AddDays(30) : null
        };

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, authProps);
    }

    [HttpGet]
    [AllowAnonymous]
    public IActionResult Login(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return RedirectToAction("Index", "Home");
        }

        ViewData["ReturnUrl"] = returnUrl;
        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    private async Task<(bool Success, string? ErrorMessage, BsonDocument? UserDoc)> TryCloudLoginAsync(string email, string password)
    {
        var cloudUrls = new[]
        {
            "https://savezonix-pro.vercel.app/api/auth/login",
            "https://savezonix.onrender.com/api/auth/login"
        };

        string cleanEmail = email.Trim().ToLowerInvariant();
        var payload = JsonSerializer.Serialize(new { email = cleanEmail, password });

        foreach (var url in cloudUrls)
        {
            try
            {
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var resp = await _authClient.PostAsync(url, content, cts.Token);
                var json = await resp.Content.ReadAsStringAsync(cts.Token);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (resp.IsSuccessStatusCode && root.TryGetProperty("success", out var s) && s.GetBoolean())
                {
                    if (root.TryGetProperty("user", out var u))
                    {
                        string? rawId = u.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                        string id = string.IsNullOrWhiteSpace(rawId) ? Guid.NewGuid().ToString("N") : rawId.Trim();
                        string name = u.TryGetProperty("name", out var nProp) ? nProp.GetString() ?? cleanEmail.Split('@')[0] : cleanEmail.Split('@')[0];
                        string uEmail = (u.TryGetProperty("email", out var eProp) ? eProp.GetString() ?? cleanEmail : cleanEmail).Trim().ToLowerInvariant();
                        string role = u.TryGetProperty("role", out var rProp) ? rProp.GetString() ?? "User" : "User";
                        bool isVip = u.TryGetProperty("isVip", out var vProp) && vProp.GetBoolean();
                        DateTime? vipExp = null;
                        if (u.TryGetProperty("vipExpiresAt", out var veProp) && veProp.ValueKind == JsonValueKind.String && DateTime.TryParse(veProp.GetString(), out var parsedExp))
                        {
                            vipExp = parsedExp.ToUniversalTime();
                        }

                        var userDoc = new BsonDocument
                        {
                            { "_id", id },
                            { "name", name },
                            { "FullName", name },
                            { "email", uEmail },
                            { "Email", uEmail },
                            { "role", role },
                            { "Role", role },
                            { "isVip", isVip },
                            { "vipExpiresAt", vipExp.HasValue ? vipExp.Value : BsonNull.Value },
                            { "isActive", true },
                            { "IsActive", true },
                            { "emailConfirmed", true }
                        };

                        string localHash = MediaHelper.HashPassword(password);
                        var cacheUser = new SaveZonixUser
                        {
                            Id = id,
                            FullName = name,
                            Email = uEmail,
                            Role = role,
                            IsVip = isVip,
                            VipExpiresAt = vipExp,
                            IsActive = true,
                            PasswordHash = localHash
                        };

                        if (_scopeFactory != null)
                            await AuthEndpoints.UpsertLocalSqliteUserAsync(_scopeFactory, cacheUser, emailConfirmed: true);

                        try { await _analyticsService.CreateOrUpdateUserAsync(cacheUser); } catch { }

                        return (true, null, userDoc);
                    }
                }
                else if (resp.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                {
                    string errMsg = "Invalid email or password.";
                    if (root.TryGetProperty("error", out var errProp) && !string.IsNullOrWhiteSpace(errProp.GetString()))
                        errMsg = errProp.GetString()!;
                    else if (root.TryGetProperty("message", out var msgProp) && !string.IsNullOrWhiteSpace(msgProp.GetString()))
                        errMsg = msgProp.GetString()!;
                    return (false, errMsg, null);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AccountController] Cloud auth attempt at {url} failed: {ex.Message}");
            }
        }

        return (false, null, null);
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        string cleanEmail = (model.Email ?? "").Trim().ToLowerInvariant();
        var user = await FindUserByEmailAsync(cleanEmail);
        LocalUser? localUser = user == null && _scopeFactory != null
            ? await FindLocalSqliteUserEntityAsync(cleanEmail)
            : null;

        if (user == null && localUser == null)
        {
            var (cloudOk, cloudError, cloudUser) = await TryCloudLoginAsync(cleanEmail, model.Password);
            if (cloudOk && cloudUser != null)
            {
                await SignInUserAsync(cloudUser, model.RememberMe);
                if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                    return Redirect(model.ReturnUrl);
                return RedirectToAction("Index", "Home");
            }

            ModelState.AddModelError(string.Empty, cloudError ?? "Invalid email or password.");
            return View(model);
        }

        bool isActive = user != null
            ? (GetBsonBool(user, "isActive", "IsActive") ?? true)
            : localUser!.IsActive;

        if (!isActive)
        {
            ModelState.AddModelError(string.Empty, "Your account has been deactivated. Please contact support.");
            return View(model);
        }

        bool emailReq = await _adminSettingsService.GetSettingBoolAsync("EmailVerificationRequired", false);
        bool emailConfirmed = user != null
            ? (GetBsonBool(user, "emailConfirmed", "EmailConfirmed") ?? true)
            : localUser!.EmailConfirmed;

        if (emailReq && !emailConfirmed)
        {
            ModelState.AddModelError(string.Empty, "Please verify your email address before logging in. Check your inbox for the verification link.");
            return View(model);
        }

        string storedHash = user != null
            ? (GetBsonString(user, "password", "PasswordHash") ?? "")
            : (localUser!.PasswordHash ?? "");

        if (!VerifyUserPassword(model.Password, storedHash))
        {
            var (cloudOk, cloudError, cloudUser) = await TryCloudLoginAsync(cleanEmail, model.Password);
            if (cloudOk && cloudUser != null)
            {
                await SignInUserAsync(cloudUser, model.RememberMe);
                if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                    return Redirect(model.ReturnUrl);
                return RedirectToAction("Index", "Home");
            }

            ModelState.AddModelError(string.Empty, cloudError ?? "Invalid email or password.");
            return View(model);
        }

        if (_usersCollection != null && user != null)
        {
            try
            {
                var update = Builders<BsonDocument>.Update.Set("lastLoginAt", DateTime.UtcNow);
                await _usersCollection.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_id", user["_id"]), update);
            }
            catch { }
        }

        if (user != null)
        {
            await SignInUserAsync(user, model.RememberMe);
        }
        else if (localUser != null)
        {
            bool isAdmin = string.Equals(localUser.Role, "Admin", StringComparison.OrdinalIgnoreCase);
            bool activeVip = isAdmin || (localUser.IsVip && (localUser.VipExpiresAt == null || localUser.VipExpiresAt >= DateTime.UtcNow));
            await SignInIdentityAsync(localUser.Id, localUser.FullName, localUser.Email, isAdmin ? "Admin" : localUser.Role, activeVip, model.RememberMe);
        }

        if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
            return Redirect(model.ReturnUrl);
        return RedirectToAction("Index", "Home");
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Register(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Home");

        bool regEnabled = await _adminSettingsService.GetSettingBoolAsync("RegistrationEnabled", true);
        if (!regEnabled)
        {
            ViewBag.ErrorMessage = "Registration is currently disabled by administrator.";
            return View("RegistrationDisabled");
        }

        ViewData["ReturnUrl"] = returnUrl;
        return View(new RegisterViewModel());
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(RegisterViewModel model, string? returnUrl = null)
    {
        if (!ModelState.IsValid) return View(model);

        bool regEnabled = await _adminSettingsService.GetSettingBoolAsync("RegistrationEnabled", true);
        if (!regEnabled)
        {
            ModelState.AddModelError(string.Empty, "Registration is currently disabled by administrator.");
            return View(model);
        }

        string normalizedEmail = model.Email.Trim().ToLowerInvariant();
        if (await FindUserByEmailAsync(normalizedEmail) != null || await FindLocalSqliteUserEntityAsync(normalizedEmail) != null)
        {
            ModelState.AddModelError("Email", "An account with this email address already exists.");
            return View(model);
        }

        string passwordHash = MediaHelper.HashPassword(model.Password);
        string name = model.FullName.Trim();
        bool emailReq = await _adminSettingsService.GetSettingBoolAsync("EmailVerificationRequired", false);
        bool confirmedInitially = !emailReq;
        string? rawToken = emailReq ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) : null;
        string? tokenHash = rawToken != null ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))) : null;
        DateTime? tokenExpiry = emailReq ? DateTime.UtcNow.AddHours(24) : null;

        var newUserDoc = new BsonDocument
        {
            { "name", name },
            { "FullName", name },
            { "email", normalizedEmail },
            { "Email", normalizedEmail },
            { "password", passwordHash },
            { "PasswordHash", passwordHash },
            { "role", "User" },
            { "Role", "User" },
            { "isVip", false },
            { "isActive", true },
            { "IsActive", true },
            { "emailConfirmed", confirmedInitially },
            { "emailVerificationTokenHash", tokenHash ?? (BsonValue)BsonNull.Value },
            { "emailVerificationExpiresAt", tokenExpiry.HasValue ? tokenExpiry.Value : BsonNull.Value },
            { "createdAt", DateTime.UtcNow },
            { "updatedAt", DateTime.UtcNow }
        };

        if (_usersCollection != null)
        {
            await _usersCollection.InsertOneAsync(newUserDoc);
        }

        var localUserObj = new SaveZonixUser
        {
            Id = newUserDoc.Contains("_id") ? newUserDoc["_id"].ToString()! : Guid.NewGuid().ToString("N"),
            Email = normalizedEmail,
            FullName = name,
            PasswordHash = passwordHash,
            Role = "User",
            AuthProvider = "Local",
            IsActive = true,
            IsVip = false,
            CreatedAt = DateTime.UtcNow
        };

        if (_scopeFactory != null)
        {
            await AuthEndpoints.UpsertLocalSqliteUserAsync(_scopeFactory, localUserObj, confirmedInitially, tokenHash, tokenExpiry);
        }
        await _analyticsService.CreateOrUpdateUserAsync(localUserObj);

        if (emailReq && rawToken != null)
        {
            string confirmationLink = Url.Action("VerifyEmail", "Account", new { email = normalizedEmail, token = rawToken }, Request.Scheme) ?? "";
            if (!string.IsNullOrEmpty(confirmationLink))
            {
                try { await _emailService.SendEmailConfirmationAsync(normalizedEmail, confirmationLink); } catch { }
            }
            return RedirectToAction("VerifyEmailSent", new { email = normalizedEmail });
        }

        await SignInUserAsync(newUserDoc, isPersistent: true);

        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            return Redirect(returnUrl);
        return RedirectToAction("Index", "Home");
    }

    [HttpGet]
    [AllowAnonymous]
    public IActionResult VerifyEmailSent(string email)
    {
        ViewBag.Email = email;
        return View();
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> VerifyEmail(string? email, string? token)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(token))
        {
            return View(new VerifyEmailViewModel { IsSuccess = false, Message = "Invalid email confirmation link." });
        }

        string cleanEmail = email.Trim().ToLowerInvariant();
        string providedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim())));

        var mongoUser = await FindUserByEmailAsync(cleanEmail);
        var localUser = await FindLocalSqliteUserEntityAsync(cleanEmail);
        if (mongoUser == null && localUser == null)
        {
            return View(new VerifyEmailViewModel { IsSuccess = false, Message = "User account not found." });
        }

        string? storedHash = mongoUser != null
            ? GetBsonString(mongoUser, "emailVerificationTokenHash", "EmailVerificationTokenHash")
            : localUser?.EmailVerificationTokenHash;
        DateTime? expiresAt = mongoUser != null
            ? GetBsonDateTime(mongoUser, "emailVerificationExpiresAt", "EmailVerificationExpiresAt")
            : localUser?.EmailVerificationExpiresAt;

        if (string.IsNullOrEmpty(storedHash) ||
            !StreamSecurityHelper.ConstantTimeEquals(providedHash, storedHash) ||
            (expiresAt.HasValue && DateTime.UtcNow > expiresAt.Value))
        {
            return View(new VerifyEmailViewModel { IsSuccess = false, Message = "Confirmation token is invalid or expired. Please request a new confirmation email." });
        }

        if (_usersCollection != null && mongoUser != null)
        {
            var update = Builders<BsonDocument>.Update
                .Set("emailConfirmed", true)
                .Unset("emailVerificationTokenHash")
                .Unset("emailVerificationExpiresAt");
            await _usersCollection.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_id", mongoUser["_id"]), update);
        }

        if (_scopeFactory != null && localUser != null)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
            var dbUser = await db.LocalUsers.FirstOrDefaultAsync(u => u.Email == cleanEmail);
            if (dbUser != null)
            {
                dbUser.EmailConfirmed = true;
                dbUser.EmailVerificationTokenHash = null;
                dbUser.EmailVerificationExpiresAt = null;
                dbUser.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }
        }

        return View(new VerifyEmailViewModel { IsSuccess = true, Message = "Your email has been confirmed successfully! You can now sign in and access all features." });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction("Index", "Home");
    }

    [HttpGet]
    [AllowAnonymous]
    public IActionResult ForgotPassword()
    {
        return View();
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        string cleanEmail = (model.Email ?? "").Trim().ToLowerInvariant();
        bool sent = false;
        string? lastError = null;

        var cloudApiUrls = new[]
        {
            "https://savezonix.onrender.com/api/auth/send-reset-otp",
            "https://savezonix-pro.vercel.app/api/auth/send-reset-otp"
        };

        foreach (var url in cloudApiUrls)
        {
            try
            {
                var payload = JsonSerializer.Serialize(new { email = cleanEmail });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await _authClient.PostAsync(url, content);
                var respStr = await resp.Content.ReadAsStringAsync();

                if (resp.IsSuccessStatusCode)
                {
                    sent = true;
                    break;
                }

                try
                {
                    using var doc = JsonDocument.Parse(respStr);
                    if (doc.RootElement.TryGetProperty("error", out var e)) lastError = e.GetString();
                    else if (doc.RootElement.TryGetProperty("message", out var m)) lastError = m.GetString();
                }
                catch { }
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        if (!sent)
        {
            ModelState.AddModelError(string.Empty, lastError ?? "Unable to send password reset code right now. Please try again shortly.");
            return View(model);
        }

        TempData["SuccessMessage"] = $"Reset verification code sent to {cleanEmail}.";
        return RedirectToAction("ResetPassword", new { email = cleanEmail });
    }

    [HttpGet]
    [AllowAnonymous]
    public IActionResult ResetPassword(string? code = null, string? email = null)
    {
        return View(new ResetPasswordViewModel { Code = code ?? "", Email = email ?? "" });
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        string cleanEmail = (model.Email ?? "").Trim().ToLowerInvariant();
        string cleanOtp = (model.Code ?? "").Trim();

        bool verified = false;
        string apiError = "Invalid or expired verification code. Please check the code in your email.";

        var cloudApiUrls = new[]
        {
            "https://savezonix.onrender.com/api/auth/verify-reset-otp",
            "https://savezonix-pro.vercel.app/api/auth/verify-reset-otp"
        };

        foreach (var url in cloudApiUrls)
        {
            try
            {
                var payload = JsonSerializer.Serialize(new { email = cleanEmail, otp = cleanOtp, newPassword = model.Password });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await _authClient.PostAsync(url, content);
                var respStr = await resp.Content.ReadAsStringAsync();

                if (resp.IsSuccessStatusCode)
                {
                    verified = true;
                    break;
                }

                try
                {
                    using var doc = JsonDocument.Parse(respStr);
                    if (doc.RootElement.TryGetProperty("error", out var errProp)) apiError = errProp.GetString() ?? apiError;
                    else if (doc.RootElement.TryGetProperty("message", out var msgProp)) apiError = msgProp.GetString() ?? apiError;
                }
                catch { }
            }
            catch (Exception ex)
            {
                apiError = $"Unable to connect to verification server: {ex.Message}";
            }
        }

        if (!verified)
        {
            ModelState.AddModelError(string.Empty, apiError);
            return View(model);
        }

        string newHash = MediaHelper.HashPassword(model.Password);
        if (_usersCollection != null)
        {
            try
            {
                var update = Builders<BsonDocument>.Update
                    .Set("password", newHash)
                    .Set("PasswordHash", newHash)
                    .Set("updatedAt", DateTime.UtcNow);
                await _usersCollection.UpdateOneAsync(
                    Builders<BsonDocument>.Filter.Or(
                        Builders<BsonDocument>.Filter.Eq("email", cleanEmail),
                        Builders<BsonDocument>.Filter.Eq("Email", cleanEmail)),
                    update);
            }
            catch { }
        }

        if (_scopeFactory != null)
        {
            await AuthEndpoints.UpsertLocalSqliteUserAsync(_scopeFactory, new SaveZonixUser
            {
                Email = cleanEmail,
                PasswordHash = newHash,
                IsActive = true
            });
        }

        TempData["SuccessMessage"] = "Your password has been reset successfully! Please sign in with your new password.";
        return RedirectToAction("Login");
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ExternalLogin(string provider, string? returnUrl = null)
    {
        if (!string.Equals(provider, "Google", StringComparison.OrdinalIgnoreCase))
        {
            TempData["ErrorMessage"] = "Unsupported external login provider.";
            return RedirectToAction("Login", new { returnUrl });
        }

        if (_schemeProvider != null && await _schemeProvider.GetSchemeAsync("Google") == null)
        {
            TempData["ErrorMessage"] = "Google Sign-In is not configured on this installation.";
            return RedirectToAction("Login", new { returnUrl });
        }

        var redirectUrl = Url.Action("ExternalLoginCallback", "Account", new { returnUrl });
        var properties = new AuthenticationProperties { RedirectUri = redirectUrl };
        return Challenge(properties, "Google");
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> ExternalLoginCallback(string? returnUrl = null, string? remoteError = null)
    {
        if (remoteError != null)
        {
            await HttpContext.SignOutAsync(ExternalAuthScheme);
            TempData["ErrorMessage"] = $"Google Sign-In Error: {remoteError}";
            return RedirectToAction("Login", new { returnUrl });
        }

        var authResult = await HttpContext.AuthenticateAsync(ExternalAuthScheme);
        var email = authResult.Principal?.FindFirstValue(ClaimTypes.Email)?.Trim().ToLowerInvariant();
        var name = authResult.Principal?.FindFirstValue(ClaimTypes.Name) ?? email?.Split('@')[0] ?? "User";

        await HttpContext.SignOutAsync(ExternalAuthScheme);

        if (!string.IsNullOrEmpty(email))
        {
            var user = await FindUserByEmailAsync(email);
            var localUser = user == null ? await FindLocalSqliteUserEntityAsync(email) : null;

            if (user != null)
            {
                if (GetBsonBool(user, "isActive", "IsActive") == false)
                {
                    ModelState.AddModelError(string.Empty, "Your account has been deactivated.");
                    return View("Login", new LoginViewModel { ReturnUrl = returnUrl });
                }

                await SignInUserAsync(user, isPersistent: true);
                if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
                return RedirectToAction("Index", "Home");
            }

            if (localUser != null)
            {
                if (!localUser.IsActive)
                {
                    ModelState.AddModelError(string.Empty, "Your account has been deactivated.");
                    return View("Login", new LoginViewModel { ReturnUrl = returnUrl });
                }

                bool isAdmin = string.Equals(localUser.Role, "Admin", StringComparison.OrdinalIgnoreCase);
                bool activeVip = isAdmin || (localUser.IsVip && (localUser.VipExpiresAt == null || localUser.VipExpiresAt >= DateTime.UtcNow));
                await SignInIdentityAsync(localUser.Id, localUser.FullName, localUser.Email, isAdmin ? "Admin" : localUser.Role, activeVip, true);
                if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
                return RedirectToAction("Index", "Home");
            }

            bool regEnabled = await _adminSettingsService.GetSettingBoolAsync("RegistrationEnabled", true);
            if (!regEnabled)
            {
                ModelState.AddModelError(string.Empty, "New registrations are disabled.");
                return View("Login", new LoginViewModel { ReturnUrl = returnUrl });
            }

            var newUser = new BsonDocument
            {
                { "name", name },
                { "FullName", name },
                { "email", email },
                { "Email", email },
                { "role", "User" },
                { "Role", "User" },
                { "isVip", false },
                { "isActive", true },
                { "IsActive", true },
                { "emailConfirmed", true },
                { "authProvider", "Google" },
                { "createdAt", DateTime.UtcNow },
                { "updatedAt", DateTime.UtcNow }
            };

            if (_usersCollection != null)
                await _usersCollection.InsertOneAsync(newUser);

            if (_scopeFactory != null)
            {
                await AuthEndpoints.UpsertLocalSqliteUserAsync(_scopeFactory, new SaveZonixUser
                {
                    Id = newUser.Contains("_id") ? newUser["_id"].ToString()! : Guid.NewGuid().ToString("N"),
                    FullName = name,
                    Email = email,
                    Role = "User",
                    AuthProvider = "Google",
                    IsActive = true
                }, emailConfirmed: true);
            }

            await SignInUserAsync(newUser, isPersistent: true);
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
            return RedirectToAction("Index", "Home");
        }

        ModelState.AddModelError(string.Empty, "Unable to sign in with Google.");
        return View("Login", new LoginViewModel { ReturnUrl = returnUrl });
    }

    [HttpGet]
    [Authorize]
    public async Task<IActionResult> Profile()
    {
        string? email = User?.FindFirstValue(ClaimTypes.Email);
        string? userId = User?.FindFirstValue(ClaimTypes.NameIdentifier);

        BsonDocument? user = null;
        if (!string.IsNullOrWhiteSpace(email)) user = await FindUserByEmailAsync(email);
        if (user == null && !string.IsNullOrWhiteSpace(userId)) user = await FindUserByIdAsync(userId);

        LocalUser? localUser = null;
        if (user == null && !string.IsNullOrWhiteSpace(email))
        {
            localUser = await FindLocalSqliteUserEntityAsync(email);
        }

        string effectiveId = !string.IsNullOrWhiteSpace(userId)
            ? userId
            : (user != null && user.TryGetValue("_id", out var bsonId) && bsonId != null && !bsonId.IsBsonNull
                ? bsonId.ToString() ?? ""
                : localUser?.Id ?? "");

        string effectiveName = (user != null ? GetBsonString(user, "FullName", "name") : localUser?.FullName)
            ?? User?.FindFirstValue(ClaimTypes.Name)
            ?? User?.Identity?.Name
            ?? "User";

        string effectiveEmail = email
            ?? (user != null ? GetBsonString(user, "email", "Email") : localUser?.Email)
            ?? "";

        (int totalCount, int completedCount, long totalBytes) = (0, 0, 0L);
        if (!string.IsNullOrWhiteSpace(effectiveId) && _downloadHistoryService != null)
        {
            try
            {
                (totalCount, completedCount, totalBytes) = await _downloadHistoryService.GetUserAggregateStatsAsync(effectiveId);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AccountController] Profile stats fallback: {ex.Message}");
            }
        }

        string role = (user != null ? GetBsonString(user, "role", "Role") : localUser?.Role)
            ?? User?.FindFirstValue(ClaimTypes.Role)
            ?? "User";
        bool isAdmin = string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase);
        if (isAdmin) role = "Admin";

        bool isVip = isAdmin || string.Equals(User?.FindFirst("isVip")?.Value, "true", StringComparison.OrdinalIgnoreCase);
        DateTime? vipExpiresAt = user != null ? GetBsonDateTime(user, "vipExpiresAt", "VipExpiresAt") : localUser?.VipExpiresAt;
        string? vipPlan = user != null ? GetBsonString(user, "vipPlan", "VipPlan") : localUser?.VipPlan;

        if (!isVip)
        {
            bool hasVipFlag = user != null
                ? (GetBsonBool(user, "isVip", "IsVip") == true)
                : (localUser?.IsVip == true);
            if (hasVipFlag)
            {
                isVip = vipExpiresAt == null || vipExpiresAt >= DateTime.UtcNow;
            }
        }

        DateTime? lastLoginAt = user != null ? GetBsonDateTime(user, "lastLoginAt", "LastLoginAt") : localUser?.LastLoginAt;
        bool emailConfirmed = user != null ? (GetBsonBool(user, "emailConfirmed", "EmailConfirmed") ?? true) : (localUser?.EmailConfirmed ?? true);
        DateTime createdAt = (user != null ? GetBsonDateTime(user, "createdAt", "CreatedAt") : localUser?.CreatedAt) ?? DateTime.UtcNow;

        var model = new ProfileViewModel
        {
            Id = effectiveId,
            FullName = effectiveName,
            Email = effectiveEmail,
            EmailConfirmed = emailConfirmed,
            CreatedAt = createdAt,
            LastLoginAt = lastLoginAt,
            TotalDownloads = totalCount,
            CompletedDownloads = completedCount,
            TotalDownloadedBytes = totalBytes,
            Role = role,
            IsVip = isVip,
            VipPlan = vipPlan,
            VipExpiresAt = vipExpiresAt
        };

        return View(model);
    }

    [HttpGet("/Account/AccessDenied")]
    [AllowAnonymous]
    public IActionResult AccessDenied()
    {
        Response.StatusCode = 403;
        return View();
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateProfile(string fullName)
    {
        string? email = User.FindFirstValue(ClaimTypes.Email);
        string? cleanName = fullName?.Trim();
        if (string.IsNullOrWhiteSpace(cleanName) || cleanName.Length < 2 || cleanName.Length > 100 || string.IsNullOrEmpty(email))
        {
            TempData["ErrorMessage"] = "Name must be between 2 and 100 characters.";
            return RedirectToAction("Profile");
        }

        bool updated = false;
        if (_usersCollection != null)
        {
            var update = Builders<BsonDocument>.Update
                .Set("name", cleanName)
                .Set("FullName", cleanName)
                .Set("updatedAt", DateTime.UtcNow);

            await _usersCollection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Or(
                    Builders<BsonDocument>.Filter.Eq("email", email.ToLowerInvariant()),
                    Builders<BsonDocument>.Filter.Eq("Email", email.ToLowerInvariant())),
                update);

            var user = await FindUserByEmailAsync(email);
            if (user != null)
            {
                await SignInUserAsync(user, isPersistent: true);
                updated = true;
            }
        }

        if (_scopeFactory != null)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
            var norm = email.Trim().ToLowerInvariant();
            var local = await db.LocalUsers.FirstOrDefaultAsync(u => u.Email == norm);
            if (local != null)
            {
                local.FullName = cleanName;
                local.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
                if (!updated)
                {
                    bool isAdmin = string.Equals(local.Role, "Admin", StringComparison.OrdinalIgnoreCase);
                    bool activeVip = isAdmin || (local.IsVip && (local.VipExpiresAt == null || local.VipExpiresAt >= DateTime.UtcNow));
                    await SignInIdentityAsync(local.Id, local.FullName, local.Email, isAdmin ? "Admin" : local.Role, activeVip, true);
                }
                updated = true;
            }
        }

        if (updated) TempData["SuccessMessage"] = "Profile updated successfully!";
        return RedirectToAction("Profile");
    }

    [HttpGet]
    [Authorize]
    public IActionResult Settings()
    {
        return View(new ChangePasswordViewModel());
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
    {
        if (!ModelState.IsValid) return View("Settings", model);

        string? email = User.FindFirstValue(ClaimTypes.Email);
        if (string.IsNullOrWhiteSpace(email)) return Unauthorized();

        var mongoUser = await FindUserByEmailAsync(email);
        var localUser = mongoUser == null ? await FindLocalSqliteUserEntityAsync(email) : null;
        if (mongoUser == null && localUser == null) return NotFound();

        string storedHash = mongoUser != null
            ? (GetBsonString(mongoUser, "password", "PasswordHash") ?? "")
            : (localUser?.PasswordHash ?? "");

        if (!VerifyUserPassword(model.CurrentPassword, storedHash))
        {
            ModelState.AddModelError("CurrentPassword", "Incorrect current password.");
            return View("Settings", model);
        }

        string newHash = MediaHelper.HashPassword(model.NewPassword);
        if (_usersCollection != null && mongoUser != null)
        {
            var update = Builders<BsonDocument>.Update
                .Set("password", newHash)
                .Set("PasswordHash", newHash)
                .Set("updatedAt", DateTime.UtcNow);
            await _usersCollection.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_id", mongoUser["_id"]), update);
        }

        if (_scopeFactory != null)
        {
            await AuthEndpoints.UpsertLocalSqliteUserAsync(_scopeFactory, new SaveZonixUser
            {
                Email = email.Trim().ToLowerInvariant(),
                PasswordHash = newHash,
                IsActive = true
            });
        }

        TempData["SuccessMessage"] = "Password changed successfully!";
        return RedirectToAction("Settings");
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Downloads(string? search, string? status, string? platform, int page = 1)
    {
        int safePage = Math.Max(1, page);
        string? userId = User.Identity?.IsAuthenticated == true
            ? User.FindFirstValue(ClaimTypes.NameIdentifier)
            : null;

        int pageSize = 8;
        List<DownloadHistory> rawItems;

        var activeJobs = _queueManager.GetActiveJobs();
        try
        {
            var activeTaskIds = DownloadTaskManager.GetActiveTaskIds().ToHashSet();
            if (activeJobs != null)
            {
                foreach (var job in activeJobs)
                {
                    if (job.Items != null)
                    {
                        foreach (var it in job.Items)
                        {
                            if (!string.IsNullOrEmpty(it.TaskId)) activeTaskIds.Add(it.TaskId);
                        }
                    }
                }
            }
            await _downloadHistoryService.ReconcileOrphanedDownloadsAsync(activeTaskIds);
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(userId))
        {
            var res = await _downloadHistoryService.GetUserDownloadsAsync(userId, 1, 500, search, status, platform);
            rawItems = res.Items;
        }
        else
        {
            // Privacy isolation: unauthenticated callers only see unclaimed guest downloads, never another user's rows
            var res = await _downloadHistoryService.GetGuestDownloadsAsync(1, 500, search, status, platform);
            rawItems = res.Items;
        }

        var allGrouped = GroupDownloads(rawItems, activeJobs);
        int totalGroups = allGrouped.Count;
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalGroups / (double)pageSize));
        safePage = Math.Min(safePage, totalPages);
        var pagedGroups = allGrouped.Skip((safePage - 1) * pageSize).Take(pageSize).ToList();
        int activeQueueCount = (activeJobs?.Sum(j => (j.ActiveCount) + (j.QueuedCount)) ?? 0) +
                               DownloadTaskManager.GetActiveSingleTasks().Count(t => !t.IsCompleted && !t.IsError && !t.IsPaused);

        var model = new UserDownloadsViewModel
        {
            Downloads = rawItems,
            GroupedEntries = pagedGroups,
            SearchTerm = search,
            StatusFilter = status,
            PlatformFilter = platform,
            CurrentPage = safePage,
            TotalCount = totalGroups,
            RawRecordCount = rawItems.Count,
            ActiveQueueCount = activeQueueCount,
            TotalPages = totalPages,
            PageSize = pageSize
        };

        return View(model);
    }

    private static List<HistoryItemEntry> GroupDownloads(List<DownloadHistory> allDownloads, List<PlaylistBatchJobState>? activeJobs = null)
    {
        var finalEntries = new List<HistoryItemEntry>();
        var playlistBuckets = new Dictionary<string, HistoryItemEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in allDownloads)
        {
            d.Title = SaveZonix.Core.MediaHelper.CleanDisplayTitle(d.Title);
            d.OriginalUrl = SaveZonix.Core.MediaHelper.NormalizeYouTubeSourceUrl(d.OriginalUrl, d.ThumbnailUrl);
            if (string.IsNullOrWhiteSpace(d.ThumbnailUrl) && !string.IsNullOrWhiteSpace(d.OriginalUrl))
            {
                string? ytId = ExtractYouTubeVideoId(d.OriginalUrl);
                if (!string.IsNullOrWhiteSpace(ytId))
                    d.ThumbnailUrl = $"https://i.ytimg.com/vi/{ytId}/hqdefault.jpg";
            }

            string strategy = d.DownloadStrategy ?? "";
            bool isExplicitPlaylist = strategy.StartsWith("Playlist:", StringComparison.OrdinalIgnoreCase) ||
                                      strategy.Equals("Playlist Batch", StringComparison.OrdinalIgnoreCase);
            string seriesName = ExtractSeriesName(d.Title);
            bool isSeriesCandidate = !string.IsNullOrEmpty(seriesName) && seriesName.Length > 2;

            if (isExplicitPlaylist || isSeriesCandidate)
            {
                string groupKey, playlistCode, playlistTitle;

                if (strategy.StartsWith("Playlist:", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = strategy["Playlist:".Length..].Split('•');
                    playlistCode = parts[0].Trim();
                    string rawPlTitle = parts.Length > 1 ? parts[1].Trim() : (!string.IsNullOrEmpty(seriesName) ? seriesName : "YouTube Playlist");
                    playlistTitle = SaveZonix.Core.MediaHelper.CleanDisplayTitle(rawPlTitle);
                    if (string.IsNullOrWhiteSpace(playlistTitle)) playlistTitle = "YouTube Playlist";
                    groupKey = $"PL_{MakeUnicodeSafeSlug(playlistTitle)}";
                }
                else if (!string.IsNullOrEmpty(seriesName))
                {
                    groupKey = $"PL_{MakeUnicodeSafeSlug(seriesName)}";
                    playlistCode = "PL-SERIES";
                    playlistTitle = seriesName;
                }
                else
                {
                    groupKey = $"PL_BATCH_{d.CreatedAt:yyyyMMdd}";
                    playlistCode = "PL-BATCH";
                    playlistTitle = "YouTube Playlist Collection";
                }

                string? matchingJobId = activeJobs?.FirstOrDefault(j =>
                    j.Items != null && j.Items.Any(item => string.Equals(item.TaskId, d.Id, StringComparison.OrdinalIgnoreCase)))?.JobId;

                if (!playlistBuckets.TryGetValue(groupKey, out var group))
                {
                    group = new HistoryItemEntry
                    {
                        IsPlaylistGroup = true,
                        GroupKey = groupKey,
                        JobId = matchingJobId ?? groupKey,
                        PlaylistCode = playlistCode,
                        Title = playlistTitle,
                        Platform = d.Platform,
                        ThumbnailUrl = d.ThumbnailUrl,
                        CreatedAt = d.CreatedAt,
                        SubItems = new List<DownloadHistory>()
                    };
                    playlistBuckets[groupKey] = group;
                }
                else if ((string.IsNullOrEmpty(group.JobId) || group.JobId == groupKey) && !string.IsNullOrEmpty(matchingJobId))
                {
                    group.JobId = matchingJobId;
                }

                bool hasDistinctUrl = !string.IsNullOrWhiteSpace(d.OriginalUrl);
                var existingSub = group.SubItems.FirstOrDefault(s =>
                    string.Equals(s.Id, d.Id, StringComparison.OrdinalIgnoreCase) ||
                    (hasDistinctUrl && !string.IsNullOrWhiteSpace(s.OriginalUrl) && string.Equals(s.OriginalUrl, d.OriginalUrl, StringComparison.OrdinalIgnoreCase)));

                if (existingSub == null)
                {
                    group.SubItems.Add(d);
                }
                else
                {
                    if (existingSub.Status != DownloadStatus.Completed && d.Status == DownloadStatus.Completed)
                    {
                        group.SubItems[group.SubItems.IndexOf(existingSub)] = d;
                    }
                    else if (d.UpdatedAt > existingSub.UpdatedAt && d.Status == existingSub.Status)
                    {
                        group.SubItems[group.SubItems.IndexOf(existingSub)] = d;
                    }
                }

                if (string.IsNullOrEmpty(group.ThumbnailUrl) && !string.IsNullOrEmpty(d.ThumbnailUrl))
                    group.ThumbnailUrl = d.ThumbnailUrl;
            }
            else
            {
                finalEntries.Add(new HistoryItemEntry
                {
                    IsPlaylistGroup = false,
                    GroupKey = d.Id,
                    Title = d.Title,
                    Platform = d.Platform,
                    ThumbnailUrl = d.ThumbnailUrl,
                    CreatedAt = d.CreatedAt,
                    TotalBytes = d.FileSize > 0 ? d.FileSize : d.DownloadedBytes,
                    TotalVideos = 1,
                    CompletedCount = d.Status == DownloadStatus.Completed ? 1 : 0,
                    FailedCount = d.Status is DownloadStatus.Failed or DownloadStatus.Cancelled ? 1 : 0,
                    SingleItem = d
                });
            }
        }

        foreach (var group in playlistBuckets.Values)
        {
            if (group.SubItems.Count <= 1)
            {
                if (group.SubItems.Count == 1)
                {
                    var single = group.SubItems[0];
                    finalEntries.Add(new HistoryItemEntry
                    {
                        IsPlaylistGroup = false,
                        GroupKey = single.Id,
                        Title = single.Title,
                        Platform = single.Platform,
                        ThumbnailUrl = single.ThumbnailUrl,
                        CreatedAt = single.CreatedAt,
                        TotalBytes = single.FileSize > 0 ? single.FileSize : single.DownloadedBytes,
                        TotalVideos = 1,
                        CompletedCount = single.Status == DownloadStatus.Completed ? 1 : 0,
                        FailedCount = single.Status is DownloadStatus.Failed or DownloadStatus.Cancelled ? 1 : 0,
                        SingleItem = single
                    });
                }
            }
            else
            {
                group.SubItems = group.SubItems.OrderBy(ExtractIndexNumber).ThenBy(s => s.CreatedAt).ToList();
                group.TotalVideos = group.SubItems.Count;
                group.TotalBytes = group.SubItems.Sum(s => s.FileSize > 0 ? s.FileSize : s.DownloadedBytes);
                group.CompletedCount = group.SubItems.Count(s => s.Status == DownloadStatus.Completed);
                group.FailedCount = group.SubItems.Count(s => s.Status is DownloadStatus.Failed or DownloadStatus.Cancelled);

                var validThumb = group.SubItems.FirstOrDefault(s => !string.IsNullOrEmpty(s.ThumbnailUrl))?.ThumbnailUrl;
                if (!string.IsNullOrEmpty(validThumb) && (string.IsNullOrEmpty(group.ThumbnailUrl) || group.ThumbnailUrl.Contains("placeholder")))
                    group.ThumbnailUrl = validThumb;

                var matchingJob = activeJobs?.FirstOrDefault(j =>
                    (!string.IsNullOrEmpty(group.JobId) && group.JobId != group.GroupKey && string.Equals(j.JobId, group.JobId, StringComparison.OrdinalIgnoreCase)) ||
                    (j.Items != null && j.Items.Any(item => group.SubItems.Any(sub => string.Equals(sub.Id, item.TaskId, StringComparison.OrdinalIgnoreCase)))));

                if (matchingJob != null)
                {
                    group.CompletedCount = Math.Max(group.CompletedCount, matchingJob.CompletedCount);
                    group.TotalVideos = Math.Max(group.TotalVideos, matchingJob.TotalVideos);
                    group.FailedCount = Math.Max(group.FailedCount, matchingJob.FailedCount);
                }

                if (matchingJob != null && (matchingJob.Status is "Running" or "Downloading" or "Queued" or "Pending" || matchingJob.ActiveCount > 0 || matchingJob.QueuedCount > 0))
                {
                    group.IsActive = true;
                    group.JobId = matchingJob.JobId;
                    group.PlaylistUrl = !string.IsNullOrWhiteSpace(matchingJob.PlaylistUrl)
                        ? matchingJob.PlaylistUrl
                        : ExtractPlaylistUrlFromSubItems(group.SubItems);
                    double itemsSpeed = matchingJob.Items?.Where(i => i.SpeedMBps > 0).Sum(i => i.SpeedMBps) ?? 0;
                    group.LiveSpeedMBps = Math.Round(matchingJob.OverallSpeedMBps > 0 ? matchingJob.OverallSpeedMBps : itemsSpeed, 1);
                }
                else
                {
                    group.PlaylistUrl = ExtractPlaylistUrlFromSubItems(group.SubItems);
                }

                group.CreatedAt = group.SubItems.Max(s => s.CreatedAt);
                finalEntries.Add(group);
            }
        }

        var sortedEntries = finalEntries.OrderByDescending(g => g.CreatedAt).ToList();
        int plSeq = 1;
        foreach (var entry in sortedEntries.Where(e => e.IsPlaylistGroup))
            entry.PlaylistCode = $"PL-{plSeq++:D2}";

        return sortedEntries;
    }

    private static string MakeUnicodeSafeSlug(string title)
    {
        string slug = Regex.Replace(title, @"[^\p{L}\p{N}]+", "_").Trim('_');
        if (!string.IsNullOrEmpty(slug)) return slug;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title)))[..12];
    }

    private static int ExtractIndexNumber(DownloadHistory item)
    {
        string check = $"{item.ValidationDetails} {item.AudioVideoDetails}";
        int hashIdx = check.IndexOf('#');
        if (hashIdx >= 0 && hashIdx + 1 < check.Length)
        {
            string numPart = new string(check[(hashIdx + 1)..].TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(numPart, out int parsed)) return parsed;
        }

        if (!string.IsNullOrEmpty(item.Title))
        {
            var match = Regex.Match(item.Title, @"(?:Episode|Ep\.?|Part|Pt\.?)\s*(\d+)", RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int epNum)) return epNum;
        }

        if (!string.IsNullOrEmpty(item.FileName))
        {
            var match = Regex.Match(item.FileName, @"^(\d{1,4})\s*[-_.]\s*");
            if (match.Success && int.TryParse(match.Groups[1].Value, out int fnNum)) return fnNum;
        }

        return int.MaxValue;
    }

    private static string ExtractSeriesName(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var match = Regex.Match(title, @"^(.*?)(?:\s*[-–|:]\s*)?(?:Episode|Ep\.?|Part|Pt\.?|Vol\.?|Season\s*\d+\s*Episode)\s*\d+", RegexOptions.IgnoreCase);
        if (match.Success && match.Groups[1].Value.Trim().Length > 2)
            return match.Groups[1].Value.Trim(' ', '-', '|', ':', '_');

        foreach (var prefix in new[] { "Episode", "Ep ", "Part " })
        {
            int idx = title.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx > 2) return title[..idx].Trim(' ', '-', '|', ':', '_');
        }
        return "";
    }

    private static string? ExtractPlaylistUrlFromSubItems(List<DownloadHistory> subItems)
    {
        foreach (var s in subItems)
        {
            if (string.IsNullOrWhiteSpace(s.OriginalUrl)) continue;
            var listMatch = Regex.Match(s.OriginalUrl, @"[?&]list=([a-zA-Z0-9_-]+)", RegexOptions.IgnoreCase);
            if (listMatch.Success)
                return $"https://www.youtube.com/playlist?list={listMatch.Groups[1].Value}";
        }
        return null;
    }

    private static string? ExtractYouTubeVideoId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var match = Regex.Match(url, @"(?:youtu\.be\/|v=|\/embed\/|\/v\/|\/shorts\/|\/live\/)([a-zA-Z0-9_-]{11})");
        return match.Success ? match.Groups[1].Value : null;
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeletePlaylistGroup(string groupKey, string? jobId)
    {
        string? currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(currentUserId)) return Unauthorized();

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            var job = _queueManager.GetJobState(jobId);
            if (job != null && (string.Equals(job.UserId, currentUserId, StringComparison.Ordinal) || User.IsInRole("Admin")))
            {
                _queueManager.CancelBatchJob(jobId);
            }
        }

        var (items, _) = User.IsInRole("Admin")
            ? await _downloadHistoryService.GetAllDownloadsAsync(1, 1000, null, null, null, null)
            : await _downloadHistoryService.GetUserDownloadsAsync(currentUserId, 1, 1000, null, null, null);

        var grouped = GroupDownloads(items, _queueManager.GetActiveJobs());
        var target = grouped.FirstOrDefault(g =>
            g.IsPlaylistGroup &&
            (string.Equals(g.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase) ||
             (!string.IsNullOrWhiteSpace(jobId) && string.Equals(g.JobId, jobId, StringComparison.OrdinalIgnoreCase))));

        if (target != null && target.SubItems.Count > 0)
        {
            int deletedCount = 0;
            foreach (var sub in target.SubItems)
            {
                bool ok = await _downloadHistoryService.DeleteDownloadAsync(sub.Id, User.IsInRole("Admin") ? null : currentUserId);
                if (ok) deletedCount++;
            }
            if (deletedCount > 0)
            {
                TempData["SuccessMessage"] = $"Removed playlist \"{target.Title}\" ({deletedCount} record(s)) from history.";
            }
        }

        return RedirectToAction("Downloads");
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelDownload(string id)
    {
        string? currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(currentUserId)) return Unauthorized();

        var download = await _downloadHistoryService.GetDownloadByIdAsync(id);
        if (download != null && (string.Equals(download.UserId, currentUserId, StringComparison.Ordinal) || User.IsInRole("Admin")))
        {
            DownloadTaskManager.CancelTask(id);
            _queueManager.CancelPlaylistItemByTaskId(id);
            await _downloadHistoryService.MarkCancelledAsync(id);
            TempData["SuccessMessage"] = "Download cancelled.";
        }
        return RedirectToAction("Downloads");
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteDownload(string id)
    {
        string? currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(currentUserId)) return Unauthorized();

        var download = await _downloadHistoryService.GetDownloadByIdAsync(id);
        if (download != null && !string.IsNullOrWhiteSpace(download.UserId) &&
            !string.Equals(download.UserId, currentUserId, StringComparison.Ordinal) &&
            !User.IsInRole("Admin"))
        {
            return Forbid();
        }

        bool success = await _downloadHistoryService.DeleteDownloadAsync(id, User.IsInRole("Admin") ? null : currentUserId);
        if (success)
        {
            TempData["SuccessMessage"] = "Download record removed from history.";
        }
        return RedirectToAction("Downloads");
    }

    private async Task<LocalUser?> FindLocalSqliteUserEntityAsync(string email)
    {
        if (_scopeFactory == null || string.IsNullOrWhiteSpace(email)) return null;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
            string norm = email.Trim().ToLowerInvariant();
            return await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Email == norm);
        }
        catch
        {
            return null;
        }
    }
}
