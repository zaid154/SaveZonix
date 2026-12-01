using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using SaveZonix.Core;
using SaveZonix.Models;
using SaveZonix.Services;
using StreamHelper.Data;
using StreamHelper.Services;
using StreamHelper.ViewModels;

namespace StreamHelper.Controllers;

public class AccountController : Controller
{
    private readonly IMongoCollection<BsonDocument>? _usersCollection;
    private readonly IEmailService _emailService;
    private readonly IDownloadHistoryService _downloadHistoryService;
    private readonly IAdminSettingsService _adminSettingsService;
    private readonly IDownloadAnalyticsService _analyticsService;
    private readonly IPlaylistQueueManager _queueManager;

    public AccountController(
        IMongoDatabase? mongoDb = null,
        IEmailService emailService = null!,
        IDownloadHistoryService downloadHistoryService = null!,
        IAdminSettingsService adminSettingsService = null!,
        IDownloadAnalyticsService analyticsService = null!,
        IPlaylistQueueManager queueManager = null!)
    {
        _usersCollection = mongoDb?.GetCollection<BsonDocument>("users");
        _emailService = emailService;
        _downloadHistoryService = downloadHistoryService;
        _adminSettingsService = adminSettingsService;
        _analyticsService = analyticsService;
        _queueManager = queueManager;
    }

    private static bool VerifyUserPassword(string password, string storedHash)
    {
        if (string.IsNullOrEmpty(storedHash)) return false;

        if (storedHash.StartsWith("$2a$") || storedHash.StartsWith("$2b$") || storedHash.StartsWith("$2y$"))
        {
            try
            {
                return BCrypt.Net.BCrypt.Verify(password, storedHash);
            }
            catch
            {
                return false;
            }
        }

        // Fallback SHA-256
        try
        {
            using var sha256 = System.Security.Cryptography.SHA256.Create();
            var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(password + "SaveZonix_Salt_2026"));
            var hash = Convert.ToBase64String(bytes);
            if (hash == storedHash) return true;
        }
        catch { }

        return password == storedHash;
    }

    private async Task<BsonDocument?> FindUserByEmailAsync(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || _usersCollection == null) return null;
        var normalized = email.Trim().ToLowerInvariant();
        var filter = Builders<BsonDocument>.Filter.Or(
            Builders<BsonDocument>.Filter.Eq("email", normalized),
            Builders<BsonDocument>.Filter.Eq("Email", normalized)
        );
        return await _usersCollection.Find(filter).FirstOrDefaultAsync();
    }

    private async Task<BsonDocument?> FindUserByIdAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || _usersCollection == null) return null;
        var fb = Builders<BsonDocument>.Filter;
        FilterDefinition<BsonDocument> filter;
        if (ObjectId.TryParse(id, out var oid))
        {
            filter = fb.Or(fb.Eq("_id", oid), fb.Eq("_id", id), fb.Eq("id", id), fb.Eq("Id", id));
        }
        else
        {
            filter = fb.Or(fb.Eq("_id", id), fb.Eq("id", id), fb.Eq("Id", id));
        }
        return await _usersCollection.Find(filter).FirstOrDefaultAsync();
    }

    private async Task SignInUserAsync(BsonDocument userDoc, bool isPersistent)
    {
        string id = userDoc.Contains("_id") ? userDoc["_id"].ToString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
        string fullName = userDoc.Contains("FullName") && !userDoc["FullName"].IsBsonNull ? userDoc["FullName"].AsString :
                         (userDoc.Contains("name") && !userDoc["name"].IsBsonNull ? userDoc["name"].AsString : "User");
        string email = userDoc.Contains("email") && !userDoc["email"].IsBsonNull ? userDoc["email"].AsString :
                      (userDoc.Contains("Email") && !userDoc["Email"].IsBsonNull ? userDoc["Email"].AsString : "");
        string role = userDoc.Contains("role") && !userDoc["role"].IsBsonNull ? userDoc["role"].AsString :
                     (userDoc.Contains("Role") && !userDoc["Role"].IsBsonNull ? userDoc["Role"].AsString : "User");
        bool isAdmin = string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(email, "zaidm1323@gmail.com", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(email, "trendykart.app@gmail.com", StringComparison.OrdinalIgnoreCase);
        if (isAdmin) role = "Admin";

        bool isVip = isAdmin;
        if (!isVip)
        {
            bool hasVipFlag = (userDoc.Contains("isVip") && !userDoc["isVip"].IsBsonNull && userDoc["isVip"].ToBoolean()) ||
                              (userDoc.Contains("IsVip") && !userDoc["IsVip"].IsBsonNull && userDoc["IsVip"].ToBoolean());
            if (hasVipFlag)
            {
                if (userDoc.Contains("vipExpiresAt") && !userDoc["vipExpiresAt"].IsBsonNull)
                {
                    isVip = userDoc["vipExpiresAt"].ToUniversalTime() >= DateTime.UtcNow;
                }
                else if (userDoc.Contains("VipExpiresAt") && !userDoc["VipExpiresAt"].IsBsonNull)
                {
                    isVip = userDoc["VipExpiresAt"].ToUniversalTime() >= DateTime.UtcNow;
                }
                else
                {
                    isVip = true; // Lifetime VIP
                }
            }
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, id),
            new(ClaimTypes.Name, fullName),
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

    private static readonly HttpClient _authClient = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };

    private async Task<(bool Success, string? ErrorMessage, BsonDocument? UserDoc)> TryCloudLoginAsync(string email, string password)
    {
        var cloudUrls = new[]
        {
            "https://savezonix-pro.vercel.app/api/auth/login",
            "https://savezonix.onrender.com/api/auth/login"
        };

        var payload = JsonSerializer.Serialize(new
        {
            email = email.Trim().ToLowerInvariant(),
            password = password
        });

        foreach (var url in cloudUrls)
        {
            try
            {
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var resp = await _authClient.PostAsync(url, content, cts.Token);
                var json = await resp.Content.ReadAsStringAsync(cts.Token);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (resp.IsSuccessStatusCode && root.TryGetProperty("success", out var s) && s.GetBoolean())
                {
                    if (root.TryGetProperty("user", out var u))
                    {
                        string id = u.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
                        string name = u.TryGetProperty("name", out var nProp) ? nProp.GetString() ?? "" : "";
                        string uEmail = u.TryGetProperty("email", out var eProp) ? eProp.GetString() ?? "" : email;
                        string role = u.TryGetProperty("role", out var rProp) ? rProp.GetString() ?? "User" : "User";
                        bool isVip = u.TryGetProperty("isVip", out var vProp) && vProp.GetBoolean();

                        var userDoc = new BsonDocument
                        {
                            { "_id", !string.IsNullOrEmpty(id) ? id : Guid.NewGuid().ToString("N") },
                            { "name", name },
                            { "FullName", name },
                            { "email", uEmail },
                            { "Email", uEmail },
                            { "role", role },
                            { "Role", role },
                            { "isVip", isVip },
                            { "isActive", true },
                            { "IsActive", true },
                            { "emailConfirmed", true }
                        };

                        // Cache user locally for offline access
                        try
                        {
                            await _analyticsService.CreateOrUpdateUserAsync(new SaveZonixUser
                            {
                                Id = id,
                                FullName = name,
                                Email = uEmail,
                                Role = role,
                                IsVip = isVip,
                                IsActive = true,
                                PasswordHash = MediaHelper.HashPassword(password)
                            });
                        }
                        catch { }

                        return (true, null, userDoc);
                    }
                }
                else if (resp.StatusCode == System.Net.HttpStatusCode.BadRequest || resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    string errMsg = "Invalid email or password.";
                    if (root.TryGetProperty("error", out var errProp))
                    {
                        errMsg = errProp.GetString() ?? errMsg;
                    }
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

        var user = await FindUserByEmailAsync(model.Email);
        if (user == null)
        {
            // Authenticate securely via Cloud API (Vercel / Render)
            var (cloudOk, cloudError, cloudUser) = await TryCloudLoginAsync(model.Email, model.Password);
            if (cloudOk && cloudUser != null)
            {
                await SignInUserAsync(cloudUser, model.RememberMe);
                if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                {
                    return Redirect(model.ReturnUrl);
                }
                return RedirectToAction("Index", "Home");
            }

            ModelState.AddModelError(string.Empty, cloudError ?? "Invalid email or password.");
            return View(model);
        }

        bool isActive = user.Contains("isActive") && !user["isActive"].IsBsonNull ? user["isActive"].ToBoolean() :
                       (user.Contains("IsActive") && !user["IsActive"].IsBsonNull ? user["IsActive"].ToBoolean() : true);
        if (!isActive)
        {
            ModelState.AddModelError(string.Empty, "Your account has been deactivated. Please contact support.");
            return View(model);
        }

        bool emailReq = await _adminSettingsService.GetSettingBoolAsync("EmailVerificationRequired", false);
        bool emailConfirmed = user.Contains("emailConfirmed") && !user["emailConfirmed"].IsBsonNull ? user["emailConfirmed"].ToBoolean() : true;
        if (emailReq && !emailConfirmed)
        {
            ModelState.AddModelError(string.Empty, "Please verify your email address before logging in. Check your inbox for the verification link.");
            return View(model);
        }

        string storedHash = user.Contains("password") && !user["password"].IsBsonNull ? user["password"].AsString :
                           (user.Contains("PasswordHash") && !user["PasswordHash"].IsBsonNull ? user["PasswordHash"].AsString : "");

        if (!VerifyUserPassword(model.Password, storedHash))
        {
            // Local check failed or hash updated on cloud: verify against Cloud API
            var (cloudOk, cloudError, cloudUser) = await TryCloudLoginAsync(model.Email, model.Password);
            if (cloudOk && cloudUser != null)
            {
                await SignInUserAsync(cloudUser, model.RememberMe);
                if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                {
                    return Redirect(model.ReturnUrl);
                }
                return RedirectToAction("Index", "Home");
            }

            ModelState.AddModelError(string.Empty, cloudError ?? "Invalid email or password.");
            return View(model);
        }

        // Update last login in MongoDB if connected
        if (_usersCollection != null)
        {
            try
            {
                var update = Builders<BsonDocument>.Update.Set("lastLoginAt", DateTime.UtcNow);
                await _usersCollection.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_id", user["_id"]), update);
            }
            catch { }
        }

        await SignInUserAsync(user, model.RememberMe);

        if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
        {
            return Redirect(model.ReturnUrl);
        }
        return RedirectToAction("Index", "Home");
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Register(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return RedirectToAction("Index", "Home");
        }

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

        var existingUser = await FindUserByEmailAsync(model.Email);
        if (existingUser != null)
        {
            ModelState.AddModelError("Email", "An account with this email address already exists.");
            return View(model);
        }

        string passwordHash = BCrypt.Net.BCrypt.HashPassword(model.Password);
        string normalizedEmail = model.Email.Trim().ToLowerInvariant();
        string name = model.FullName.Trim();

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
            { "emailConfirmed", true },
            { "createdAt", DateTime.UtcNow },
            { "updatedAt", DateTime.UtcNow }
        };

        if (_usersCollection != null)
        {
            await _usersCollection.InsertOneAsync(newUserDoc);
        }

        await _analyticsService.CreateOrUpdateUserAsync(new SaveZonixUser
        {
            Email = normalizedEmail,
            FullName = name,
            Role = "User",
            AuthProvider = "Local",
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });

        bool emailReq = await _adminSettingsService.GetSettingBoolAsync("EmailVerificationRequired", false);
        if (emailReq)
        {
            string confirmationLink = Url.Action("VerifyEmail", "Account", new { email = normalizedEmail }, Request.Scheme) ?? "";
            if (!string.IsNullOrEmpty(confirmationLink))
            {
                await _emailService.SendEmailConfirmationAsync(normalizedEmail, confirmationLink);
            }
            return RedirectToAction("VerifyEmailSent", new { email = normalizedEmail });
        }

        await SignInUserAsync(newUserDoc, isPersistent: true);

        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return Redirect(returnUrl);
        }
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
    public async Task<IActionResult> VerifyEmail(string email)
    {
        if (string.IsNullOrEmpty(email))
        {
            return View(new VerifyEmailViewModel { IsSuccess = false, Message = "Invalid email confirmation link." });
        }

        var user = await FindUserByEmailAsync(email);
        if (user == null)
        {
            return View(new VerifyEmailViewModel { IsSuccess = false, Message = "User account not found." });
        }

        if (_usersCollection != null)
        {
            var update = Builders<BsonDocument>.Update.Set("emailConfirmed", true);
            await _usersCollection.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_id", user["_id"]), update);
        }

        return View(new VerifyEmailViewModel { IsSuccess = true, Message = "Your email has been confirmed successfully! You can now access all features." });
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

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var cloudApiUrls = new[] { "https://savezonix.onrender.com/api/auth/send-reset-otp", "https://savezonix-pro.vercel.app/api/auth/send-reset-otp" };

            foreach (var url in cloudApiUrls)
            {
                try
                {
                    var payload = new { email = cleanEmail };
                    var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                    var resp = await client.PostAsync(url, content);
                    var respStr = await resp.Content.ReadAsStringAsync();

                    if (resp.IsSuccessStatusCode)
                    {
                        Console.WriteLine($"[ForgotPassword] Cloud OTP dispatched successfully to: {cleanEmail} via {url}");
                        break;
                    }
                    else
                    {
                        Console.WriteLine($"[ForgotPassword] Cloud dispatch note ({url}): {respStr}");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ForgotPassword] Error calling {url}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ForgotPassword] Request error: {ex.Message}");
        }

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

        // 1. Verify OTP with Cloud API (central verification)
        bool verified = false;
        string apiError = "Invalid or expired verification code. Please check the code in your email.";

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var cloudApiUrls = new[] { "https://savezonix.onrender.com/api/auth/verify-reset-otp", "https://savezonix-pro.vercel.app/api/auth/verify-reset-otp" };

            foreach (var url in cloudApiUrls)
            {
                try
                {
                    var payload = new { email = cleanEmail, otp = cleanOtp, newPassword = model.Password };
                    var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                    var resp = await client.PostAsync(url, content);
                    var respStr = await resp.Content.ReadAsStringAsync();

                    if (resp.IsSuccessStatusCode)
                    {
                        verified = true;
                        Console.WriteLine($"[ResetPassword] Verified and updated via Cloud API ({url}) for {cleanEmail}");
                        break;
                    }
                    else
                    {
                        try
                        {
                            using var doc = System.Text.Json.JsonDocument.Parse(respStr);
                            if (doc.RootElement.TryGetProperty("error", out var errProp))
                            {
                                apiError = errProp.GetString() ?? apiError;
                            }
                        }
                        catch { }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ResetPassword] Error reaching {url}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ResetPassword] Verification failed: {ex.Message}");
            apiError = "Unable to connect to verification server. Please check your internet connection.";
        }

        if (!verified)
        {
            ModelState.AddModelError(string.Empty, apiError);
            return View(model);
        }

        // 2. Also sync local MongoDB if directly connected
        try
        {
            if (_usersCollection != null)
            {
                string newHash = BCrypt.Net.BCrypt.HashPassword(model.Password);
                var update = Builders<BsonDocument>.Update
                    .Set("password", newHash)
                    .Set("PasswordHash", newHash)
                    .Set("updatedAt", DateTime.UtcNow);
                await _usersCollection.UpdateOneAsync(
                    Builders<BsonDocument>.Filter.Or(
                        Builders<BsonDocument>.Filter.Eq("email", cleanEmail),
                        Builders<BsonDocument>.Filter.Eq("Email", cleanEmail)
                    ),
                    update
                );
            }
        }
        catch { }

        TempData["SuccessMessage"] = "Your password has been reset successfully! Please sign in with your new password.";
        return RedirectToAction("Login");
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    public IActionResult ExternalLogin(string provider, string? returnUrl = null)
    {
        var redirectUrl = Url.Action("ExternalLoginCallback", "Account", new { returnUrl });
        var properties = new AuthenticationProperties { RedirectUri = redirectUrl };
        return Challenge(properties, provider);
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> ExternalLoginCallback(string? returnUrl = null, string? remoteError = null)
    {
        if (remoteError != null)
        {
            TempData["ErrorMessage"] = $"Google Sign-In Error: {remoteError}";
            return RedirectToAction("Login", new { returnUrl });
        }

        var authResult = await HttpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        var email = authResult.Principal?.FindFirstValue(ClaimTypes.Email) ?? User.FindFirstValue(ClaimTypes.Email);
        var name = authResult.Principal?.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.Name) ?? email?.Split('@')[0] ?? "User";

        if (!string.IsNullOrEmpty(email))
        {
            var user = await FindUserByEmailAsync(email);
            if (user != null)
            {
                await SignInUserAsync(user, isPersistent: true);
                if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
                return RedirectToAction("Index", "Home");
            }
            else
            {
                bool regEnabled = await _adminSettingsService.GetSettingBoolAsync("RegistrationEnabled", true);
                if (!regEnabled)
                {
                    ModelState.AddModelError(string.Empty, "New registrations are disabled.");
                    return View("Login");
                }

                var newUser = new BsonDocument
                {
                    { "name", name },
                    { "FullName", name },
                    { "email", email.ToLowerInvariant() },
                    { "Email", email.ToLowerInvariant() },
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
                {
                    await _usersCollection.InsertOneAsync(newUser);
                }

                await SignInUserAsync(newUser, isPersistent: true);
                if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
                return RedirectToAction("Index", "Home");
            }
        }

        ModelState.AddModelError(string.Empty, "Unable to sign in with Google.");
        return View("Login");
    }

    [HttpGet]
    [Authorize]
    public async Task<IActionResult> Profile()
    {
        string? email = User.FindFirstValue(ClaimTypes.Email);
        string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        BsonDocument? user = null;
        if (!string.IsNullOrEmpty(email)) user = await FindUserByEmailAsync(email);
        if (user == null && !string.IsNullOrEmpty(userId)) user = await FindUserByIdAsync(userId);

        string effectiveId = userId ?? (user?.Contains("_id") == true ? user["_id"].ToString() ?? "" : "");
        string effectiveName = user != null && user.Contains("FullName") && !user["FullName"].IsBsonNull ? user["FullName"].AsString :
                              (User.Identity?.Name ?? "User");
        string effectiveEmail = email ?? (user != null && user.Contains("email") && !user["email"].IsBsonNull ? user["email"].AsString : "");

        var (downloads, totalCount) = await _downloadHistoryService.GetUserDownloadsAsync(effectiveId, 1, 1000, null, null, null);
        var completedCount = downloads.Count(d => d.Status == DownloadStatus.Completed);
        var totalBytes = downloads.Where(d => d.Status == DownloadStatus.Completed).Sum(d => d.DownloadedBytes);

        // Role & VIP determination
        string role = user != null && user.Contains("role") && !user["role"].IsBsonNull ? user["role"].AsString :
                     (user != null && user.Contains("Role") && !user["Role"].IsBsonNull ? user["Role"].AsString : "User");
        bool isAdmin = string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(effectiveEmail, "zaidm1323@gmail.com", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(effectiveEmail, "trendykart.app@gmail.com", StringComparison.OrdinalIgnoreCase);
        if (isAdmin) role = "Admin";

        bool isVip = isAdmin;
        DateTime? vipExpiresAt = null;
        string? vipPlan = null;

        if (user != null)
        {
            if (user.Contains("vipPlan") && !user["vipPlan"].IsBsonNull) vipPlan = user["vipPlan"].AsString;
            else if (user.Contains("VipPlan") && !user["VipPlan"].IsBsonNull) vipPlan = user["VipPlan"].AsString;

            if (user.Contains("vipExpiresAt") && !user["vipExpiresAt"].IsBsonNull)
            {
                try { vipExpiresAt = user["vipExpiresAt"].ToUniversalTime(); } catch { }
            }
            else if (user.Contains("VipExpiresAt") && !user["VipExpiresAt"].IsBsonNull)
            {
                try { vipExpiresAt = user["VipExpiresAt"].ToUniversalTime(); } catch { }
            }

            if (!isVip)
            {
                bool hasVipFlag = (user.Contains("isVip") && !user["isVip"].IsBsonNull && user.GetValue("isVip").ToBoolean()) ||
                                  (user.Contains("IsVip") && !user["IsVip"].IsBsonNull && user.GetValue("IsVip").ToBoolean());
                if (hasVipFlag)
                {
                    isVip = vipExpiresAt == null || vipExpiresAt >= DateTime.UtcNow;
                }
            }
        }

        if (!isVip && User.Claims.Any(c => c.Type == "isVip" && c.Value == "true"))
        {
            isVip = true;
        }

        DateTime? lastLoginAt = null;
        if (user != null && user.Contains("lastLoginAt") && !user["lastLoginAt"].IsBsonNull)
        {
            try { lastLoginAt = user["lastLoginAt"].ToUniversalTime(); } catch { }
        }

        bool emailConfirmed = true;
        if (user != null && user.Contains("emailConfirmed") && !user["emailConfirmed"].IsBsonNull)
        {
            try { emailConfirmed = user["emailConfirmed"].ToBoolean(); } catch { }
        }

        var model = new ProfileViewModel
        {
            Id = effectiveId,
            FullName = effectiveName,
            Email = effectiveEmail,
            EmailConfirmed = emailConfirmed,
            CreatedAt = user != null && user.Contains("createdAt") && !user["createdAt"].IsBsonNull ? user["createdAt"].ToUniversalTime() : DateTime.UtcNow,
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

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateProfile(string fullName)
    {
        string? email = User.FindFirstValue(ClaimTypes.Email);
        if (!string.IsNullOrWhiteSpace(fullName) && !string.IsNullOrEmpty(email) && _usersCollection != null)
        {
            string cleanName = fullName.Trim();
            var update = Builders<BsonDocument>.Update
                .Set("name", cleanName)
                .Set("FullName", cleanName)
                .Set("updatedAt", DateTime.UtcNow);

            await _usersCollection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Or(
                    Builders<BsonDocument>.Filter.Eq("email", email.ToLowerInvariant()),
                    Builders<BsonDocument>.Filter.Eq("Email", email.ToLowerInvariant())
                ),
                update
            );

            var user = await FindUserByEmailAsync(email);
            if (user != null)
            {
                await SignInUserAsync(user, isPersistent: true);
            }

            TempData["SuccessMessage"] = "Profile updated successfully!";
        }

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
        var user = !string.IsNullOrEmpty(email) ? await FindUserByEmailAsync(email) : null;
        if (user == null) return NotFound();

        string storedHash = user.Contains("password") && !user["password"].IsBsonNull ? user["password"].AsString :
                           (user.Contains("PasswordHash") && !user["PasswordHash"].IsBsonNull ? user["PasswordHash"].AsString : "");

        if (!VerifyUserPassword(model.CurrentPassword, storedHash))
        {
            ModelState.AddModelError("CurrentPassword", "Incorrect current password.");
            return View("Settings", model);
        }

        string newHash = BCrypt.Net.BCrypt.HashPassword(model.NewPassword);
        if (_usersCollection != null)
        {
            var update = Builders<BsonDocument>.Update
                .Set("password", newHash)
                .Set("PasswordHash", newHash)
                .Set("updatedAt", DateTime.UtcNow);
            await _usersCollection.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_id", user["_id"]), update);
        }

        TempData["SuccessMessage"] = "Password changed successfully!";
        return RedirectToAction("Settings");
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Downloads(string? search, string? status, string? platform, int page = 1)
    {
        string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        string? userEmail = User.FindFirstValue(ClaimTypes.Email);

        int pageSize = 8;
        List<StreamHelper.Data.DownloadHistory> rawItems = new();

        var activeJobs = _queueManager.GetActiveJobs();
        try
        {
            var activeTaskIds = SaveZonix.Core.DownloadTaskManager.GetActiveTaskIds();
            if (activeJobs != null)
            {
                foreach (var job in activeJobs)
                {
                    if (job.Items != null)
                    {
                        foreach (var it in job.Items)
                        {
                            if (!string.IsNullOrEmpty(it.TaskId))
                            {
                                activeTaskIds.Add(it.TaskId);
                            }
                        }
                    }
                }
            }
            await _downloadHistoryService.ReconcileOrphanedDownloadsAsync(activeTaskIds);
        }
        catch { }

        if (!string.IsNullOrEmpty(userId))
        {
            var res = await _downloadHistoryService.GetUserDownloadsAsync(userId, 1, 500, search, status, platform);
            rawItems = res.Items;
        }
        else
        {
            var res = await _downloadHistoryService.GetAllDownloadsAsync(1, 500, search, status, platform, null);
            rawItems = res.Items;
        }

        var allGrouped = GroupDownloads(rawItems, activeJobs);
        int totalGroups = allGrouped.Count;
        var pagedGroups = allGrouped.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        var model = new UserDownloadsViewModel
        {
            Downloads = rawItems,
            GroupedEntries = pagedGroups,
            SearchTerm = search,
            StatusFilter = status,
            PlatformFilter = platform,
            CurrentPage = page,
            TotalCount = totalGroups,
            TotalPages = Math.Max(1, (int)Math.Ceiling(totalGroups / (double)pageSize)),
            PageSize = pageSize
        };

        return View(model);
    }

    private static List<HistoryItemEntry> GroupDownloads(List<StreamHelper.Data.DownloadHistory> allDownloads, List<SaveZonix.Models.PlaylistBatchJobState>? activeJobs = null)
    {
        var finalEntries = new List<HistoryItemEntry>();
        var playlistBuckets = new Dictionary<string, HistoryItemEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in allDownloads)
        {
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
                    playlistTitle = parts.Length > 1 ? parts[1].Trim() : (!string.IsNullOrEmpty(seriesName) ? seriesName : "YouTube Playlist");
                    string cleanTitleSlug = Regex.Replace(playlistTitle, @"[^a-zA-Z0-9]", "_").Trim('_');
                    groupKey = $"PL_{cleanTitleSlug}";
                }
                else if (!string.IsNullOrEmpty(seriesName))
                {
                    string cleanSlug = Regex.Replace(seriesName, @"[^a-zA-Z0-9_]", "_").Trim('_');
                    groupKey = $"PL_{cleanSlug}";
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
                        SubItems = new List<StreamHelper.Data.DownloadHistory>()
                    };
                    playlistBuckets[groupKey] = group;
                }
                else if ((string.IsNullOrEmpty(group.JobId) || group.JobId == groupKey) && !string.IsNullOrEmpty(matchingJobId))
                {
                    group.JobId = matchingJobId;
                }

                // Deduplicate sub-items: prefer Completed state over Failed/Cancelled
                string subItemKey = !string.IsNullOrWhiteSpace(d.FileName) ? d.FileName.Trim() : d.Title.Trim();
                var existingSub = group.SubItems.FirstOrDefault(s =>
                    string.Equals(!string.IsNullOrWhiteSpace(s.FileName) ? s.FileName.Trim() : s.Title.Trim(), subItemKey, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(s.OriginalUrl) && !string.IsNullOrWhiteSpace(d.OriginalUrl) && string.Equals(s.OriginalUrl, d.OriginalUrl, StringComparison.OrdinalIgnoreCase)));

                if (existingSub == null)
                {
                    group.SubItems.Add(d);
                }
                else
                {
                    if (existingSub.Status != StreamHelper.Data.DownloadStatus.Completed && d.Status == StreamHelper.Data.DownloadStatus.Completed)
                    {
                        int idx = group.SubItems.IndexOf(existingSub);
                        group.SubItems[idx] = d;
                    }
                    else if (d.UpdatedAt > existingSub.UpdatedAt && d.Status == existingSub.Status)
                    {
                        int idx = group.SubItems.IndexOf(existingSub);
                        group.SubItems[idx] = d;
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
                    CompletedCount = d.Status == StreamHelper.Data.DownloadStatus.Completed ? 1 : 0,
                    FailedCount = d.Status is StreamHelper.Data.DownloadStatus.Failed or StreamHelper.Data.DownloadStatus.Cancelled ? 1 : 0,
                    SingleItem = d
                });
            }
        }

        foreach (var group in playlistBuckets.Values)
        {
            if (group.TotalVideos <= 1 && group.SubItems.Count == 1)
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
                    CompletedCount = single.Status == StreamHelper.Data.DownloadStatus.Completed ? 1 : 0,
                    FailedCount = single.Status is StreamHelper.Data.DownloadStatus.Failed or StreamHelper.Data.DownloadStatus.Cancelled ? 1 : 0,
                    SingleItem = single
                });
            }
            else
            {
                group.SubItems = group.SubItems.OrderBy(ExtractIndexNumber).ThenBy(s => s.CreatedAt).ToList();
                group.TotalVideos = group.SubItems.Count;
                group.TotalBytes = group.SubItems.Sum(s => s.FileSize > 0 ? s.FileSize : s.DownloadedBytes);
                group.CompletedCount = group.SubItems.Count(s => s.Status == StreamHelper.Data.DownloadStatus.Completed);
                group.FailedCount = group.SubItems.Count(s => s.Status is StreamHelper.Data.DownloadStatus.Failed or StreamHelper.Data.DownloadStatus.Cancelled);

                var validThumb = group.SubItems.FirstOrDefault(s => !string.IsNullOrEmpty(s.ThumbnailUrl))?.ThumbnailUrl;
                if (!string.IsNullOrEmpty(validThumb) && (string.IsNullOrEmpty(group.ThumbnailUrl) || group.ThumbnailUrl.Contains("placeholder")))
                    group.ThumbnailUrl = validThumb;

                var matchingJob = activeJobs?.FirstOrDefault(j =>
                    (!string.IsNullOrEmpty(group.JobId) && group.JobId != group.GroupKey && string.Equals(j.JobId, group.JobId, StringComparison.OrdinalIgnoreCase)) ||
                    (j.Items != null && j.Items.Any(item => group.SubItems.Any(sub => string.Equals(sub.Id, item.TaskId, StringComparison.OrdinalIgnoreCase)))));

                if (matchingJob != null && (matchingJob.Status is "Running" or "Downloading" or "Queued" || matchingJob.ActiveCount > 0 || matchingJob.QueuedCount > 0))
                {
                    group.IsActive = true;
                    group.JobId = matchingJob.JobId;
                    group.TotalVideos = Math.Max(group.TotalVideos, matchingJob.TotalVideos);
                    group.CompletedCount = matchingJob.CompletedCount;
                    group.FailedCount = matchingJob.FailedCount;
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

    private static int ExtractIndexNumber(StreamHelper.Data.DownloadHistory item)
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

    private static string? ExtractYouTubeVideoId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var match = Regex.Match(url, @"(?:youtu\.be\/|v=|\/embed\/|\/v\/|\/shorts\/)([a-zA-Z0-9_-]{11})");
        return match.Success ? match.Groups[1].Value : null;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelDownload(string id)
    {
        string? currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        var download = await _downloadHistoryService.GetDownloadByIdAsync(id);
        if (download != null && (currentUserId == null || download.UserId == currentUserId || string.IsNullOrEmpty(download.UserId)))
        {
            SaveZonix.Program.CancelTask(id);
            _queueManager.CancelPlaylistItemByTaskId(id);
            await _downloadHistoryService.MarkCancelledAsync(id);
            TempData["SuccessMessage"] = "Download cancelled.";
        }
        return RedirectToAction("Downloads");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteDownload(string id)
    {
        string? currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        bool success = await _downloadHistoryService.DeleteDownloadAsync(id, currentUserId);
        if (success)
        {
            TempData["SuccessMessage"] = "Download record removed from history.";
        }
        return RedirectToAction("Downloads");
    }
}
