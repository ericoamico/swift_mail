using System.Net;
using System.Text;
using SwiftMail.Infrastructure.Logging;
using SwiftMail.Infrastructure.OAuth;

namespace SwiftMail.Tests.Unit;

public class LogRedactorTests
{
    [Theory]
    [InlineData("password=hunter2&x=1", "hunter2")]
    [InlineData("senha: minhaSenha123", "minhaSenha123")]
    [InlineData("refresh_token=1//0gabcdefg", "1//0gabcdefg")]
    [InlineData("Authorization: Bearer ya29.a0AfH6SMBxyz", "ya29.a0AfH6SMBxyz")]
    [InlineData("client_secret=GOCSPX-abc", "GOCSPX-abc")]
    public void RemovesSecrets(string input, string secret)
    {
        var output = LogRedactor.Redact(input);
        Assert.DoesNotContain(secret, output);
    }

    [Fact]
    public void RemovesLongOpaqueTokens()
    {
        var token = new string('A', 30) + "bcdefghij0123456789_-";
        Assert.DoesNotContain(token, LogRedactor.Redact("valor " + token));
    }

    [Fact]
    public void MasksEmailAddresses()
    {
        var output = LogRedactor.Redact("Falha para joao.silva@example.com");
        Assert.DoesNotContain("joao.silva", output);
        Assert.Contains("example.com", output);
    }
}

public class PkceTests
{
    [Fact]
    public void Verifier_IsUrlSafeAndLongEnough()
    {
        var v = Pkce.CreateVerifier();
        Assert.InRange(v.Length, 43, 128);
        Assert.Matches("^[A-Za-z0-9_-]+$", v);
        Assert.NotEqual(v, Pkce.CreateVerifier());
    }

    [Fact]
    public void Challenge_MatchesRfc7636Example()
    {
        // RFC 7636 Appendix B.
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", Pkce.CreateChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
    }

    [Fact]
    public void ParseQuery_DecodesValues()
    {
        var q = LoopbackRedirectListener.ParseQuery("code=4%2F0Ab%2Bc&state=xyz&scope=a%20b");
        Assert.Equal("4/0Ab+c", q["code"]);
        Assert.Equal("xyz", q["state"]);
        Assert.Equal("a b", q["scope"]);
    }

    [Fact]
    public async Task Loopback_ReceivesRedirectAndIgnoresProbes()
    {
        using var listener = new LoopbackRedirectListener();
        var wait = listener.WaitForCallbackAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var favicon = await http.GetAsync($"http://127.0.0.1:{listener.Port}/favicon.ico");
        Assert.Equal(HttpStatusCode.NotFound, favicon.StatusCode);
        var page = await http.GetStringAsync($"http://127.0.0.1:{listener.Port}/?code=abc&state=s1");
        Assert.Contains(System.Net.WebUtility.HtmlEncode("Autorização concluída"), page);
        var query = await wait;
        Assert.Equal("abc", query["code"]);
        Assert.Equal("s1", query["state"]);
    }
}
