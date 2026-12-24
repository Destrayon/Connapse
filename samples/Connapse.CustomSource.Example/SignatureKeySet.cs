using System.Security.Cryptography;
using System.Text.Json;

namespace Connapse.CustomSource.Example;

/// <summary>One public key from the deployment's key set: ECDSA P-256 (<c>kty: EC</c>) or ML-DSA-65 (<c>kty: AKP</c>).</summary>
public sealed class SignatureKey : IDisposable
{
    private readonly ECDsa? _ec;
    private readonly MLDsa? _pq;

    private SignatureKey(string keyId, ECDsa? ec, MLDsa? pq) => (KeyId, _ec, _pq) = (keyId, ec, pq);

    public string KeyId { get; }

    /// <summary>True for an ML-DSA-65 key, false for an ECDSA P-256 key.</summary>
    public bool IsMlDsa => _pq is not null;

    /// <summary>
    /// Verifies <paramref name="signature"/> over <paramref name="signatureBase"/>. The key decides the algorithm. An
    /// <c>alg</c> parameter in the request, when there is one, must agree with the key.
    /// </summary>
    public bool Verify(byte[] signatureBase, byte[] signature, string? alg)
    {
        if (_ec is not null)
            return alg is null or "ecdsa-p256-sha256"
                && _ec.VerifyData(signatureBase, signature, HashAlgorithmName.SHA256);
        return alg is null && _pq!.VerifyData(signatureBase, signature);
    }

    /// <summary>
    /// The key in a JWK, or null for a key type, curve or algorithm this example does not accept, and for a key it
    /// cannot read. One bad key does not stop the other keys in the set.
    /// </summary>
    public static SignatureKey? FromJwk(JsonElement jwk)
    {
        if (jwk.ValueKind != JsonValueKind.Object)
            return null;
        string? keyId = Text(jwk, "kid");
        if (string.IsNullOrEmpty(keyId))
            return null;
        string? kty = Text(jwk, "kty");
        string? alg = Text(jwk, "alg");

        try
        {
            if (kty == "EC" && alg is null or "ES256" && Text(jwk, "crv") == "P-256"
                && Text(jwk, "x") is { } x && Text(jwk, "y") is { } y)
            {
                return new SignatureKey(keyId, ECDsa.Create(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = Base64UrlDecode(x), Y = Base64UrlDecode(y) },
                }), null);
            }

            // ML-DSA needs OpenSSL 3.5 or later on Linux; without it the key is skipped, not trusted.
            if (kty == "AKP" && alg == "ML-DSA-65" && MLDsa.IsSupported && Text(jwk, "pub") is { } pub)
                return new SignatureKey(keyId, null, MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, Base64UrlDecode(pub)));
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException)
        {
            // A key with bad bytes is skipped, not trusted.
        }

        return null;
    }

    /// <summary>The member's value when it is a JSON string, else null.</summary>
    private static string? Text(JsonElement jwk, string name) =>
        jwk.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public void Dispose()
    {
        _ec?.Dispose();
        _pq?.Dispose();
    }

    private static byte[] Base64UrlDecode(string value)
    {
        string padded = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '='));
    }
}

/// <summary>
/// The deployment's public keys, read from <see cref="ExampleConfig.SignatureKeys"/>: an <c>https://</c> or
/// <c>http://</c> URL of a JSON Web Key Set, or a path to a local copy. A URL is read again after ten minutes, and at
/// once (at most every minute) when a request names a key ID the set does not have, so a key rotation needs no restart.
/// </summary>
public sealed class SignatureKeySet(ExampleConfig config, IHttpClientFactory httpClients, TimeProvider time, ILogger<SignatureKeySet> logger)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MinRefresh = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, SignatureKey> _keys = [];
    private DateTimeOffset _readAt = DateTimeOffset.MinValue;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;

    public async Task<SignatureKey?> FindAsync(string keyId, CancellationToken ct)
    {
        if (!MayRead(out SignatureKey? key, keyId))
            return key;

        await _gate.WaitAsync(ct);
        try
        {
            if (MayRead(out _, keyId))
            {
                _keys = Parse(await ReadAsync(ct));
                _readAt = time.GetUtcNow();
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Keep the keys we have; a failed read is tried again after a minute, not on each request.
            logger.LogWarning(e, "Could not read the signature key set.");
            _retryAfter = time.GetUtcNow() + MinRefresh;
        }
        finally
        {
            _gate.Release();
        }
        return _keys.GetValueOrDefault(keyId);
    }

    /// <summary>
    /// False when the cached set must be used: the key is known and the set is less than ten minutes old, the set was
    /// read less than a minute ago, or a failed read was less than a minute ago.
    /// </summary>
    private bool MayRead(out SignatureKey? key, string keyId)
    {
        DateTimeOffset now = time.GetUtcNow();
        bool known = _keys.TryGetValue(keyId, out key);
        if (known && now - _readAt < MaxAge)
            return false;
        return now - _readAt >= MinRefresh && now >= _retryAfter;
    }

    private async Task<string> ReadAsync(CancellationToken ct)
    {
        string source = config.SignatureKeys!;
        if (source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return await httpClients.CreateClient(nameof(SignatureKeySet)).GetStringAsync(source, ct);
        return await File.ReadAllTextAsync(source, ct);
    }

    private static Dictionary<string, SignatureKey> Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        // A document without a "keys" array is a failed read (an error page, a proxy answer), so the cached keys stay.
        // An empty "keys" array is a real key set and removes every key.
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("keys", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
            throw new JsonException("The signature key set has no \"keys\" array.");
        var keys = new Dictionary<string, SignatureKey>(StringComparer.Ordinal);
        foreach (JsonElement jwk in list.EnumerateArray())
            if (SignatureKey.FromJwk(jwk) is { } key)
                keys.TryAdd(key.KeyId, key);
        return keys;
    }
}
