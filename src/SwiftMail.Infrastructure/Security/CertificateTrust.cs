using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MailKit;
using SwiftMail.Core.Interfaces;
using SwiftMail.Core.Models;

namespace SwiftMail.Infrastructure.Security;

/// <summary>A certificate the user explicitly accepted for one server (host + port), identified by its SHA-256.</summary>
public sealed record TrustedCertificate(string Host, int Port, string Sha256, string Subject, DateTimeOffset NotAfter, DateTimeOffset TrustedAt);

/// <summary>Records the certificate rejected during one connection attempt, if any.</summary>
public sealed class CertificateCheck
{
    public CertificateDetails? Rejected { get; internal set; }
}

/// <summary>
/// Server certificate validation. A certificate is accepted when the system validates it (chain, name, dates, revocation),
/// or when the user explicitly trusted that exact certificate for that host and port (pinning by SHA-256), like a
/// security exception in Thunderbird. Any other certificate, including a different one on a trusted server, is refused
/// and described so the user can decide. Revoked certificates can never be trusted.
/// </summary>
public sealed class CertificateTrust
{
    private const string SettingsKey = "security.trustedCertificates";
    private readonly ISettingsStore? _store;
    private readonly object _gate = new();
    private List<TrustedCertificate> _trusted = new();

    /// <summary>Instance used by the mail clients; replaced at startup by the persistent one from dependency injection.</summary>
    public static CertificateTrust Shared { get; set; } = new(null);

    public CertificateTrust(ISettingsStore? store) => _store = store;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_store is null) return;
        var json = await _store.GetAsync(SettingsKey, ct).ConfigureAwait(false);
        List<TrustedCertificate>? list = null;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try { list = JsonSerializer.Deserialize<List<TrustedCertificate>>(json); }
            catch (JsonException) { list = null; }
        }
        lock (_gate) _trusted = list ?? new();
    }

    public IReadOnlyList<TrustedCertificate> List()
    {
        lock (_gate) return _trusted.OrderBy(t => t.Host).ThenBy(t => t.Port).ToList();
    }

    public bool IsTrusted(string host, int port, string sha256)
    {
        lock (_gate)
            return _trusted.Any(t => t.Port == port && t.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
                                     && t.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Trusts exactly this certificate for its host and port, replacing any certificate trusted there before.</summary>
    public async Task TrustAsync(CertificateDetails details, CancellationToken ct = default)
    {
        if (!details.CanBeTrusted) throw new MailException(MailErrorKind.Certificate, "Este certificado foi revogado pela autoridade emissora e não pode ser aceito.");
        lock (_gate)
        {
            _trusted.RemoveAll(t => t.Port == details.Port && t.Host.Equals(details.Host, StringComparison.OrdinalIgnoreCase));
            _trusted.Add(new TrustedCertificate(details.Host, details.Port, details.Sha256, details.Subject, details.NotAfter, DateTimeOffset.UtcNow));
        }
        await SaveAsync(ct).ConfigureAwait(false);
    }

    public async Task RemoveAsync(TrustedCertificate certificate, CancellationToken ct = default)
    {
        lock (_gate) _trusted.Remove(certificate);
        await SaveAsync(ct).ConfigureAwait(false);
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        if (_store is null) return;
        string json;
        lock (_gate) json = JsonSerializer.Serialize(_trusted);
        await _store.SetAsync(SettingsKey, json, ct).ConfigureAwait(false);
    }

    /// <summary>Installs the validation callback on a MailKit client before it connects.</summary>
    public CertificateCheck Attach(MailService client, string host, int port, string protocol)
    {
        var check = new CertificateCheck();
        client.CheckCertificateRevocation = true;
        client.ServerCertificateValidationCallback = (_, certificate, chain, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            if (certificate is null) return false;
            var details = Describe(certificate, chain, errors, host, port, protocol);
            if (details.CanBeTrusted && IsTrusted(host, port, details.Sha256)) return true;
            check.Rejected = details;
            return false;
        };
        return check;
    }

    public static CertificateDetails Describe(X509Certificate certificate, X509Chain? chain, SslPolicyErrors errors, string host, int port, string protocol)
    {
        var raw = certificate.GetRawCertData();
        using var x509 = X509CertificateLoader.LoadCertificate(raw);
        var problems = new List<string>();
        var revoked = false;
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            problems.Add($"O certificado não foi emitido para o nome \"{host}\".");
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            var flags = chain?.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (a, s) => a | s.Status) ?? X509ChainStatusFlags.NoError;
            if (flags.HasFlag(X509ChainStatusFlags.Revoked)) { revoked = true; problems.Add("O certificado foi REVOGADO pela autoridade emissora."); }
            if ((flags & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0)
                problems.Add("Emitido por uma autoridade que o Windows não reconhece (por exemplo, certificado autoassinado ou de uma autoridade interna da empresa).");
            if (flags.HasFlag(X509ChainStatusFlags.NotTimeValid)) problems.Add("O certificado está expirado ou ainda não é válido.");
            if ((flags & (X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation)) != 0)
                problems.Add("Não foi possível verificar se o certificado foi revogado.");
            if (flags.HasFlag(X509ChainStatusFlags.NotSignatureValid)) problems.Add("A assinatura do certificado é inválida.");
            if (flags.HasFlag(X509ChainStatusFlags.NotValidForUsage)) problems.Add("O certificado não é válido para identificar servidores.");
            if (problems.Count == 0) problems.Add("A cadeia de certificação não pôde ser validada.");
        }
        return new CertificateDetails
        {
            Host = host, Port = port, Protocol = protocol,
            Subject = x509.Subject, Issuer = x509.Issuer,
            NotBefore = new DateTimeOffset(x509.NotBefore.ToUniversalTime(), TimeSpan.Zero),
            NotAfter = new DateTimeOffset(x509.NotAfter.ToUniversalTime(), TimeSpan.Zero),
            Sha256 = Convert.ToHexString(SHA256.HashData(raw)),
            Problems = problems,
            CanBeTrusted = !revoked,
        };
    }
}
