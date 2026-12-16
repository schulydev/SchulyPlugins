using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Schuly.Plugin.Moodle.Infrastructure
{
    public sealed record MicrosoftMoodleToken(string Token, string? SessionCookiesJson);

    /// <summary>SchulyMicrosoft's <c>POST api/moodle/token</c>: the user's stored Microsoft session in, a Moodle token and the rotated session out. Bodies are never logged.</summary>
    public class MicrosoftMoodleClient(IHttpClientFactory httpClientFactory, IConfiguration configuration)
    {
        public const string UserIdHeader = "X-Schuly-User-Id";
        public const string ExpiredMessage = "The Microsoft sign-in has expired. Sign in to Microsoft again.";

        private string? BaseUrl => configuration["MicrosoftApi:BaseUrl"];
        private string? ServiceKey => configuration["MicrosoftApi:ServiceKey"];
        private string ServiceKeyHeader => configuration["MicrosoftApi:ServiceKeyHeader"] ?? "X-Schuly-Service-Key";

        public bool Configured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ServiceKey);

        public virtual async Task<MicrosoftMoodleToken> TokenAsync(Guid userId, string site, string sessionCookiesJson, CancellationToken ct)
        {
            if (!Configured)
                throw new MoodleApiException("not_configured", "Signing in to Moodle with Microsoft is not set up on this server.");

            using var cookies = JsonDocument.Parse(sessionCookiesJson);
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/moodle/token") { Content = JsonContent.Create(new { site, session_cookies = cookies.RootElement }) };
            request.Headers.Add(ServiceKeyHeader, ServiceKey);
            request.Headers.Add(UserIdHeader, userId.ToString());

            var client = httpClientFactory.CreateClient();
            client.BaseAddress = new Uri(BaseUrl!.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(90);
            using var response = await client.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new MoodleSignInExpiredException(ExpiredMessage);
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                throw new MoodleApiException("not_microsoft", "This Moodle site does not sign in with Microsoft.");
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("SchulyMicrosoft could not sign in to Moodle.", null, response.StatusCode);

            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            var token = body.TryGetProperty("token", out var t) ? t.GetString() : null;
            if (string.IsNullOrEmpty(token))
                throw new HttpRequestException("SchulyMicrosoft returned no Moodle token.", null, HttpStatusCode.BadGateway);
            var rotated = body.TryGetProperty("session_cookies", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0 ? c.GetRawText() : null;
            return new MicrosoftMoodleToken(token, rotated);
        }
    }
}
