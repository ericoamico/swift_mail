namespace SwiftMail.Infrastructure.OAuth;

/// <summary>Static description of an OAuth 2.0 authorization server usable for IMAP/SMTP.</summary>
public sealed class OAuthProviderDefinition
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string AuthorizationEndpoint { get; init; }
    public required string TokenEndpoint { get; init; }
    public string? RevocationEndpoint { get; init; }
    public required IReadOnlyList<string> Scopes { get; init; }
    /// <summary>Host used in the loopback redirect URI ("127.0.0.1" or "localhost").</summary>
    public string RedirectHost { get; init; } = "127.0.0.1";
    public IReadOnlyDictionary<string, string> ExtraAuthorizationParameters { get; init; } = new Dictionary<string, string>();
    /// <summary>Short Portuguese hint shown when the client is not configured.</summary>
    public string ConfigurationHelp { get; init; } = "";
    /// <summary>IMAP/SMTP hosts that belong to this provider (used to suggest OAuth automatically).</summary>
    public IReadOnlyList<string> MailHosts { get; init; } = Array.Empty<string>();

    public static readonly OAuthProviderDefinition Google = new()
    {
        Id = "google",
        DisplayName = "Google (Gmail)",
        AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth",
        TokenEndpoint = "https://oauth2.googleapis.com/token",
        RevocationEndpoint = "https://oauth2.googleapis.com/revoke",
        // Full mail scope is required by Google for IMAP and SMTP access.
        Scopes = new[] { "https://mail.google.com/" },
        RedirectHost = "127.0.0.1",
        ExtraAuthorizationParameters = new Dictionary<string, string> { ["access_type"] = "offline", ["prompt"] = "consent" },
        ConfigurationHelp = "Crie um cliente OAuth do tipo \"App para computador\" no Google Cloud Console e informe o Client ID e o Client Secret em Configurações > Contas OAuth (veja docs/OAUTH_GMAIL.md).",
        MailHosts = new[] { "imap.gmail.com", "smtp.gmail.com" },
    };

    public static readonly OAuthProviderDefinition Microsoft = new()
    {
        Id = "microsoft",
        DisplayName = "Microsoft (Outlook.com / Microsoft 365)",
        AuthorizationEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
        TokenEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/token",
        Scopes = new[] { "https://outlook.office.com/IMAP.AccessAsUser.All", "https://outlook.office.com/SMTP.Send", "offline_access" },
        RedirectHost = "localhost",
        ExtraAuthorizationParameters = new Dictionary<string, string> { ["prompt"] = "select_account" },
        ConfigurationHelp = "Registre um aplicativo no Microsoft Entra (Azure) com plataforma \"Aplicativos móveis e da área de trabalho\", redirecionamento http://localhost e permissões IMAP.AccessAsUser.All e SMTP.Send (veja docs/OAUTH_OUTROS.md).",
        MailHosts = new[] { "outlook.office365.com", "smtp.office365.com", "smtp-mail.outlook.com" },
    };

    public static readonly OAuthProviderDefinition Yahoo = new()
    {
        Id = "yahoo",
        DisplayName = "Yahoo Mail",
        AuthorizationEndpoint = "https://api.login.yahoo.com/oauth2/request_auth",
        TokenEndpoint = "https://api.login.yahoo.com/oauth2/get_token",
        Scopes = new[] { "mail-w" },
        RedirectHost = "localhost",
        ConfigurationHelp = "O acesso OAuth do Yahoo Mail a IMAP exige aprovação prévia do aplicativo pelo Yahoo. Sem isso, use uma senha de aplicativo.",
        MailHosts = new[] { "imap.mail.yahoo.com", "smtp.mail.yahoo.com" },
    };

    public static IReadOnlyList<OAuthProviderDefinition> BuiltIn { get; } = new[] { Google, Microsoft, Yahoo };
}

/// <summary>Client registration supplied by the user (never embedded in the binary).</summary>
public sealed class OAuthClientConfig
{
    public string ClientId { get; set; } = "";
    public string? ClientSecret { get; set; }
    /// <summary>Optional Microsoft tenant (default "common").</summary>
    public string? Tenant { get; set; }
}
