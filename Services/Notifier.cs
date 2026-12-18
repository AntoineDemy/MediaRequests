using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaRequests.Data;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaRequests.Services
{
    /// <summary>
    /// Prévient l'admin d'une nouvelle demande :
    /// popup dans Jellyfin sur les sessions admin ouvertes + ntfy (optionnel).
    /// </summary>
    public class Notifier
    {
        private const string TmdbImageBase = "https://image.tmdb.org/t/p/w342";
        private readonly ISessionManager _sessionManager;
        private readonly IUserManager _userManager;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<Notifier> _logger;

        public Notifier(
            ISessionManager sessionManager,
            IUserManager userManager,
            IHttpClientFactory httpClientFactory,
            ILogger<Notifier> logger)
        {
            _sessionManager = sessionManager;
            _userManager = userManager;
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        private static Configuration.PluginConfiguration Config => Plugin.Instance!.Configuration;

        private static string? PublicUrl =>
            string.IsNullOrWhiteSpace(Config.PublicServerUrl) ? null : Config.PublicServerUrl.TrimEnd('/');

        /// <summary>Lien vers la page Demandes du tableau de bord (null sans URL publique).</summary>
        public static string? AdminPageUrl => PublicUrl is null ? null : $"{PublicUrl}/web/#/configurationpage?name=MediaRequests";

        public async Task NotifyNewRequestAsync(MediaRequest r)
        {
            var kind = r.MediaType == "tv" ? "Série" : "Film";
            var title = $"{r.Title}{(r.Year is null ? string.Empty : $" ({r.Year})")}";
            var text = $"{kind} demandé par {r.UserName}" + (string.IsNullOrWhiteSpace(r.Note) ? string.Empty : $" : « {r.Note} »");

            if (Config.NotifyAdminSessions)
            {
                await Safe(async () =>
                {
                    var sent = await NotifyAdminSessionsAsync($"Nouvelle demande : {title}", text).ConfigureAwait(false);
                    if (sent == 0)
                    {
                        // Pas de session admin ouverte : le toast Jellyfin ne sera vu nulle part.
                        // Sur mobile app fermée, seul ntfy (ou le webhook) peut notifier.
                        _logger.LogInformation("[MediaRequests] Aucune session admin connectée pour la demande de {User} : notif Jellyfin non affichée.", r.UserName);
                    }
                }, "Jellyfin").ConfigureAwait(false);
            }

            await Safe(() => SendNtfyAsync(r, $"🎬 {title}", text), "ntfy").ConfigureAwait(false);
        }

        /// <summary>
        /// Envoie une notification de test (toast Jellyfin sur les sessions admin + ntfy si configuré)
        /// et renvoie un résumé lisible pour l'admin.
        /// </summary>
        public async Task<string> SendTestAsync()
        {
            var parts = new List<string>();

            if (Config.NotifyAdminSessions)
            {
                try
                {
                    var sent = await NotifyAdminSessionsAsync("Media Requests",
                        "Notification de test : si tu vois ce message, les notifs Jellyfin fonctionnent (web et app mobile ouverte).").ConfigureAwait(false);
                    parts.Add(sent > 0
                        ? $"{sent} session(s) admin notifiée(s) dans Jellyfin"
                        : "aucune session admin connectée : ouvre Jellyfin sur ton téléphone ou le web, puis réessaie");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[MediaRequests] Échec de la notification de test Jellyfin");
                    parts.Add("échec de la notif Jellyfin (voir les logs)");
                }
            }
            else
            {
                parts.Add("notifs Jellyfin désactivées dans les réglages");
            }

            if (!string.IsNullOrWhiteSpace(Config.NtfyTopic))
            {
                try
                {
                    await SendNtfyPayloadAsync("🧪 Test Media Requests",
                        "Si tu reçois ceci sur ton téléphone, ntfy est bien configuré.", new List<object>(), null).ConfigureAwait(false);
                    parts.Add("ntfy envoyé");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[MediaRequests] Échec du test ntfy");
                    parts.Add("échec ntfy (voir les logs)");
                }
            }

            return string.Join(" · ", parts);
        }

        /// <summary>Affiche un message dans les clients Jellyfin des admins actuellement connectés. Renvoie le nombre de sessions notifiées.</summary>
        private async Task<int> NotifyAdminSessionsAsync(string header, string text)
        {
            var command = new MessageCommand { Header = header, Text = text, TimeoutMs = 15000 };
            var adminCache = new Dictionary<Guid, bool>();
            var sent = 0;

            foreach (var session in _sessionManager.Sessions.ToList())
            {
                if (session.UserId == Guid.Empty)
                {
                    continue;
                }

                if (!adminCache.TryGetValue(session.UserId, out var isAdmin))
                {
                    var user = _userManager.GetUserById(session.UserId);
                    isAdmin = user is not null && _userManager.GetUserDto(user).Policy?.IsAdministrator == true;
                    adminCache[session.UserId] = isAdmin;
                }

                if (!isAdmin)
                {
                    continue;
                }

                try
                {
                    await _sessionManager.SendMessageCommand(session.Id, session.Id, command, CancellationToken.None)
                        .ConfigureAwait(false);
                    sent++;
                }
                catch (Exception ex)
                {
                    // Certains clients (TV, DLNA...) ne supportent pas les messages.
                    _logger.LogDebug(ex, "[MediaRequests] Message non affiché sur la session {Session}", session.Id);
                }
            }

            return sent;
        }

        private Task SendNtfyAsync(MediaRequest r, string title, string message)
        {
            var actions = new List<object>();
            if (PublicUrl is not null)
            {
                string ActionUrl(string decision) =>
                    $"{PublicUrl}/MediaRequests/Action/{r.Id}?decision={decision}&token={r.ActionToken}";

                actions.Add(new { action = "http", label = "✅ Accepter", url = ActionUrl("approve"), method = "POST", clear = true });
                actions.Add(new { action = "http", label = "❌ Refuser", url = ActionUrl("deny"), method = "POST", clear = true });
            }

            return SendNtfyPayloadAsync(title, message, actions, r.PosterPath);
        }

        private async Task SendNtfyPayloadAsync(string title, string message, List<object> actions, string? posterPath)
        {
            if (string.IsNullOrWhiteSpace(Config.NtfyTopic))
            {
                return;
            }

            var payload = new Dictionary<string, object?>
            {
                ["topic"] = Config.NtfyTopic.Trim(),
                ["title"] = title,
                ["message"] = message,
                ["tags"] = new[] { "movie_camera" },
                ["actions"] = actions
            };
            if (posterPath is not null)
            {
                payload["attach"] = TmdbImageBase + posterPath;
            }

            if (PublicUrl is not null)
            {
                payload["click"] = AdminPageUrl;
            }

            var server = string.IsNullOrWhiteSpace(Config.NtfyServer) ? "https://ntfy.sh" : Config.NtfyServer.TrimEnd('/');
            using var req = new HttpRequestMessage(HttpMethod.Post, server) { Content = JsonContent.Create(payload) };
            if (!string.IsNullOrWhiteSpace(Config.NtfyToken))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.NtfyToken.Trim());
            }

            using var client = _httpClientFactory.CreateClient();
            using var res = await client.SendAsync(req).ConfigureAwait(false);
            res.EnsureSuccessStatusCode();
        }

        private async Task Safe(Func<Task> action, string channel)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[MediaRequests] Échec de la notification {Channel}", channel);
            }
        }
    }
}
