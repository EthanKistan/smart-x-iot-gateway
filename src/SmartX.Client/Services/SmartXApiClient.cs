using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Components.Forms;
using SmartX.Core.Contracts;

namespace SmartX.Client.Services;

/// <summary>
/// The only place the client talks to the gateway. Calls return a result rather than
/// throwing, so an API outage degrades one panel instead of unmounting the render tree.
/// </summary>
public sealed class SmartXApiClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public string BaseAddress => http.BaseAddress?.ToString() ?? "(unset)";

    public async Task<ApiResult<T>> GetAsync<T>(string url, CancellationToken token = default)
    {
        try
        {
            var response = await http.GetAsync(url, token);
            return await ReadAsync<T>(response, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ApiResult<T>.Fail(Unreachable(ex));
        }
    }

    public async Task<ApiResult<TResponse>> PostAsync<TRequest, TResponse>(
        string url, TRequest body, CancellationToken token = default)
    {
        try
        {
            var response = await http.PostAsJsonAsync(url, body, Json, token);
            return await ReadAsync<TResponse>(response, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ApiResult<TResponse>.Fail(Unreachable(ex));
        }
    }

    public async Task<ApiResult<TResponse>> PutAsync<TRequest, TResponse>(
        string url, TRequest body, CancellationToken token = default)
    {
        try
        {
            var response = await http.PutAsJsonAsync(url, body, Json, token);
            return await ReadAsync<TResponse>(response, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ApiResult<TResponse>.Fail(Unreachable(ex));
        }
    }

    public async Task<ApiResult<bool>> DeleteAsync(string url, CancellationToken token = default)
    {
        try
        {
            var response = await http.DeleteAsync(url, token);
            return response.IsSuccessStatusCode
                ? ApiResult<bool>.Ok(true)
                : ApiResult<bool>.Fail($"The gateway returned {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ApiResult<bool>.Fail(Unreachable(ex));
        }
    }

    /// <summary>
    /// Multipart upload. The browser stream goes straight into the content, so the file is
    /// never materialised as a byte array inside the WebAssembly heap.
    /// </summary>
    public async Task<ApiResult<AttachmentDto>> UploadAttachmentAsync(
        string macAddress, IBrowserFile file, long maxBytes, CancellationToken token = default)
    {
        try
        {
            using var content = new MultipartFormDataContent();
            var stream = file.OpenReadStream(maxBytes, token);
            var streamContent = new StreamContent(stream);
            streamContent.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue(
                    string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType);

            content.Add(streamContent, "file", file.Name);

            var response = await http.PostAsync($"api/sensors/{macAddress}/attachments", content, token);
            return await ReadAsync<AttachmentDto>(response, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ApiResult<AttachmentDto>.Fail(Unreachable(ex));
        }
    }

    private static async Task<ApiResult<T>> ReadAsync<T>(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode)
        {
            var value = await response.Content.ReadFromJsonAsync<T>(Json, token);
            return value is null
                ? ApiResult<T>.Fail("The gateway returned an empty body.")
                : ApiResult<T>.Ok(value);
        }

        var raw = await response.Content.ReadAsStringAsync(token);
        return ApiResult<T>.Fail(Describe(response, raw));
    }

    private static string Describe(HttpResponseMessage response, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return $"The gateway returned {(int)response.StatusCode}.";

        try
        {
            using var document = JsonDocument.Parse(raw);

            if (document.RootElement.TryGetProperty("error", out var error))
            {
                return error.GetString() ?? raw;
            }

            // Validation problem details: flatten the per-field messages into one line.
            if (document.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Object)
            {
                var messages = errors.EnumerateObject()
                    .SelectMany(p => p.Value.EnumerateArray().Select(v => v.GetString()))
                    .Where(m => !string.IsNullOrWhiteSpace(m));

                var joined = string.Join(" ", messages);
                if (!string.IsNullOrWhiteSpace(joined)) return joined;
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body.
        }

        return raw.Length > 300 ? raw[..300] : raw;
    }

    private static string Unreachable(Exception ex) =>
        $"Could not reach the Smart-X gateway. Is the API running? ({ex.Message})";
}

public readonly record struct ApiResult<T>(bool Succeeded, T? Value, string? Error)
{
    public static ApiResult<T> Ok(T value) => new(true, value, null);
    public static ApiResult<T> Fail(string error) => new(false, default, error);
}
