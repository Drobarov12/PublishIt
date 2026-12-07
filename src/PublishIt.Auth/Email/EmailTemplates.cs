using System.Net;
using PublishIt.Core.Configuration;

namespace PublishIt.Auth.Email;

public enum EmailKind { Signup, Recovery, EmailChange }

/// <summary>
/// HTML templates embedded from Templates/*.html. A file with the same name in PUBLISHIT_AUTH_TEMPLATES_PATH overrides
/// the built-in one. Placeholders: <c>{{ .ConfirmationURL }}</c>, <c>{{ .Email }}</c>, <c>{{ .SiteURL }}</c>.
/// </summary>
public sealed class EmailTemplates(PublishItOptions options)
{
    public EmailMessage Render(EmailKind kind, string to, string confirmationUrl)
    {
        var (file, subject, intro) = kind switch
        {
            EmailKind.Signup => ("confirmation.html", "Confirm your email", "Confirm your email address"),
            EmailKind.Recovery => ("recovery.html", "Reset your password", "Reset your password"),
            EmailKind.EmailChange => ("email_change.html", "Confirm your new email", "Confirm your new email address"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        var html = Load(file)
            .Replace("{{ .ConfirmationURL }}", WebUtility.HtmlEncode(confirmationUrl))
            .Replace("{{ .Email }}", WebUtility.HtmlEncode(to))
            .Replace("{{ .SiteURL }}", WebUtility.HtmlEncode(options.AuthSiteUrl));
        var text = $"{intro}:\n\n{confirmationUrl}\n\nIf you did not request this, you can ignore this email.";
        return new EmailMessage(to, subject, html, text);
    }

    private string Load(string file)
    {
        if (options.AuthTemplatesPath is { } dir)
        {
            var path = Path.Combine(dir, file);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        using var stream = typeof(EmailTemplates).Assembly.GetManifestResourceStream("templates/" + file)
            ?? throw new InvalidOperationException($"Missing embedded email template '{file}'");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
