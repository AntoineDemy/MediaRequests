using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaRequests.Data;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaRequests.Services
{
    public class RequestService
    {
        private readonly RequestStore _store;
        private readonly LibraryIndex _library;
        private readonly Notifier _notifier;
        private readonly WebhookSender _webhook;
        private readonly JellyseerrClient _jellyseerr;
        private readonly ILogger<RequestService> _logger;

        public RequestService(
            RequestStore store,
            LibraryIndex library,
            Notifier notifier,
            WebhookSender webhook,
            JellyseerrClient jellyseerr,
            ILogger<RequestService> logger)
        {
            _store = store;
            _library = library;
            _notifier = notifier;
            _webhook = webhook;
            _jellyseerr = jellyseerr;
            _logger = logger;
        }

        public MediaRequestDto ToDto(MediaRequest r)
        {
            var jellyfinId = _library.Find(r.MediaType, r.TmdbId);
            return new MediaRequestDto
            {
                Id = r.Id,
                MediaType = r.MediaType,
                TmdbId = r.TmdbId,
                Title = r.Title,
                Year = r.Year,
                PosterPath = r.PosterPath,
                Note = r.Note,
                UserName = r.UserName,
                CreatedAt = r.CreatedAt,
                // Dès que le titre arrive dans Jellyfin, la demande passe automatiquement en "Available".
                Status = jellyfinId is not null && r.Status != RequestStatus.Denied ? "Available" : r.Status.ToString(),
                DecidedAt = r.DecidedAt,
                JellyfinId = jellyfinId,
                JellyseerrRequestId = r.JellyseerrRequestId,
                JellyseerrError = r.JellyseerrError
            };
        }

        public async Task<(MediaRequest? Request, string? Error)> CreateAsync(CreateRequestBody body, Guid userId, string userName)
        {
            var mediaType = body.MediaType == "tv" ? "tv" : "movie";
            if (body.TmdbId <= 0 || string.IsNullOrWhiteSpace(body.Title))
            {
                return (null, "Titre invalide.");
            }

            if (_library.Find(mediaType, body.TmdbId) is not null)
            {
                return (null, "Ce titre est déjà disponible sur Jellyfin.");
            }

            var max = Math.Max(1, Plugin.Instance!.Configuration.MaxPendingPerUser);
            var note = body.Note?.Trim();
            if (note is { Length: > 300 })
            {
                note = note[..300];
            }

            var (request, error, isNew) = await _store.UpdateAsync<(MediaRequest? Request, string? Error, bool IsNew)>(list =>
            {
                var existing = list.FirstOrDefault(r => r.MediaType == mediaType && r.TmdbId == body.TmdbId
                    && r.Status is RequestStatus.Pending or RequestStatus.Approved);
                if (existing is not null)
                {
                    return (existing, "Ce titre a déjà été demandé.", false);
                }

                if (list.Count(r => r.UserId == userId && r.Status == RequestStatus.Pending) >= max)
                {
                    return (null, $"Tu as déjà {max} demandes en attente.", false);
                }

                var created = new MediaRequest
                {
                    MediaType = mediaType,
                    TmdbId = body.TmdbId,
                    Title = body.Title.Trim(),
                    Year = body.Year,
                    PosterPath = body.PosterPath,
                    Note = string.IsNullOrWhiteSpace(note) ? null : note,
                    UserId = userId,
                    UserName = userName
                };
                list.Add(created);
                return (created, null, true);
            }).ConfigureAwait(false);

            if (isNew && request is not null)
            {
                _logger.LogInformation("[MediaRequests] {User} a demandé {Title} ({Type} {TmdbId})",
                    userName, request.Title, request.MediaType, request.TmdbId);
                // En arrière-plan : un service de notification lent ne doit pas bloquer la réponse à l'utilisateur.
            _ = Task.Run(() => _notifier.NotifyNewRequestAsync(request));
            _webhook.Fire(WebhookSender.Created, request);
            }

            return (request, error);
        }

        public async Task<MediaRequest?> SetStatusAsync(Guid id, RequestStatus status)
        {
            var changed = false;
            var request = await _store.UpdateAsync(list =>
            {
                var r = list.FirstOrDefault(x => x.Id == id);
                if (r is not null && r.Status != status)
                {
                    r.Status = status;
                    r.DecidedAt = DateTime.UtcNow;
                    changed = true;
                }

                return r;
            }).ConfigureAwait(false);

            // Un seul événement par changement réel (dashboard, ntfy ou pont : peu importe d'où vient la décision).
            if (changed && request is not null)
            {
                _webhook.Fire(status == RequestStatus.Approved ? WebhookSender.Approved : WebhookSender.Denied, request);
                if (status == RequestStatus.Approved && JellyseerrClient.IsConfigured)
                {
                    // En arrière-plan : l'admin n'attend pas Jellyseerr ; le résultat est stocké sur la demande.
                    _ = Task.Run(() => SendToJellyseerrAsync(request.Id, CancellationToken.None));
                }
            }

            return request;
        }

        /// <summary>Envoie une demande acceptée à Jellyseerr et enregistre le résultat. Renvoie l'erreur éventuelle.</summary>
        public async Task<(MediaRequest? Request, string? Error)> SendToJellyseerrAsync(Guid id, CancellationToken ct)
        {
            var request = (await _store.GetAllAsync().ConfigureAwait(false)).FirstOrDefault(r => r.Id == id);
            if (request is null)
            {
                return (null, "Demande introuvable.");
            }

            if (request.Status != RequestStatus.Approved)
            {
                return (request, "Seule une demande acceptée peut être envoyée à Jellyseerr.");
            }

            int? jellyseerrId = null;
            string? error = null;
            try
            {
                // 0 = le média était déjà demandé dans Jellyseerr.
                jellyseerrId = await _jellyseerr.RequestAsync(request, ct).ConfigureAwait(false) ?? 0;
                _logger.LogInformation("[MediaRequests] {Title} envoyé à Jellyseerr (demande #{Id})", request.Title, jellyseerrId);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException)
            {
                error = ex is TaskCanceledException ? "Jellyseerr ne répond pas." : ex.Message;
                _logger.LogWarning(ex, "[MediaRequests] Envoi de {Title} à Jellyseerr échoué", request.Title);
            }

            var updated = await _store.UpdateAsync(list =>
            {
                var r = list.FirstOrDefault(x => x.Id == id);
                if (r is not null)
                {
                    r.JellyseerrRequestId = jellyseerrId ?? r.JellyseerrRequestId;
                    r.JellyseerrError = error;
                }

                return r;
            }).ConfigureAwait(false);

            return (updated, error);
        }

        public Task<bool> DeleteAsync(Guid id) =>
            _store.UpdateAsync(list => list.RemoveAll(r => r.Id == id) > 0);
    }
}
