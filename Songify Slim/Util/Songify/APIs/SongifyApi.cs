using Newtonsoft.Json;
using Songify_Slim.Models.Pear;
using Songify_Slim.Util.Configuration;
using Songify_Slim.Util.General;
using SpotifyAPI.Web;
using Swan.Formatters;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using static System.Net.WebRequestMethods;

namespace Songify_Slim.Util.Songify.APIs
{
    internal static class SongifyApi
    {
        private static readonly ApiClient ApiClient = new(GlobalObjects.ApiUrl);
        //private static readonly ApiClient ApiClient = new("unreachable.host");

        public static Task<string> GetQueueRawAsync() => ApiClient.Get("queue", Settings.Uuid);

        /// <summary>Returns an empty string when uploads are off, so callers keep the request locally.</summary>
        public static Task<string> PostQueueAsync(string body) =>
            Settings.Upload ? ApiClient.Post("queue", body) : Task.FromResult("");

        public static Task PatchQueueAsync(string body) =>
            Settings.Upload ? ApiClient.Patch("queue", body) : Task.CompletedTask;

        public static Task PatchQueueItemAsync(int queueId)
        {
            var payload = new
            {
                uuid = Settings.Uuid,
                queueid = queueId
            };

            return ApiClient.Patch("queue", Json.Serialize(payload));
        }

        public static Task ClearQueueAsync(string body) => ApiClient.Clear("queue_delete", body);

        public static Task PostTelemetryAsync(string body) => ApiClient.Post("telemetry", body);

        public static Task PostSongAsync(string body) => ApiClient.Post("song", body);

        public static Task<string> GetMotdAsync()
        {
            Dictionary<string, string> query = [];
            string version = GlobalObjects.AppVersion;
            if (!string.IsNullOrWhiteSpace(version) && version != "?")
                query["version"] = version;

            query["channel"] = Settings.ReleaseChannel.ToString().ToLowerInvariant();
            return ApiClient.Get("motd", "", query, background: true);
        }

        public static Task<string> GetCanvasRawAsync(string id) => ApiClient.GetCanvas(id);

        public static Task<HttpResponseMessage> GetUserSettingsAsync() =>
            ApiClient.GetAuthenticated("user_settings", null);

        public static Task<HttpResponseMessage> PostUserSettingsAsync(string body) =>
            ApiClient.PostAuthenticated("user_settings", body);

        public static async Task<PearSearch> GetYoutubeData(string videoId)
        {
            if (string.IsNullOrWhiteSpace(videoId))
                throw new ArgumentException("videoId is required", nameof(videoId));
            string result = await ApiClient.PostYtEndpoint(videoId);
            return JsonConvert.DeserializeObject<PearSearch>(result);
        }
    }
}