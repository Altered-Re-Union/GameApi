using System.Buffers;
using System.Text.Json;

namespace GameApi.Security;

/// <summary>
/// Rejects NUL bytes (<c>\0</c> / <c>%00</c> / JSON <c>\u0000</c>) in request paths, route values,
/// query strings, and JSON request bodies with HTTP 400 before handlers touch PostgreSQL (which rejects
/// NUL in UTF-8 text/JSONB with SQLSTATE 22021/22P05). Binary and multipart bodies are left untouched.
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

            if (ContainsNullByteInJson(bodyBytes))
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

    internal static bool ContainsNullByteInJson(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
        {
            return false;
        }

        if (utf8Json.IndexOf((byte)0) >= 0)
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
        catch (JsonException)
        {
            // Malformed JSON is handled downstream by the endpoint's own 400 response.
            return false;
        }

        return false;
    }

    private static Task WriteBadRequestAsync(HttpContext httpContext) =>
        Results.BadRequest(new { error = "Null bytes are not allowed in request input." }).ExecuteAsync(httpContext);
}
