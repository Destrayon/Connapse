using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Connapse.CustomSource.Example.Tests;

/// <summary>
/// The example checks the request signatures a deployment can send (RFC 9421): ECDSA P-256 labelled <c>connapse</c>
/// and ML-DSA-65 labelled <c>connapse-pq</c>, against a JSON Web Key Set.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Size", "Medium")]
public sealed class RequestSignatureTests : IDisposable
{
    private const string SearchBody = """{"subject":{"type":"user","id":"connapse-alice"},"action":{"name":"read"},"resource":{"type":"access_key","properties":{"scope":"eng"}},"page":{"token":"","limit":100}}""";
    private readonly ECDsa _ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly MLDsa? _pq = MLDsa.IsSupported ? MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65) : null;

    public void Dispose()
    {
        _ec.Dispose();
        _pq?.Dispose();
    }

    [Fact]
    public async Task Get_SignedWithEcdsa_WhenTheLabelIsConnapse_IsAccepted()
    {
        using ExampleServer server = Server("connapse");

        HttpResponseMessage response = await server.Client().SendAsync(Signed(HttpMethod.Get, "/v1/scopes"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Post_SignedWithMlDsa_WhenTheLabelIsConnapsePq_IsAcceptedOnlyWhereMlDsaIsAvailable()
    {
        using ExampleServer server = Server("connapse-pq");

        HttpResponseMessage response = await server.Client().SendAsync(Signed(HttpMethod.Post, "/access/v1/search/resource", SearchBody));

        // Without ML-DSA (OpenSSL before 3.5) the AKP key is skipped, so the request is refused, never let through.
        response.StatusCode.Should().Be(MLDsa.IsSupported ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unsigned_IsRefused()
    {
        using ExampleServer server = Server("connapse");

        HttpResponseMessage response = await server.Client().GetAsync("/v1/scopes");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WithoutSignatureKeys_UnsignedRequestsAreAccepted()
    {
        using ExampleServer server = new();

        HttpResponseMessage response = await server.Client().GetAsync("/v1/scopes");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SignedWithAnotherKey_IsRefused()
    {
        using ExampleServer server = Server("connapse");
        using ECDsa other = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        HttpResponseMessage response = await server.Client().SendAsync(Signed(HttpMethod.Get, "/v1/scopes", ec: other));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnOldSignature_IsRefused()
    {
        using ExampleServer server = Server("connapse");

        HttpResponseMessage response = await server.Client().SendAsync(
            Signed(HttpMethod.Get, "/v1/scopes", created: DateTimeOffset.UtcNow.AddMinutes(-10)));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AReusedNonce_IsRefused()
    {
        using ExampleServer server = Server("connapse");
        HttpClient client = server.Client();
        string nonce = Guid.NewGuid().ToString("N");

        HttpResponseMessage first = await client.SendAsync(Signed(HttpMethod.Get, "/v1/scopes", nonce: nonce));
        HttpResponseMessage second = await client.SendAsync(Signed(HttpMethod.Get, "/v1/scopes", nonce: nonce));

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AChangedBody_IsRefused()
    {
        using ExampleServer server = Server("connapse");
        HttpRequestMessage request = Signed(HttpMethod.Post, "/access/v1/search/resource", SearchBody);
        request.Content = new StringContent(SearchBody.Replace("eng", "ops"), Encoding.UTF8, "application/json");
        request.Content.Headers.TryAddWithoutValidation("Content-Digest", Digest(SearchBody));

        HttpResponseMessage response = await server.Client().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnotherUrl_IsRefused()
    {
        using ExampleServer server = Server("connapse");
        HttpRequestMessage request = Signed(HttpMethod.Get, "/v1/scopes");
        request.RequestUri = new Uri("http://localhost/v1/scopes/eng/changes");

        HttpResponseMessage response = await server.Client().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnEcdsaSignatureUnderTheConnapsePqLabel_IsRefused()
    {
        using ExampleServer server = Server("connapse-pq");
        var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/v1/scopes");
        var components = new List<(string Name, string Value)> { ("@method", "GET"), ("@target-uri", request.RequestUri!.AbsoluteUri) };
        string parameters = $"(\"@method\" \"@target-uri\");created={DateTimeOffset.UtcNow.ToUnixTimeSeconds()};keyid=\"ec-1\";nonce=\"{Guid.NewGuid():N}\";tag=\"connapse-custom-source\"";
        byte[] signature = _ec.SignData(Base(components, parameters), HashAlgorithmName.SHA256);
        request.Headers.TryAddWithoutValidation("Signature-Input", $"connapse-pq={parameters}");
        request.Headers.TryAddWithoutValidation("Signature", $"connapse-pq=:{Convert.ToBase64String(signature)}:");

        HttpResponseMessage response = await server.Client().SendAsync(request);

        // connapse-pq must be an ML-DSA signature; else a forger who can break ECDSA gets through.
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void AnUnknownSignatureLabel_StopsTheServer()
    {
        using ExampleServer server = Server("connapse-ec");

        Action act = () => server.Client();

        act.Should().Throw<Exception>().Where(e => e.ToString().Contains("signature_label"));
    }

    [Fact]
    public async Task ABodyWithoutContentLength_MustBeCovered()
    {
        using ExampleServer server = Server("connapse");
        HttpRequestMessage request = Signed(HttpMethod.Post, "/access/v1/search/resource");
        request.Content = new UnknownLengthContent(SearchBody);
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        HttpResponseMessage response = await server.Client().SendAsync(request);

        // An HTTP/2 body can come without Content-Length; the digest reads the body all the same.
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ABadKeyInTheSet_DoesNotStopTheGoodKeys()
    {
        using ExampleServer server = Server("connapse", extraKeys: [new { kid = "bad", kty = "EC", crv = "P-256", x = "!", y = "!" }, "not-an-object"]);

        HttpResponseMessage response = await server.Client().SendAsync(Signed(HttpMethod.Get, "/v1/scopes"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AFailedKeySetRead_KeepsTheCachedKeysAndIsTriedAgainOnlyAfterAMinute()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var handler = new SwitchingHandler(Jwks());
        var keys = new SignatureKeySet(
            ExampleServer.DefaultConfig() with { SignatureKeys = "https://keys.test/jwks.json" },
            new SingleClientFactory(handler), clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<SignatureKeySet>.Instance);

        (await keys.FindAsync("ec-1", CancellationToken.None)).Should().NotBeNull();
        handler.Fail = true;
        clock.Now += TimeSpan.FromMinutes(11);

        (await keys.FindAsync("ec-1", CancellationToken.None)).Should().NotBeNull("the cached key stays in use");
        (await keys.FindAsync("ec-1", CancellationToken.None)).Should().NotBeNull();
        (await keys.FindAsync("unknown", CancellationToken.None)).Should().BeNull();
        handler.Reads.Should().Be(2, "a failed read is not tried again within a minute");

        clock.Now += TimeSpan.FromMinutes(1);
        await keys.FindAsync("ec-1", CancellationToken.None);
        handler.Reads.Should().Be(3);
    }

    [Fact]
    public async Task AKeySetWithoutAKeysArray_KeepsTheCachedKeys_ButAnEmptyArrayRemovesThem()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var handler = new SwitchingHandler(Jwks());
        var keys = new SignatureKeySet(
            ExampleServer.DefaultConfig() with { SignatureKeys = "https://keys.test/jwks.json" },
            new SingleClientFactory(handler), clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<SignatureKeySet>.Instance);
        (await keys.FindAsync("ec-1", CancellationToken.None)).Should().NotBeNull();

        handler.Jwks = """{"error":"maintenance"}""";
        clock.Now += TimeSpan.FromMinutes(11);
        (await keys.FindAsync("ec-1", CancellationToken.None)).Should().NotBeNull("an answer without \"keys\" is a failed read");

        handler.Jwks = """{"keys":[]}""";
        clock.Now += TimeSpan.FromMinutes(11);
        (await keys.FindAsync("ec-1", CancellationToken.None)).Should().BeNull("an empty key set removes every key");
        handler.Reads.Should().Be(3);
    }

    [Theory]
    [InlineData("http://keys.example/jwks.json", true)]
    [InlineData("http://localhost:8080/jwks.json", false)]
    [InlineData("https://keys.example/jwks.json", false)]
    public void APlainHttpKeySet_StopsTheServer_ExceptOnLocalhost(string source, bool refused)
    {
        using var server = new ExampleServer(ExampleServer.DefaultConfig() with { SignatureKeys = source });

        Action act = () => server.Client();

        if (refused)
            act.Should().Throw<Exception>().Where(e => e.ToString().Contains("signature_keys"));
        else
            act.Should().NotThrow();
    }

    [Fact]
    public async Task AnEscapedPath_IsVerifiedAsItCameOnTheWire()
    {
        string keysFile = Path.Combine(Path.GetTempPath(), $"connapse-keys-{Guid.NewGuid():N}.json");
        File.WriteAllText(keysFile, Jwks());
        // Kestrel listens on a free port; the public address makes the signed URL independent of it.
        using var server = new ExampleServer(
            ExampleServer.DefaultConfig() with { SignatureKeys = keysFile, SignatureLabel = "connapse", PublicBaseUrl = "http://localhost" },
            kestrel: true);
        HttpRequestMessage request = Signed(HttpMethod.Get, "/v1/scopes/eng%2Bops/changes");
        request.RequestUri!.OriginalString.Should().Contain("%2B");
        // Send to Kestrel's own port. The signed URL keeps the public address, which the server verifies against.
        HttpClient client = server.Client();
        string address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.Single().TrimEnd('/');
        address.Should().NotEndWith(":80");
        request.RequestUri = new Uri(address + "/v1/scopes/eng%2Bops/changes");

        HttpResponseMessage response = await client.SendAsync(request);

        // The scope does not exist, so the endpoint answers; the signature over "eng%2Bops" must verify.
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
        // The same request without a signature reaches the same server and is refused.
        HttpResponseMessage unsigned = await client.GetAsync(request.RequestUri);
        unsigned.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnEmptyBody_WithTheDigestOfZeroBytes_IsAccepted_AndWithAnotherDigestIsRefused()
    {
        using ExampleServer server = Server("connapse");

        HttpResponseMessage good = await server.Client().SendAsync(Signed(HttpMethod.Post, "/access/v1/search/resource", ""));
        HttpRequestMessage bad = Signed(HttpMethod.Post, "/access/v1/search/resource", "", digest: Digest("{}"));
        HttpResponseMessage refused = await server.Client().SendAsync(bad);

        good.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ABodyOverTheLimit_IsRefusedWith413()
    {
        using ExampleServer server = Server("connapse");
        string body = new('a', RequestSignatureMiddleware.MaxBodyBytes + 1);

        HttpResponseMessage response = await server.Client().SendAsync(Signed(HttpMethod.Post, "/access/v1/search/resource", body));

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task ABodyOverTheLimitWithoutContentLength_IsRefusedWith413()
    {
        using ExampleServer server = Server("connapse");
        string body = new('a', RequestSignatureMiddleware.MaxBodyBytes + 1);
        HttpRequestMessage request = Signed(HttpMethod.Post, "/access/v1/search/resource", body);
        request.Content = new UnknownLengthContent(body);
        request.Content.Headers.TryAddWithoutValidation("Content-Digest", Digest(body));

        HttpResponseMessage response = await server.Client().SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    private ExampleServer Server(string label, object[]? extraKeys = null)
    {
        string keysFile = Path.Combine(Path.GetTempPath(), $"connapse-keys-{Guid.NewGuid():N}.json");
        File.WriteAllText(keysFile, Jwks(extraKeys));
        return new ExampleServer(ExampleServer.DefaultConfig() with { SignatureKeys = keysFile, SignatureLabel = label });
    }

    private string Jwks(object[]? extraKeys = null)
    {
        ECParameters p = _ec.ExportParameters(false);
        var keys = new List<object>(extraKeys ?? [])
        {
            new { kty = "EC", crv = "P-256", kid = "ec-1", use = "sig", alg = "ES256", x = B64Url(p.Q.X!), y = B64Url(p.Q.Y!) },
        };
        if (_pq is not null)
            keys.Add(new { kty = "AKP", kid = "pq-1", use = "sig", alg = "ML-DSA-65", pub = B64Url(_pq.ExportMLDsaPublicKey()) });
        else // A key this host cannot use; the example must skip it.
            keys.Add(new { kty = "AKP", kid = "pq-1", use = "sig", alg = "ML-DSA-65", pub = B64Url(new byte[1952]) });
        return JsonSerializer.Serialize(new { keys });
    }

    /// <summary>Signs as a deployment does: <c>connapse-pq</c> first (when ML-DSA is available), then <c>connapse</c>.</summary>
    private HttpRequestMessage Signed(
        HttpMethod method, string path, string? body = null, ECDsa? ec = null, DateTimeOffset? created = null, string? nonce = null,
        string? digest = null)
    {
        var request = new HttpRequestMessage(method, "http://localhost" + path);
        var components = new List<(string Name, string Value)>
        {
            ("@method", method.Method),
            ("@target-uri", request.RequestUri!.AbsoluteUri),
        };
        if (body is not null)
        {
            digest ??= Digest(body);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            request.Content.Headers.TryAddWithoutValidation("Content-Digest", digest);
            components.Add(("content-digest", digest));
        }

        string covered = "(" + string.Join(' ', components.Select(c => $"\"{c.Name}\"")) + ")";
        long time = (created ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        nonce ??= Guid.NewGuid().ToString("N");
        string ecParams = $"{covered};created={time};keyid=\"ec-1\";alg=\"ecdsa-p256-sha256\";nonce=\"{nonce}\";tag=\"connapse-custom-source\"";
        byte[] ecSig = (ec ?? _ec).SignData(Base(components, ecParams), HashAlgorithmName.SHA256);

        string input = $"connapse={ecParams}";
        string signature = $"connapse=:{Convert.ToBase64String(ecSig)}:";
        if (_pq is not null)
        {
            string pqParams = $"{covered};created={time};keyid=\"pq-1\";nonce=\"{nonce}\";tag=\"connapse-custom-source\"";
            byte[] pqSig = _pq.SignData(Base(components, pqParams));
            input = $"connapse-pq={pqParams}, {input}";
            signature = $"connapse-pq=:{Convert.ToBase64String(pqSig)}:, {signature}";
        }
        request.Headers.TryAddWithoutValidation("Signature-Input", input);
        request.Headers.TryAddWithoutValidation("Signature", signature);
        return request;
    }

    private static byte[] Base(List<(string Name, string Value)> components, string parameters) =>
        Encoding.ASCII.GetBytes(string.Concat(components.Select(c => $"\"{c.Name}\": {c.Value}\n")) + "\"@signature-params\": " + parameters);

    private static string Digest(string body) => $"sha-256=:{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(body)))}:";

    private static string B64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A body whose length is not known in advance, so no <c>Content-Length</c> is sent.</summary>
    private sealed class UnknownLengthContent(string text) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class SwitchingHandler(string jwks) : HttpMessageHandler
    {
        public bool Fail { get; set; }

        public string Jwks { get; set; } = jwks;

        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Fail
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Jwks) });
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
