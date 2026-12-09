using SwiftMail.Core.Enums;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Providers;

public sealed class KnownProvider
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string[] Domains { get; init; }
    /// <summary>MX host suffixes identifying the provider for custom domains (e.g. Google Workspace).</summary>
    public string[] MxSuffixes { get; init; } = Array.Empty<string>();
    public required ServerEndpoint Imap { get; init; }
    public required ServerEndpoint Smtp { get; init; }
    public string? OAuthProviderId { get; init; }
    public bool SupportsPassword { get; init; } = true;
    public bool ServerSavesSentCopy { get; init; }
    public string? Notes { get; init; }
    /// <summary>Page where the user generates an app password (password login with two-step verification).</summary>
    public string? AppPasswordUrl { get; init; }
}

/// <summary>Built-in database of widely used providers. Hosts are the providers' documented IMAP/SMTP endpoints.</summary>
public static class KnownProviders
{
    private static readonly ServerEndpoint Office365Imap = new("outlook.office365.com", 993, ConnectionSecurity.SslOnConnect);

    public static IReadOnlyList<KnownProvider> All { get; } = new[]
    {
        new KnownProvider
        {
            Id = "gmail", Name = "Gmail", Domains = new[] { "gmail.com", "googlemail.com" },
            MxSuffixes = new[] { "google.com", "googlemail.com" },
            Imap = new("imap.gmail.com", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("smtp.gmail.com", 465, ConnectionSecurity.SslOnConnect),
            OAuthProviderId = "google", ServerSavesSentCopy = true,
            Notes = "Use \"Entrar com o Google\" quando disponível. Para entrar com senha, o Google exige uma senha de app (16 letras), que só pode ser criada com a verificação em duas etapas ativa. A senha normal da conta não funciona.",
            AppPasswordUrl = "https://myaccount.google.com/apppasswords",
        },
        new KnownProvider
        {
            Id = "outlook", Name = "Outlook.com", Domains = new[] { "outlook.com", "hotmail.com", "live.com", "msn.com", "outlook.com.br", "hotmail.com.br", "live.com.br", "passport.com" },
            Imap = Office365Imap,
            Smtp = new("smtp-mail.outlook.com", 587, ConnectionSecurity.StartTls),
            OAuthProviderId = "microsoft", SupportsPassword = false, ServerSavesSentCopy = true,
            Notes = "A Microsoft exige OAuth (autenticação moderna) para Outlook.com.",
        },
        new KnownProvider
        {
            Id = "office365", Name = "Microsoft 365", Domains = Array.Empty<string>(),
            MxSuffixes = new[] { "mail.protection.outlook.com" },
            Imap = Office365Imap,
            Smtp = new("smtp.office365.com", 587, ConnectionSecurity.StartTls),
            OAuthProviderId = "microsoft", SupportsPassword = false, ServerSavesSentCopy = true,
            Notes = "O administrador do Microsoft 365 precisa permitir IMAP e SMTP AUTH para a caixa postal.",
        },
        new KnownProvider
        {
            Id = "yahoo", Name = "Yahoo Mail", Domains = new[] { "yahoo.com", "yahoo.com.br", "ymail.com", "rocketmail.com", "yahoo.co.uk", "yahoo.fr", "yahoo.de", "yahoo.es" },
            MxSuffixes = new[] { "yahoodns.net" },
            Imap = new("imap.mail.yahoo.com", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("smtp.mail.yahoo.com", 465, ConnectionSecurity.SslOnConnect),
            OAuthProviderId = "yahoo",
            Notes = "Use uma senha de app gerada nas configurações de segurança da conta Yahoo (a senha normal não funciona).",
            AppPasswordUrl = "https://login.yahoo.com/account/security",
        },
        new KnownProvider
        {
            Id = "icloud", Name = "iCloud Mail", Domains = new[] { "icloud.com", "me.com", "mac.com" },
            Imap = new("imap.mail.me.com", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("smtp.mail.me.com", 587, ConnectionSecurity.StartTls),
            Notes = "Use uma senha específica de app criada na sua conta Apple (Entrar e segurança > Senhas específicas de app).",
            AppPasswordUrl = "https://account.apple.com/",
        },
        new KnownProvider
        {
            Id = "aol", Name = "AOL Mail", Domains = new[] { "aol.com", "aim.com" },
            Imap = new("imap.aol.com", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("smtp.aol.com", 465, ConnectionSecurity.SslOnConnect),
            Notes = "Use uma senha de app gerada nas configurações de segurança da conta AOL.",
            AppPasswordUrl = "https://login.aol.com/account/security",
        },
        new KnownProvider
        {
            Id = "zoho", Name = "Zoho Mail", Domains = new[] { "zoho.com", "zohomail.com" },
            MxSuffixes = new[] { "zoho.com" },
            Imap = new("imap.zoho.com", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("smtp.zoho.com", 465, ConnectionSecurity.SslOnConnect),
            Notes = "Ative o acesso IMAP nas configurações do Zoho Mail.",
        },
        new KnownProvider
        {
            Id = "fastmail", Name = "Fastmail", Domains = new[] { "fastmail.com", "fastmail.fm" },
            MxSuffixes = new[] { "messagingengine.com" },
            Imap = new("imap.fastmail.com", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("smtp.fastmail.com", 465, ConnectionSecurity.SslOnConnect),
            Notes = "Use uma senha de app criada em Configurações > Privacidade e segurança.",
        },
        new KnownProvider
        {
            Id = "gmx", Name = "GMX", Domains = new[] { "gmx.com", "gmx.us" },
            Imap = new("imap.gmx.com", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("mail.gmx.com", 587, ConnectionSecurity.StartTls),
        },
        new KnownProvider
        {
            Id = "gmx-de", Name = "GMX", Domains = new[] { "gmx.net", "gmx.de", "gmx.at", "gmx.ch" },
            Imap = new("imap.gmx.net", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("mail.gmx.net", 587, ConnectionSecurity.StartTls),
        },
        new KnownProvider
        {
            Id = "mailcom", Name = "mail.com", Domains = new[] { "mail.com", "email.com", "usa.com" },
            Imap = new("imap.mail.com", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("smtp.mail.com", 587, ConnectionSecurity.StartTls),
        },
        new KnownProvider
        {
            Id = "yandex", Name = "Yandex Mail", Domains = new[] { "yandex.com", "yandex.ru", "ya.ru" },
            MxSuffixes = new[] { "yandex.net", "yandex.ru" },
            Imap = new("imap.yandex.com", 993, ConnectionSecurity.SslOnConnect),
            Smtp = new("smtp.yandex.com", 465, ConnectionSecurity.SslOnConnect),
            Notes = "Use uma senha de app do Yandex.",
        },
    };

    public static KnownProvider? ByDomain(string domain)
        => All.FirstOrDefault(p => p.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase));

    public static KnownProvider? ByMxHost(string mxHost)
    {
        var host = mxHost.TrimEnd('.').ToLowerInvariant();
        return All.FirstOrDefault(p => p.MxSuffixes.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal)));
    }

    public static DiscoveryResult ToResult(KnownProvider p, string email, DiscoverySource source) => new()
    {
        EmailAddress = email,
        Imap = p.Imap,
        Smtp = p.Smtp,
        Username = email,
        Source = source,
        ProviderId = p.Id,
        ProviderName = p.Name,
        OAuthProviderId = p.OAuthProviderId,
        SupportsPassword = p.SupportsPassword,
        ServerSavesSentCopy = p.ServerSavesSentCopy,
        Notes = p.Notes,
        AppPasswordUrl = p.AppPasswordUrl,
    };
}
