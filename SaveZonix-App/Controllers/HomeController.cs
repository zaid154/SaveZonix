using Microsoft.AspNetCore.Mvc;

namespace Zonix.Controllers;

public class HomeController : Controller
{
    public IActionResult Index()
    {
        ViewData["Title"] = "Ultra High-Speed Video Stream Downloader";
        ViewData["ActiveNav"] = "Home";
        return View();
    }

    public IActionResult Features()
    {
        ViewData["Title"] = "Features & Core Capabilities";
        ViewData["ActiveNav"] = "Features";
        return View();
    }

    public IActionResult HowItWorks()
    {
        ViewData["Title"] = "How It Works — Technical Architecture";
        ViewData["ActiveNav"] = "HowItWorks";
        return View();
    }

    public async Task<IActionResult> Download([FromServices] StreamHelper.Services.IAdminSettingsService adminSettings)
    {
        ViewData["Title"] = "Download Hub — Extension & Server";
        ViewData["ActiveNav"] = "Download";

        var settings = await adminSettings.GetAllSettingsAsync();
        var downloadUrl = settings.GetValueOrDefault("DownloadUrl", "https://github.com/zaid154/SaveZonix/releases");
        var latestVersion = settings.GetValueOrDefault("LatestAppVersion", SaveZonix.Core.AppConstants.AppVersion);

        ViewData["AppDownloadUrl"] = downloadUrl;
        ViewData["LatestAppVersion"] = latestVersion;
        return View();
    }

    public IActionResult FAQ()
    {
        ViewData["Title"] = "Frequently Asked Questions";
        ViewData["ActiveNav"] = "FAQ";
        return View();
    }

    public IActionResult Contact()
    {
        ViewData["Title"] = "Contact & Technical Support";
        ViewData["ActiveNav"] = "Contact";
        return View();
    }

    [HttpPost("/Home/Contact")]
    public async Task<IActionResult> SubmitContact(
        [FromBody] ContactSupportRequest req,
        [FromServices] SaveZonix.Services.IEmailService emailService,
        [FromServices] IConfiguration config)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Email) ||
            string.IsNullOrWhiteSpace(req.Subject) || string.IsNullOrWhiteSpace(req.Message))
        {
            return BadRequest(new { success = false, message = "All contact fields are required." });
        }

        string safeName = System.Net.WebUtility.HtmlEncode(req.Name.Trim());
        string safeEmail = System.Net.WebUtility.HtmlEncode(req.Email.Trim());
        string safeSubject = System.Net.WebUtility.HtmlEncode(req.Subject.Trim());
        string safeMessage = System.Net.WebUtility.HtmlEncode(req.Message.Trim()).Replace("\n", "<br/>");
        string recipient = config["SupportEmail"] ?? config["Smtp:From"] ?? "savezonix@gmail.com";

        try
        {
            string html = $"<h3>SaveZonix Support Inquiry ({safeSubject})</h3>" +
                          $"<p><strong>From:</strong> {safeName} ({safeEmail})</p>" +
                          $"<hr/><p>{safeMessage}</p>";
            await emailService.SendEmailAsync(recipient, $"[SaveZonix Support] {req.Subject.Trim()} - {req.Name.Trim()}", html);
            return Ok(new { success = true, message = "Thank you! Your inquiry has been delivered to our support team." });
        }
        catch (Exception ex)
        {
            return StatusCode(502, new { success = false, message = $"Unable to send support email right now ({ex.Message}). Please email savezonix@gmail.com directly." });
        }
    }

    public record ContactSupportRequest(string Name, string Email, string Subject, string Message);

    [Route("/Home/Error")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return RedirectToAction("Index");
    }
}
