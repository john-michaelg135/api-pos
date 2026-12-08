using System.Net.Http.Headers;
using System.Net.Http.Json;
using Api.Contracts.Hrms;

namespace Infrastructures.Externals;

/// <summary>
/// Calls HRMS when a store or bazaar changes (POST {HRMS_API_BASE_URL}/api/pos/branches/changed),
/// with <c>Authorization: Bearer &lt;HRMS_API_KEY&gt;</c>, a fresh X-Correlation-ID and
/// X-Source-System: POS. With either setting missing the call is "off" and nothing goes out.
/// It never throws and never puts the key in a message, so a branch save can't fail on it.
/// </summary>
public class HrmsApiClient
{
    public const string BaseUrlSetting = "HRMS_API_BASE_URL";
    public const string KeySetting = "HRMS_API_KEY";
    public const string BranchesChangedPath = "api/pos/branches/changed";

    private readonly HttpClient _http;
    private readonly IConfiguration _configuration;

    public HrmsApiClient(HttpClient http, IConfiguration configuration)
    {
        _http = http;
        _configuration = configuration;
    }

    private string? BaseUrl => _configuration[BaseUrlSetting]?.Trim().TrimEnd('/');
    private string? Key => _configuration[KeySetting]?.Trim();

    /// <summary>True when both the HRMS address and the key are set.</summary>
    public bool IsConfigured =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out _) && !string.IsNullOrWhiteSpace(Key);

    /// <summary>Null when HRMS answered 2xx; otherwise a short reason to show the admin.</summary>
    public async Task<string?> NotifyBranchesChangedAsync(HrmsBranchesChangedRequest body, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) return "HRMS sync is not configured.";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/{BranchesChangedPath}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key);
            request.Headers.Add("X-Correlation-ID", Guid.NewGuid().ToString());
            request.Headers.Add("X-Source-System", "POS");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            // Buffered so the request carries a Content-Length rather than a chunked body.
            var content = JsonContent.Create(body);
            await content.LoadIntoBufferAsync(cancellationToken);
            request.Content = content;

            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode) return null;

            var status = (int)response.StatusCode;
            if (status == 401) return "HRMS refused the POS key (HTTP 401).";

            var detail = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            if (detail.Length > 200) detail = detail[..200];
            return $"HRMS answered HTTP {status}{(detail.Length == 0 ? "" : $": {detail}")}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return $"HRMS could not be reached ({ex.GetType().Name}).";
        }
    }
}
