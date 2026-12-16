using System.Net.Http.Json;
using System.Text.Json;
using Schuly.Plugin.Shared;

namespace Schuly.Plugin.Moodle.Infrastructure
{
    /// <summary>Moodle's mobile web service (<c>webservice/rest/server.php</c>) and password login (<c>login/token.php</c>). Sites come from the operator's list; the guarded client refuses non-public addresses.</summary>
    public class MoodleApiClient
    {
        public const string Service = "moodle_mobile_app";
        private readonly HttpClient http;

        public MoodleApiClient() : this(GuardedHttp.Create(timeoutSeconds: 30)) { }

        internal MoodleApiClient(HttpClient http) => this.http = http;

        /// <summary>The token for a username and password, or null when Moodle says they are wrong. The password is sent to the site once and kept nowhere.</summary>
        public virtual async Task<string?> LoginAsync(string site, string username, string password, CancellationToken ct)
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = username, ["password"] = password, ["service"] = Service });
            using var response = await http.PostAsync($"{site}/login/token.php", content, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("token", out var token) && token.GetString() is { Length: > 0 } value)
                return value;
            var code = Str(body, "errorcode");
            if (code is "invalidlogin" or "usernotfound")
                return null;
            throw new MoodleApiException(code ?? "login_failed", Str(body, "error") ?? "Moodle refused the sign-in.");
        }

        /// <summary>Calls a web service function. Array parameters use Moodle's form names, e.g. <c>courseids[0]</c>.</summary>
        public virtual async Task<JsonElement> CallAsync(string site, string token, string function, IEnumerable<KeyValuePair<string, string>>? parameters, CancellationToken ct)
        {
            var form = new List<KeyValuePair<string, string>> { new("wstoken", token), new("wsfunction", function), new("moodlewsrestformat", "json") };
            if (parameters is not null) form.AddRange(parameters);
            using var content = new FormUrlEncodedContent(form);
            using var response = await http.PostAsync($"{site}/webservice/rest/server.php", content, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("exception", out _))
            {
                var code = Str(body, "errorcode") ?? "moodle_error";
                if (code == "invalidtoken")
                    throw new MoodleTokenInvalidException();
                throw new MoodleApiException(code, Str(body, "message") ?? "Moodle refused the request.");
            }
            return body;
        }

        private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
