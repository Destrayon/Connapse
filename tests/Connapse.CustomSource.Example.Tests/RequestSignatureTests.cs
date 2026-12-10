using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;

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

    private ExampleServer Server(string label)
    {
        string keysFile = Path.Combine(Path.GetTempPath(), $"connapse-keys-{Guid.NewGuid():N}.json");
        File.WriteAllText(keysFile, Jwks());
        return new ExampleServer(ExampleServer.DefaultConfig() with { SignatureKeys = keysFile, SignatureLabel = label });
    }

    private string Jwks()
    {
        ECParameters p = _ec.ExportParameters(false);
        var keys = new List<object>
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
        HttpMethod method, string path, string? body = null, ECDsa? ec = null, DateTimeOffset? created = null, string? nonce = null)
    {
        var request = new HttpRequestMessage(method, "http://localhost" + path);
        var components = new List<(string Name, string Value)>
        {
            ("@method", method.Method),
            ("@target-uri", request.RequestUri!.AbsoluteUri),
        };
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            request.Content.Headers.TryAddWithoutValidation("Content-Digest", Digest(body));
            components.Add(("content-digest", Digest(body)));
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
}
