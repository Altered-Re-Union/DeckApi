using System.Text.Json;

namespace DeckApi;

/// <summary>
/// Rejects NUL bytes (<c>\0</c> / <c>%00</c> / JSON <c>\u0000</c>) in paths, query parameters, and
/// JSON request bodies with 400 Bad Request before handlers hit PostgreSQL (which rejects NUL with 22021).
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
            await Problems.BadRequest("Null bytes are not allowed.").ExecuteAsync(context);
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

        return ContainsNullInJsonPayload(span);
    }

    internal static bool ContainsNullInJsonPayload(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IndexOf((byte)0) >= 0)
            return true;

        // Fast path: in JSON, only \uXXXX escapes can decode to U+0000 when no raw 0x00 byte is present.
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
        catch (JsonException)
        {
            // Malformed JSON: let the endpoint's JSON parser report its normal 400 syntax error.
        }

        return false;
    }
}
