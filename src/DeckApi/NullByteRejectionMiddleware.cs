using System.Text.Json;
using System.Text.Unicode;

namespace DeckApi;

/// <summary>
/// Rejects text PostgreSQL cannot store with 400 Bad Request, before a handler reads it: NUL (<c>\0</c> / <c>%00</c> / JSON
/// <c>\u0000</c>) in paths, query parameters and JSON bodies, and invalid Unicode (broken UTF-8, lone surrogates) in bodies.
/// </summary>
public sealed class NullByteRejectionMiddleware(RequestDelegate next)
{
    private static readonly JsonReaderOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    public async Task InvokeAsync(HttpContext context)
    {
        if (HasNullInPathOrQuery(context.Request) || await HasNullInBodyAsync(context))
        {
            await Problems.BadRequest("Null bytes and invalid Unicode are not allowed.").ExecuteAsync(context);
            return;
        }

        await next(context);
    }

    private static bool HasNullInPathOrQuery(HttpRequest request)
    {
        if (request.Path.Value is { Length: > 0 } path && path.Contains('\0'))
            return true;

        foreach (var (key, values) in request.Query)
        {
            if (key.Contains('\0'))
                return true;

            foreach (var value in values)
            {
                if (value is not null && value.Contains('\0'))
                    return true;
            }
        }

        return false;
    }

    private static async Task<bool> HasNullInBodyAsync(HttpContext context)
    {
        var request = context.Request;
        var mayHaveBody = request.ContentLength is > 0
            || request.Headers.ContainsKey("Transfer-Encoding")
            || HttpMethods.IsPost(request.Method)
            || HttpMethods.IsPut(request.Method)
            || HttpMethods.IsPatch(request.Method);

        if (!mayHaveBody || !request.Body.CanRead)
            return false;

        request.EnableBuffering();
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, context.RequestAborted);
        request.Body.Position = 0;

        if (buffer.Length == 0)
            return false;

        var span = buffer.TryGetBuffer(out var segment)
            ? segment.AsSpan()
            : buffer.ToArray().AsSpan();

        return ContainsInvalidText(span);
    }

    internal static bool ContainsInvalidText(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IndexOf((byte)0) >= 0 || !Utf8.IsValid(utf8))
            return true;

        // Fast path: in valid UTF-8, only \uXXXX escapes can decode to U+0000 or to a lone surrogate.
        if (utf8.IndexOf("\\u"u8) < 0)
            return false;

        try
        {
            var reader = new Utf8JsonReader(utf8, JsonOptions);
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
                {
                    if (reader.GetString()?.Contains('\0') == true)
                        return true;
                }
            }
        }
        catch (InvalidOperationException)
        {
            // An escape that is half of a surrogate pair ("\ud800"): GetString() throws, and so would any handler reading it.
            return true;
        }
        catch (JsonException)
        {
            // Malformed JSON: let the endpoint's JSON parser report its normal 400 syntax error.
        }

        return false;
    }
}
