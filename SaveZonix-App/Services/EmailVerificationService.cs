using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Security.Cryptography;
using SaveZonix.Core;
using Zonix.Core;

namespace SaveZonix.Services;

public interface IEmailVerificationService
{
    bool IsDisposableEmail(string? email);
    string GenerateAndStoreOtp(string email, string fullName, string password);
    (bool IsValid, string? Error, PendingRegistration? Data) VerifyOtp(string? email, string? otp);
    bool CanResendOtp(string? email);
    (bool Allowed, string? Otp, string? FullName, string? Error) RegenerateAndStoreOtp(string? email);
}

public class PendingRegistration
{
    public string FullName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string Otp { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(10);
    public int ResendCount { get; set; }
    public int FailedAttempts { get; set; }
    public DateTime LastResentAt { get; set; } = DateTime.UtcNow;
}

public class EmailVerificationService : IEmailVerificationService
{
    private const int MaxPendingEntries = 2000;
    private const int MaxFailedAttempts = 5;
    private const int MaxResendAttempts = 5;
    private const int ResendCooldownSeconds = 45;

    private static readonly ConcurrentDictionary<string, PendingRegistration> _pendingRegistrations = new();

    private static readonly HashSet<string> _disposableDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "10minutemail.com", "10minutemail.net", "tempmail.com", "temp-mail.org", "temp-mail.io",
        "mailinator.com", "guerrillamail.com", "guerrillamail.net", "guerrillamail.org", "guerrillamailblock.com",
        "throwawaymail.com", "yopmail.com", "yopmail.fr", "yopmail.net", "trashmail.com", "trashmail.net",
        "dispostable.com", "getairmail.com", "mohmal.com", "generator.email", "crazymailing.com",
        "sharklasers.com", "grr.la", "pokemail.net", "inboxkitten.com", "mytemp.email", "fakeinbox.com",
        "burnermail.io", "maildrop.cc", "dropmail.me", "emailondeck.com", "tempail.com", "fakemailgenerator.com",
        "harakirimail.com", "meltmail.com", "spambox.us", "jetable.org", "byom.de", "trashmail.de",
        "nada.ltd", "nada.email", "tempinbox.com", "inboxalias.com", "tempmailaddress.com", "discard.email",
        "getnada.com", "abovethecloud.top", "armyspy.com", "cuvox.de", "dayrep.com", "einrot.com", "fleckens.hu",
        "gustr.com", "jourrapide.com", "rhyta.com", "superrito.com", "teleworm.us", "superstachel.de"
    };

    public bool IsDisposableEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return true;
        string trimmed = email.Trim();
        if (!MailAddress.TryCreate(trimmed, out var parsed) ||
            !string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string domain = parsed.Host.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(domain) || !domain.Contains('.')) return true;

        if (_disposableDomains.Contains(domain)) return true;

        foreach (var disp in _disposableDomains)
        {
            if (domain.EndsWith("." + disp, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    public string GenerateAndStoreOtp(string email, string fullName, string password)
    {
        if (string.IsNullOrWhiteSpace(email)) throw new ArgumentException("Email is required.", nameof(email));
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password is required.", nameof(password));

        PruneExpiredPending();

        string key = email.Trim().ToLowerInvariant();
        string otpString = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

        var pending = new PendingRegistration
        {
            FullName = string.IsNullOrWhiteSpace(fullName) ? key.Split('@')[0] : fullName.Trim(),
            Email = key,
            PasswordHash = MediaHelper.HashPassword(password),
            Otp = otpString,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            LastResentAt = DateTime.UtcNow,
            ResendCount = 0,
            FailedAttempts = 0
        };

        _pendingRegistrations[key] = pending;
        return otpString;
    }

    public (bool IsValid, string? Error, PendingRegistration? Data) VerifyOtp(string? email, string? otp)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(otp))
            return (false, "Email and verification code are required.", null);

        string key = email.Trim().ToLowerInvariant();
        if (!_pendingRegistrations.TryGetValue(key, out var pending))
        {
            return (false, "Verification session expired. Please register again.", null);
        }

        lock (pending)
        {
            if (DateTime.UtcNow > pending.ExpiresAt)
            {
                _pendingRegistrations.TryRemove(key, out _);
                return (false, "Verification code has expired. Please request a new code.", null);
            }

            if (pending.FailedAttempts >= MaxFailedAttempts)
            {
                _pendingRegistrations.TryRemove(key, out _);
                return (false, "Too many failed attempts. Please register again for a new code.", null);
            }

            if (!StreamSecurityHelper.ConstantTimeEquals(pending.Otp.Trim(), otp.Trim()))
            {
                pending.FailedAttempts++;
                if (pending.FailedAttempts >= MaxFailedAttempts)
                {
                    _pendingRegistrations.TryRemove(key, out _);
                    return (false, "Too many incorrect attempts. Verification session reset.", null);
                }

                int remaining = MaxFailedAttempts - pending.FailedAttempts;
                return (false, $"Incorrect verification code. {remaining} attempt(s) remaining.", null);
            }

            _pendingRegistrations.TryRemove(key, out _);
            return (true, null, pending);
        }
    }

    public bool CanResendOtp(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        string key = email.Trim().ToLowerInvariant();

        if (!_pendingRegistrations.TryGetValue(key, out var pending))
            return false;

        lock (pending)
        {
            if (DateTime.UtcNow > pending.ExpiresAt || pending.ResendCount >= MaxResendAttempts)
                return false;

            return (DateTime.UtcNow - pending.LastResentAt).TotalSeconds >= ResendCooldownSeconds;
        }
    }

    public (bool Allowed, string? Otp, string? FullName, string? Error) RegenerateAndStoreOtp(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return (false, null, null, "Email is required.");

        string key = email.Trim().ToLowerInvariant();
        if (!_pendingRegistrations.TryGetValue(key, out var pending))
            return (false, null, null, "Verification session expired or not found. Please start registration again.");

        lock (pending)
        {
            if (pending.ResendCount >= MaxResendAttempts)
            {
                _pendingRegistrations.TryRemove(key, out _);
                return (false, null, null, "Maximum resend attempts reached. Please restart registration.");
            }

            double elapsed = (DateTime.UtcNow - pending.LastResentAt).TotalSeconds;
            if (elapsed < ResendCooldownSeconds)
            {
                int waitSec = (int)Math.Ceiling(ResendCooldownSeconds - elapsed);
                return (false, null, null, $"Please wait {waitSec}s before requesting another code.");
            }

            string newOtp = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            pending.Otp = newOtp;
            pending.ExpiresAt = DateTime.UtcNow.AddMinutes(10);
            pending.LastResentAt = DateTime.UtcNow;
            pending.ResendCount++;
            pending.FailedAttempts = 0;

            return (true, newOtp, pending.FullName, null);
        }
    }

    private static void PruneExpiredPending()
    {
        DateTime now = DateTime.UtcNow;
        if (_pendingRegistrations.Count < 100 && _pendingRegistrations.Count < MaxPendingEntries) return;

        foreach (var kvp in _pendingRegistrations)
        {
            if (now > kvp.Value.ExpiresAt)
            {
                _pendingRegistrations.TryRemove(kvp.Key, out _);
            }
        }

        if (_pendingRegistrations.Count > MaxPendingEntries)
        {
            foreach (var oldest in _pendingRegistrations.OrderBy(k => k.Value.CreatedAt).Take(_pendingRegistrations.Count - MaxPendingEntries))
            {
                _pendingRegistrations.TryRemove(oldest.Key, out _);
            }
        }
    }
}
