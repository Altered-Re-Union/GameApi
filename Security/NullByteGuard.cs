using System.Buffers;
using System.Text.Json;
using System.Text.Unicode;

namespace GameApi.Security;

/// <summary>
/// Rejects text PostgreSQL cannot store with HTTP 400, before a handler reads it: NUL (<c>\0</c> / <c>%00</c> / JSON
/// <c>\u0000</c>) in paths, route values, query strings and JSON bodies, and invalid Unicode (broken UTF-8, lone
/// surrogates) in JSON bodies. Binary and multipart bodies are left untouched.
/// </summary>
public static class NullByteGuard
{
    public static async Task InvokeAsync(HttpContext httpContext, RequestDelegate next)
    {
        if (HasUrlNullByte(httpContext.Request))
        {
            await WriteBadRequestAsync(httpContext);
            return;
        }

        if (IsJsonContentType(httpContext.Request.ContentType))
        {
            httpContext.Request.EnableBuffering();
            byte[] bodyBytes;
            try
            {
                using var buffer = new MemoryStream();
                await httpContext.Request.Body.CopyToAsync(buffer, httpContext.RequestAborted);
                bodyBytes = buffer.ToArray();
            }
            catch (BadHttpRequestException ex)
            {
                httpContext.Response.StatusCode = ex.StatusCode;
                return;
            }
            finally
            {
                if (httpContext.Request.Body.CanSeek)
                {
                    httpContext.Request.Body.Position = 0;
                }
            }

            if (ContainsInvalidText(bodyBytes))
            {
                await WriteBadRequestAsync(httpContext);
                return;
            }
        }

        await next(httpContext);
    }

    internal static bool HasUrlNullByte(HttpRequest request)
    {
        if (request.Path.Value is { } path && path.Contains('\0'))
        {
            return true;
        }

        foreach (var (_, value) in request.RouteValues)
        {
            if (value is string s && s.Contains('\0'))
            {
                return true;
            }
        }

        foreach (var (key, values) in request.Query)
        {
            if (key.Contains('\0'))
            {
                return true;
            }

            foreach (var value in values)
            {
                if (value is not null && value.Contains('\0'))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var mediaType = contentType.AsSpan();
        var semicolon = mediaType.IndexOf(';');
        if (semicolon >= 0)
        {
            mediaType = mediaType[..semicolon];
        }

        mediaType = mediaType.Trim();
        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || (mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase)
                && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool ContainsInvalidText(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
        {
            return false;
        }

        if (utf8Json.IndexOf((byte)0) >= 0 || !Utf8.IsValid(utf8Json))
        {
            return true;
        }

        try
        {
            var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName
                    && reader.ValueIsEscaped
                    && reader.GetString() is { } text
                    && text.Contains('\0'))
                {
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
            // Malformed JSON is handled downstream by the endpoint's own 400 response.
            return false;
        }

        return false;
    }

    private static Task WriteBadRequestAsync(HttpContext httpContext) =>
        Results.BadRequest(new { error = "Null bytes and invalid Unicode are not allowed in request input." }).ExecuteAsync(httpContext);
}
