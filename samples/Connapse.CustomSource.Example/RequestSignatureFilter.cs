using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Extensions;

namespace Connapse.CustomSource.Example;

/// <summary>
/// Refuses a request that has no valid HTTP Message Signature (RFC 9421) from the Connapse deployment, when
/// <see cref="ExampleConfig.SignatureKeys"/> is set. A deployment that signs its requests sends one or more labelled
/// signatures in <c>Signature-Input</c> and <c>Signature</c>, and publishes the public keys as a JSON Web Key Set.
/// This filter checks the one signature named by <see cref="ExampleConfig.SignatureLabel"/>: <c>connapse-pq</c>
/// (ML-DSA-65, safe against a quantum computer) or <c>connapse</c> (ECDSA P-256). It ignores the other labels.
/// </summary>
/// <remarks>
/// The checks: the covered components include the method, the full URL and, when there is a body, a
/// <c>Content-Digest</c> that matches the body; the tag is <c>connapse-custom-source</c>; the signature is not older
/// than <see cref="ExampleConfig.SignatureMaxAgeSeconds"/>; the nonce was not seen before; and the signature verifies
/// with the key the <c>keyid</c> names. The key type selects the algorithm, never the request.
/// </remarks>
public sealed class RequestSignatureFilter(
    ExampleConfig config, SignatureKeySet keys, TimeProvider time, ILogger<RequestSignatureFilter> logger) : IEndpointFilter
{
    public const string Tag = "connapse-custom-source";
    private const string Refusal = "Missing or invalid request signature.";
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> SeenNonces = new();

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (string.IsNullOrWhiteSpace(config.SignatureKeys))
            return await next(context);

        string? problem = await ProblemAsync(context.HttpContext);
        if (problem is null)
            return await next(context);

        logger.LogWarning("Refused a request: {Problem}", problem);
        return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: Refusal);
    }

    private async Task<string?> ProblemAsync(HttpContext http)
    {
        HttpRequest request = http.Request;
        string label = config.SignatureLabel;
        if (!Dictionary(request.Headers["Signature-Input"].ToString()).TryGetValue(label, out string? parameters)
            || !Dictionary(request.Headers["Signature"].ToString()).TryGetValue(label, out string? signatureItem))
            return $"no signature labelled {label}";
        if (!signatureItem.StartsWith(':') || !signatureItem.EndsWith(':') || signatureItem.Length < 2)
            return "the signature is not a byte sequence";

        int close = parameters.IndexOf(')');
        if (!parameters.StartsWith('(') || close < 0)
            return "Signature-Input has no component list";
        string[] covered = parameters[1..close].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(c => c.Trim('"')).ToArray();
        Dictionary<string, string> named = Parameters(parameters[(close + 1)..]);

        if (!named.TryGetValue("tag", out string? tag) || tag != Tag)
            return "wrong tag";
        if (!named.TryGetValue("keyid", out string? keyId))
            return "no keyid";
        if (!named.TryGetValue("created", out string? createdText) || !long.TryParse(createdText, out long created))
            return "no created time";
        DateTimeOffset now = time.GetUtcNow();
        DateTimeOffset createdAt = DateTimeOffset.FromUnixTimeSeconds(created);
        if (createdAt > now + ClockSkew || createdAt < now - TimeSpan.FromSeconds(config.SignatureMaxAgeSeconds))
            return "the signature is too old or from the future";
        if (!named.TryGetValue("nonce", out string? nonce))
            return "no nonce";

        string? body = await DigestAsync(request);
        if (!covered.Contains("@method") || !covered.Contains("@target-uri") || (body is not null && !covered.Contains("content-digest")))
            return "the signature does not cover the method, the URL and the body";

        var lines = new StringBuilder();
        foreach (string component in covered)
        {
            string? value = component switch
            {
                "@method" => request.Method.ToUpperInvariant(),
                "@target-uri" => TargetUri(request),
                "content-digest" => request.Headers["Content-Digest"].ToString() is { Length: > 0 } d && d == body ? d : null,
                _ => null,
            };
            if (value is null)
                return "a covered component is missing, unknown or does not match";
            lines.Append('"').Append(component).Append("\": ").Append(value).Append('\n');
        }
        lines.Append("\"@signature-params\": ").Append(parameters);

        byte[] signatureBase = Encoding.ASCII.GetBytes(lines.ToString());
        byte[] signature;
        try { signature = Convert.FromBase64String(signatureItem[1..^1]); }
        catch (FormatException) { return "the signature is not base64"; }

        SignatureKey? key = await keys.FindAsync(keyId, http.RequestAborted);
        if (key is null)
            return "no published key has that keyid";
        if (!key.Verify(signatureBase, signature, named.GetValueOrDefault("alg")))
            return "the signature does not verify";

        // Only a verified nonce is remembered, so a forged request can't use up a real one.
        Forget(now);
        if (!SeenNonces.TryAdd(nonce, createdAt + TimeSpan.FromSeconds(config.SignatureMaxAgeSeconds) + ClockSkew))
            return "the nonce was used before";
        return null;
    }

    /// <summary>The URL Connapse called: <see cref="ExampleConfig.PublicBaseUrl"/> when this server is behind a proxy.</summary>
    private string TargetUri(HttpRequest request) =>
        config.PublicBaseUrl is { Length: > 0 } baseUrl
            ? new Uri(baseUrl.TrimEnd('/') + request.PathBase + request.Path + request.QueryString).AbsoluteUri
            : new Uri(request.GetEncodedUrl()).AbsoluteUri;

    /// <summary>The body's <c>sha-256</c> digest in <c>Content-Digest</c> form, or null when there is no body.</summary>
    private static async Task<string?> DigestAsync(HttpRequest request)
    {
        if (request.ContentLength is null or 0 && !request.Headers.ContainsKey("Transfer-Encoding"))
            return null;
        request.Body.Position = 0;
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer);
        request.Body.Position = 0;
        return $"sha-256=:{Convert.ToBase64String(SHA256.HashData(buffer.ToArray()))}:";
    }

    private static void Forget(DateTimeOffset now)
    {
        if (SeenNonces.Count < 10_000)
            return;
        foreach (var (nonce, until) in SeenNonces)
            if (until < now)
                SeenNonces.TryRemove(nonce, out _);
    }

    /// <summary>The members of a Structured Fields dictionary (RFC 8941), label to raw value.</summary>
    public static Dictionary<string, string> Dictionary(string header)
    {
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string member in SplitOutside(header, ','))
        {
            int equals = member.IndexOf('=');
            if (equals > 0)
                members.TryAdd(member[..equals].Trim(), member[(equals + 1)..].Trim());
        }
        return members;
    }

    private static Dictionary<string, string> Parameters(string text)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string parameter in SplitOutside(text, ';'))
        {
            int equals = parameter.IndexOf('=');
            if (equals > 0)
                parameters.TryAdd(parameter[..equals].Trim(), parameter[(equals + 1)..].Trim().Trim('"'));
        }
        return parameters;
    }

    /// <summary>Splits on <paramref name="separator"/> where it is not inside quotes or parentheses.</summary>
    private static IEnumerable<string> SplitOutside(string text, char separator)
    {
        int depth = 0, start = 0;
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && (i == 0 || text[i - 1] != '\\')) quoted = !quoted;
            else if (!quoted && c == '(') depth++;
            else if (!quoted && c == ')') depth--;
            else if (!quoted && depth == 0 && c == separator)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }
        if (start < text.Length)
            yield return text[start..];
    }
}
