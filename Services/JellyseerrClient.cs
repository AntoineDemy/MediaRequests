using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaRequests.Data;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaRequests.Services
{
    /// <summary>
    /// Envoie les demandes acceptées à Jellyseerr (qui les transmet à Radarr/Sonarr).
    /// Appels faits avec la clé API admin : la demande est approuvée automatiquement côté Jellyseerr.
    /// </summary>
    public class JellyseerrClient
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<JellyseerrClient> _logger;

        public JellyseerrClient(IHttpClientFactory httpClientFactory, ILogger<JellyseerrClient> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        private static Configuration.PluginConfiguration Config => Plugin.Instance!.Configuration;

        public static bool IsConfigured =>
            !string.IsNullOrWhiteSpace(Config.JellyseerrUrl) && !string.IsNullOrWhiteSpace(Config.JellyseerrApiKey);

        /// <summary>Vérifie l'URL et la clé. Renvoie le nom du compte utilisé par la clé.</summary>
        public async Task<string> TestAsync(CancellationToken ct)
        {
            using var res = await SendAsync(HttpMethod.Get, "auth/me", null, ct).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new HttpRequestException(Describe(res.StatusCode, body));
            }

            using var doc = JsonDocument.Parse(body);
            return Str(doc.RootElement, "displayName") ?? Str(doc.RootElement, "username") ?? Str(doc.RootElement, "email") ?? "?";
        }

        /// <summary>
        /// Crée la demande dans Jellyseerr. Renvoie l'id de la demande Jellyseerr
        /// (null si le média y était déjà demandé). Lève une exception en cas d'échec.
        /// </summary>
        public async Task<int?> RequestAsync(MediaRequest request, CancellationToken ct)
        {
            var body = new Dictionary<string, object>
            {
                ["mediaType"] = request.MediaType == "tv" ? "tv" : "movie",
                ["mediaId"] = request.TmdbId
            };
            if (request.MediaType == "tv")
            {
                body["seasons"] = "all";
            }

            if (Config.JellyseerrAsRequester)
            {
                var userId = await FindUserIdAsync(request.UserId, ct).ConfigureAwait(false);
                if (userId is not null)
                {
                    // Demande au nom de l'utilisateur, mais créée (et auto-approuvée) par le compte de la clé API.
                    body["userId"] = userId.Value;
                }
            }

            using var res = await SendAsync(HttpMethod.Post, "request", JsonSerializer.Serialize(body, JsonOptions), ct).ConfigureAwait(false);
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (res.StatusCode == HttpStatusCode.Conflict)
            {
                _logger.LogInformation("[MediaRequests] {Title} déjà demandé dans Jellyseerr", request.Title);
                return null;
            }

            if (!res.IsSuccessStatusCode)
            {
                throw new HttpRequestException(Describe(res.StatusCode, text));
            }

            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt32() : null;
        }

        /// <summary>Retrouve l'utilisateur Jellyseerr importé depuis Jellyfin (null si absent).</summary>
        private async Task<int?> FindUserIdAsync(Guid jellyfinUserId, CancellationToken ct)
        {
            try
            {
                using var res = await SendAsync(HttpMethod.Get, "user?take=1000", null, ct).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode)
                {
                    return null;
                }

                await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (!doc.RootElement.TryGetProperty("results", out var users))
                {
                    return null;
                }

                // Jellyseerr stocke l'id Jellyfin sans tirets.
                var wanted = jellyfinUserId.ToString("N");
                foreach (var u in users.EnumerateArray())
                {
                    var jfId = Str(u, "jellyfinUserId")?.Replace("-", string.Empty, StringComparison.Ordinal);
                    if (string.Equals(jfId, wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        return u.GetProperty("id").GetInt32();
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                _logger.LogWarning(ex, "[MediaRequests] Liste des utilisateurs Jellyseerr illisible");
            }

            return null;
        }

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? json, CancellationToken ct)
        {
            if (!IsConfigured)
            {
                throw new InvalidOperationException("Jellyseerr n'est pas configuré (URL et clé API).");
            }

            var url = Config.JellyseerrUrl.Trim().TrimEnd('/') + "/api/v1/" + path;
            using var req = new HttpRequestMessage(method, url);
            req.Headers.Add("X-Api-Key", Config.JellyseerrApiKey.Trim());
            if (json is not null)
            {
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            return await client.SendAsync(req, ct).ConfigureAwait(false);
        }

        private static string Describe(HttpStatusCode code, string body)
        {
            string? message = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                message = Str(doc.RootElement, "message");
            }
            catch (JsonException)
            {
            }

            return code switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => $"Clé API refusée ({(int)code}){(message is null ? "" : " : " + message)}.",
                _ => $"Jellyseerr a répondu {(int)code}{(message is null ? "" : " : " + message)}."
            };
        }

        private static string? Str(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
